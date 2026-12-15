using System.Text.Json;
using System.Text.Json.Serialization;
using CallJot.Settings;

namespace CallJot.Detection;

internal sealed class DetectionRules
{
    private const string FileName = "weixin.rules.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 4
    };

    private sealed record Definition(int Version, string[] CallWindowClasses, string[] TrayWindowClasses,
        string[] DurationClasses, string[] VideoViewClasses, string[] VideoActions, string[] CallerNameIds,
        int ConfirmationSamples, int EndGraceSeconds, int StaleSeconds)
    {
        // Only literal Weixin call-control selectors. No process, window title or arbitrary UIA query.
        private static bool IsClass(string value)
        {
            const string prefix = "mmui::";
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.Contains("VOIP", StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (var c in value.AsSpan(prefix.Length))
                if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
            return true;
        }

        private static bool ValidList(string[] values, Func<string, bool> valid) => values is { Length: >= 1 and <= 32 } &&
            values.All(v => v is { Length: > 0 and <= 80 } && valid(v)) &&
            values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Length;

        internal bool IsValid() => Version == 1 && ConfirmationSamples is >= 2 and <= 10 &&
            EndGraceSeconds is >= 1 and <= 10 && StaleSeconds is >= 1 and <= 60 &&
            ValidList(CallWindowClasses, IsWindow) && ValidList(TrayWindowClasses, IsWindow) &&
            !CallWindowClasses.Intersect(TrayWindowClasses, StringComparer.OrdinalIgnoreCase).Any() &&
            ValidList(DurationClasses, v => IsClass(v) && (v.Contains("Duration", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("Timer", StringComparison.OrdinalIgnoreCase))) &&
            ValidList(VideoViewClasses, v => IsClass(v) && v.Contains("Video", StringComparison.OrdinalIgnoreCase)) &&
            ValidList(VideoActions, v => v.Trim() == v && !v.Any(char.IsControl)) &&
            ValidList(CallerNameIds, v => v.StartsWith("voip_", StringComparison.Ordinal) &&
                v.Contains("name", StringComparison.OrdinalIgnoreCase) && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));

        private static bool IsWindow(string value) => IsClass(value) && value.Contains("Window", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Definition Defaults = new(1, [WeixinCallDetector.WindowClass], [WeixinCallDetector.TrayClass],
        [WeixinCallDetector.DurationClassName], ["mmui::VOIPVideoStreamView"],
        ["关闭摄像头", "摄像头已开", "切换到语音通话", "切换为语音通话", "切换到语音", "關閉攝影機", "切換到語音通話",
         "Camera is on", "Turn Off Camera", "Switch to Voice Call", "Switch to Voice"], ["voip_caller_name"], 2, 2, 5);
    internal static DetectionRules BuiltIn { get; } = new(Defaults, "内置规则");

    private readonly Definition definition;
    internal string Status { get; }
    internal int ConfirmationSamples => definition.ConfirmationSamples;
    internal TimeSpan EndGrace => TimeSpan.FromSeconds(definition.EndGraceSeconds);
    internal TimeSpan StaleAfter => TimeSpan.FromSeconds(definition.StaleSeconds);
    internal IReadOnlyList<string> DurationClasses => definition.DurationClasses;

    private DetectionRules(Definition definition, string status) => (this.definition, Status) = (definition, status);

    internal bool IsCallWindow(string value) => definition.CallWindowClasses.Contains(value);
    internal bool IsTray(string? value) => value != null && definition.TrayWindowClasses.Contains(value);
    internal bool IsVideoView(string value) => definition.VideoViewClasses.Contains(value);
    internal bool IsVideoAction(string value)
    {
        var label = value.AsSpan().Trim();
        foreach (string action in definition.VideoActions)
            if (label.Equals(action, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal bool IsCallerField(string id)
    {
        // Weixin can qualify the field with dot-separated ancestor IDs.
        var field = id.AsSpan(id.LastIndexOf('.') + 1);
        foreach (string marker in definition.CallerNameIds)
            if (field.SequenceEqual(marker)) return true;
        return false;
    }

    internal static DetectionRules Load() => Load(Path.Combine(AppContext.BaseDirectory, "Detection", FileName),
        Path.Combine(UserPaths.Data, FileName));

    internal static DetectionRules Load(string bundledPath, string userPath)
    {
        if (Read(userPath, out var userError) is { } user) return new(user, "用户规则");
        var warning = userError == null ? "" : $"用户规则{userError}，";
        if (Read(bundledPath, out var error) is { } bundled) return new(bundled, warning + "使用随附规则");
        return new(Defaults, $"{warning}随附规则{error ?? "缺失"}，使用内置规则");
    }

    private static Definition? Read(string path, out string? error)
    {
        error = null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length <= 16 * 1024 && JsonSerializer.Deserialize<Definition>(stream, Options) is { } rules && rules.IsValid())
                return rules;
            error = "无效";
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException) { error = "无效"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = "无法读取"; }
        return null;
    }
}
