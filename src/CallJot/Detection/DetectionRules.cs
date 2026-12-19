using System.Text.Json;
using System.Text.Json.Serialization;
using CallJot.Settings;
using CallJot.Plugins;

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
        int ConfirmationSamples, int EndGraceSeconds, int StaleSeconds,
        string? MinVersion = null, string? MaxVersion = null)
    {
        internal bool Matches(Version? version)
        {
            if (version == null) return true;
            if (MinVersion != null && (!System.Version.TryParse(MinVersion, out var min) || version < min)) return false;
            if (MaxVersion != null && (!System.Version.TryParse(MaxVersion, out var max) || version > max)) return false;
            return true;
        }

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
            (MinVersion == null || VersionIsValid(MinVersion)) && (MaxVersion == null || VersionIsValid(MaxVersion)) &&
            ValidList(CallWindowClasses, IsWindow) && ValidList(TrayWindowClasses, IsWindow) &&
            !CallWindowClasses.Intersect(TrayWindowClasses, StringComparer.OrdinalIgnoreCase).Any() &&
            ValidList(DurationClasses, v => IsClass(v) && (v.Contains("Duration", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("Timer", StringComparison.OrdinalIgnoreCase))) &&
            ValidList(VideoViewClasses, v => IsClass(v) && v.Contains("Video", StringComparison.OrdinalIgnoreCase)) &&
            ValidList(VideoActions, v => v.Trim() == v && !v.Any(char.IsControl)) &&
            ValidList(CallerNameIds, v => v.StartsWith("voip_", StringComparison.Ordinal) &&
                v.Contains("name", StringComparison.OrdinalIgnoreCase) && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));

        private static bool VersionIsValid(string value) => System.Version.TryParse(value, out _);
        private static bool IsWindow(string value) => IsClass(value) && value.Contains("Window", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ProfileSet(int Version, Definition[] Profiles)
    {
        internal bool IsValid() => Version == 2 && Profiles is { Length: >= 1 and <= 16 } && Profiles.All(p => p != null && p.IsValid());
    }

    private static readonly Definition Defaults = new(1, [CallDetector.WindowClass], [CallDetector.TrayClass],
        [CallDetector.DurationClassName], ["mmui::VOIPVideoStreamView"],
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

    internal static string SignedPath => Path.Combine(UserPaths.Data, "weixin.signed.json");
    internal static Version? RunningVersion()
    {
        var processes = System.Diagnostics.Process.GetProcessesByName("Weixin");
        try
        {
            Version? version = null;
            foreach (var process in processes)
            {
                if (!Version.TryParse(process.MainModule?.FileVersionInfo.FileVersion, out var next) || version != null && next != version) return null;
                version = next;
            }
            return version;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static DetectionRules FromSigned(byte[] proof, Version? client, Func<string,string>? trust = null)
    {
        var release = ReleaseFeed.Verify(proof, trust);
        if (client == null || release.WeixinRules is not { } rules)
            throw new InvalidDataException("没有匹配当前微信版本的规则。请启动微信后再试。");
        if (rules.GetRawText().Length > 32768)
            throw new InvalidDataException("识别规则无效。");
        if (rules.TryGetProperty("version", out var v) && v.GetInt32() == 2)
        {
            var set = rules.Deserialize<ProfileSet>(Options);
            if (set == null || !set.IsValid()) throw new InvalidDataException("识别规则无效。");
            var matched = set.Profiles.FirstOrDefault(p => p.Matches(client))
                ?? throw new InvalidDataException("没有匹配当前微信版本的规则。请启动微信后再试。");
            return new(matched, $"签名规则 v{release.Version} · 微信 {client}");
        }
        if (release.WeixinClient != client)
            throw new InvalidDataException("没有匹配当前微信版本的规则。请启动微信后再试。");
        if (rules.Deserialize<Definition>(Options) is not { } value || !value.IsValid())
            throw new InvalidDataException("识别规则无效。");
        return new(value, $"签名规则 v{release.Version} · 微信 {client}");
    }

    internal string Difference(DetectionRules other)
    {
        var before = JsonSerializer.SerializeToElement(definition, Options);
        var after = JsonSerializer.SerializeToElement(other.definition, Options);
        var changes = after.EnumerateObject().Where(p => !JsonElement.DeepEquals(before.GetProperty(p.Name), p.Value))
            .Select(p => $"{p.Name}\n{before.GetProperty(p.Name)} → {p.Value}");
        return string.Join("\n", changes.DefaultIfEmpty("规则内容相同"));
    }

    internal static DetectionRules Load()
    {
        var user = Path.Combine(UserPaths.Data, FileName);
        if (!File.Exists(user) && File.Exists(SignedPath))
        {
            try
            {
                if (new FileInfo(SignedPath).Length <= 256 * 1024) return FromSigned(File.ReadAllBytes(SignedPath), RunningVersion());
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            { /* The packaged rules remain available offline. */ }
        }
        return Load(Path.Combine(AppContext.BaseDirectory, "Detection", FileName), user);
    }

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
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 32 * 1024) { error = "无效"; return null; }
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() == 2)
            {
                if (JsonSerializer.Deserialize<ProfileSet>(bytes, Options) is { } set && set.IsValid())
                    return set.Profiles.FirstOrDefault(p => p.Matches(RunningVersion())) ?? set.Profiles[0];
                error = "无效";
                return null;
            }
            if (bytes.Length <= 16 * 1024 && JsonSerializer.Deserialize<Definition>(bytes, Options) is { } rules && rules.IsValid())
                return rules;
            error = "无效";
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException) { error = "无效"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = "无法读取"; }
        return null;
    }
}
