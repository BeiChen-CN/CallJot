using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace CallJot.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<ModelMode>))]
public enum ModelMode { Local, Chat, Audio }

public sealed record ModelService
{
    public bool Enabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LmStudio { get; init; }
    public string Url { get; init; } = "";
    public string Model { get; init; } = "";
    public string? EncryptedKey { get; init; }

    public ModelSettings Request(ModelMode mode) => new() { Mode = mode, Url = Url, Model = Model, EncryptedKey = EncryptedKey };
    public override string ToString() => $"ModelService (Enabled={Enabled})";
}

public sealed record ModelSettings
{
    public ModelMode Mode { get; init; }
    public string Url { get; init; } = "";
    public string Model { get; init; } = "";
    public string? EncryptedKey { get; init; }
    public string SummaryPreset { get; init; } = DefaultPreset;
    public Dictionary<string, string>? SummaryTemplates { get; init; }
    public ModelService? SpeechService { get; init; }
    public ModelService? SummaryService { get; init; }
    public string Hotwords { get; init; } = "";
    public int ContextTokens { get; init; } = 8192;
    public bool AutoTranscribe { get; init; }
    public bool AutoReview { get; init; }
    public bool NormalizeSpeech { get; init; }
    public int LocalConcurrency { get; init; } = 1;
    public int CudaReserveMiB { get; init; }
    public bool DenoiseSpeech { get; init; }
    public bool BilingualCaptions { get; init; }

    // Legacy settings selected exactly one service. Never copy its key to the other one.
    public ModelService Service(ModelMode kind)
    {
        if (kind is not (ModelMode.Audio or ModelMode.Chat)) throw new ArgumentOutOfRangeException(nameof(kind));
        if ((kind == ModelMode.Audio ? SpeechService : SummaryService) is { } configured) return configured;
        if (Mode != kind) return new();
        return new() { Enabled = true, Url = Url, Model = Model, EncryptedKey = EncryptedKey };
    }

    public ModelSettings WithServices(ModelService speech, ModelService summary) => this with
    {
        Mode = ModelMode.Local, Url = "", Model = "", EncryptedKey = null,
        SpeechService = speech, SummaryService = summary
    };

    internal ModelSettings RestoreServices(ModelSettings local)
    {
        ModelService Select(ModelMode kind)
        {
            var existing = local.Service(kind);
            return existing.EncryptedKey != null ? existing : Service(kind);
        }
        return WithServices(Select(ModelMode.Audio), Select(ModelMode.Chat)) with
            { Hotwords = local.Hotwords, AutoTranscribe = local.AutoTranscribe, CudaReserveMiB = local.CudaReserveMiB };
    }

    public static bool IsLocalEndpoint(Uri uri) => uri.Host is "localhost" or "127.0.0.1" or "[::1]";
    public override string ToString() => $"ModelSettings ({Mode})";

    private const string DefaultPreset = "通话要点";
    public static IReadOnlyDictionary<string, string> Presets { get; } = new Dictionary<string, string>
    {
        [DefaultPreset] = "请用简体中文整理通话，简明列出主要内容、结论和待办，保留关键时间、数字和人名。",
        ["会议纪要"] = "按议题整理会议纪要，区分已确认的决议、仍有分歧的问题和后续行动，注明负责人和期限。",
        ["待办清单"] = "逐条列出待办、负责人、截止时间和依赖条件，标明哪些事项仍需确认。",
        ["客户跟进"] = "整理客户需求、顾虑、双方承诺和下一步跟进计划，保留金额、日期和约定条件。",
        ["自定义"] = "按时间顺序整理通话，在每个关键事件前标出原文时间。"
    };

    [JsonIgnore]
    public string ActivePreset => SummaryPreset != null && Presets.ContainsKey(SummaryPreset) ? SummaryPreset : DefaultPreset;
    public string TemplateFor(string preset) => SummaryTemplates?.TryGetValue(preset, out var text) == true && !string.IsNullOrWhiteSpace(text)
        ? text : Presets[preset];

    public Uri Endpoint()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && IsLocalEndpoint(uri))) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入 HTTPS 服务地址，不含账号、参数或片段。本机服务也可用 HTTP。");
        var path = uri.AbsolutePath.TrimEnd('/');
        const string chat = "/chat/completions", audio = "/audio/transcriptions";
        var suffix = Mode switch
        {
            ModelMode.Chat => chat,
            ModelMode.Audio => audio,
            _ => throw new ArgumentException("请选择远程接口类型。")
        };
        if (path.EndsWith(Mode == ModelMode.Chat ? audio : chat, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("URL 与所选接口类型不匹配，请填写基础地址或对应的完整接口地址。");
        if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) path += suffix;
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + path);
    }

    public ModelSettings Edit(ModelMode mode, string url, string model, string key, bool remove) =>
        EditService(mode, url, model, key, remove, requireModel: true);

    public ModelSettings EditService(ModelMode mode, string url, string model, string key, bool remove, bool requireModel)
    {
        var value = this with { Mode = mode, Url = url.Trim(), Model = model.Trim() };
        if (mode == ModelMode.Local) return this with { Mode = mode, EncryptedKey = remove ? null : EncryptedKey };
        var endpoint = value.Endpoint();
        if (requireModel && string.IsNullOrWhiteSpace(value.Model)) throw new ArgumentException("请填写服务商提供的模型名称。");
        if (value.Model.Any(char.IsControl)) throw new ArgumentException("模型名称不能包含控制字符。");
        key = key.Trim();
        if (remove) return value with { EncryptedKey = null };
        if (key.Length == 0)
        {
            if (EncryptedKey != null && (!Uri.TryCreate(Url, UriKind.Absolute, out var old) ||
                old.GetLeftPart(UriPartial.Authority) != endpoint.GetLeftPart(UriPartial.Authority)))
                throw new ArgumentException("服务地址已变更，请重新输入 API Key 或勾选清除密钥。");
            return value;
        }
        if (key.Any(c => c is < '!' or > '~')) throw new ArgumentException("API Key 不能包含空格、换行或非英文字符。");
        byte[] bytes = Encoding.UTF8.GetBytes(key);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, Entropy(endpoint), DataProtectionScope.CurrentUser);
            return value with { EncryptedKey = Convert.ToBase64String(encrypted) };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Entropy(Uri endpoint) => Encoding.UTF8.GetBytes("WeChatCallRecorder/" + endpoint.GetLeftPart(UriPartial.Authority));

    public string? ReadKey()
    {
        if (EncryptedKey == null) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(EncryptedKey), Entropy(Endpoint()), DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            throw new InvalidOperationException("无法解密已保存的密钥，请在 AI 设置中重新输入 API Key。");
        }
    }
}
