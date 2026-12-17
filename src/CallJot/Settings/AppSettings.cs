using System.Text.Json;

namespace CallJot.Settings;

internal sealed record AppSettings
{
    public bool AutoRecordEnabled { get; init; } = true;
    public bool Offline { get; init; }
    public bool English { get; init; }
    public int RetentionDays { get; init; }
    public int CompressionDays { get; init; }
    public string WatchFolder { get; init; } = "";
    public bool RequireHello { get; init; }
    public bool PreviewPlugins { get; init; }
    public ModelSettings PreviewAi { get; init; } = new();
    internal ModelSettings ActiveAi => PreviewPlugins ? PreviewAi : Ai;
    public VaultSettings Vault { get; init; } = new();
    public ContactList Contacts { get; init; } = [];
    public ShortcutSettings Shortcuts { get; init; } = new();
    public SourceSettings Sources { get; init; } = new();
    public string OutputDirectory { get; init; } = UserPaths.Recordings;
    public string? MicrophoneDeviceId { get; init; }
    public RecordingOptions Recording { get; init; } = new();
    public ModelSettings Ai { get; init; } = new();
    public AppearanceSettings Appearance { get; init; } = new();
    public WorkspaceSettings Workspace { get; init; } = new();
    public SiyuanSettings Siyuan { get; init; } = new();
    public IslandSettings Island { get; init; } = new();
    internal static string DefaultPath => Path.Combine(UserPaths.Data, "settings.json");

    internal static AppSettings Load(string path, out string? warning)
    {
        warning = null;
        bool locked = File.Exists(path + ".hello");
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
            locked |= settings?.RequireHello == true;
            if (settings == null || string.IsNullOrWhiteSpace(settings.OutputDirectory) || !Path.IsPathFullyQualified(settings.OutputDirectory))
                throw new JsonException("录音目录无效");
            if (locked && !settings.RequireHello) settings = settings with { RequireHello = true };
            static bool Invalid(ModelSettings? ai) => ai is not { Url: not null, Model: not null, Hotwords: not null } || !Enum.IsDefined(ai.Mode) ||
                ai.SpeechService is { Url: null } or { Model: null } || ai.SummaryService is { Url: null } or { Model: null };
            if (Invalid(settings.PreviewAi)) settings = settings with { PreviewPlugins = false, PreviewAi = new() };
            if (Invalid(settings.Ai))
                throw new JsonException("AI 配置无效");
            if (settings.Recording is not { Valid: true })
            {
                warning = "录制参数无效，已恢复默认值。";
                settings = settings with { Recording = new() };
            }
            if (settings.WatchFolder == null || settings.WatchFolder.Length > 0 &&
                (!Path.IsPathFullyQualified(settings.WatchFolder) || NetworkPolicy.IsNetworkPath(settings.WatchFolder)))
                settings = settings with { WatchFolder = "" };
            if (settings.Workspace == null) settings = settings with { Workspace = new() };
            if (settings.Siyuan is not { Valid: true })
            {
                warning = "思源连接配置无效，已撤销授权。";
                settings = settings with { Siyuan = new() };
            }
            if (settings.Vault is not { Valid: true })
            {
                warning = "笔记库目录或模板无效，已关闭自动归档。";
                settings = settings with { Vault = new() };
            }
            if (!ContactProfile.Valid(settings.Contacts))
            {
                warning = "联系人配置无效，已停用个人偏好。";
                settings = settings with { Contacts = [] };
            }
            if (settings.Sources is not { IsValid: true })
            {
                warning = "来源或联系人规则无效，已恢复默认提醒。";
                settings = settings with { Sources = new() };
            }
            if (settings.Shortcuts is not { IsValid: true })
            {
                warning = "快捷键配置无效，已停用。";
                settings = settings with { Shortcuts = new() };
            }
            if (settings.Island is not { IsValid: true })
            {
                warning = "灵动岛设置无效，已恢复默认位置和样式。";
                settings = settings with { Island = new() };
            }
            if (settings.Appearance is not { IsValid: true })
            {
                warning = "无法识别已保存的外观，已恢复默认外观。";
                return settings with { Appearance = new() };
            }
            return settings;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new() { RequireHello = locked }; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            warning = $"无法读取设置，已使用默认值。{e.Message}";
            return new() { RequireHello = locked };
        }
    }

    // Keep a separate local marker so a truncated or missing settings file cannot silently disable the screen lock.
    internal static void EnsureHelloMarker(string path)
    {
        if (!File.Exists(path + ".hello")) File.Open(path + ".hello", FileMode.CreateNew, FileAccess.Write).Dispose();
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            if (RequireHello) EnsureHelloMarker(path);
            File.Move(temp, path, true);
            if (!RequireHello && File.Exists(path + ".hello")) File.Delete(path + ".hello");
        }
        finally { File.Delete(temp); }
    }
}
