using System.Text.Json;
using System.Text.Json.Serialization;

namespace CallJot.Settings;

internal sealed record WorkspaceSettings
{
    public bool ShowRecent { get; init; } = true;
    public bool ShowLevels { get; init; } = true;
    public bool RecentFirst { get; init; }
    public bool ShowDecorations { get; init; } = true;
}

internal sealed record WorkspaceTheme(int Version, AppearanceSettings Appearance, WorkspaceSettings Layout)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        WriteIndented = true, MaxDepth = 5, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    internal static string Export(AppearanceSettings appearance, WorkspaceSettings layout) =>
        JsonSerializer.Serialize(new WorkspaceTheme(1, appearance with { BackgroundPath = null }, layout), Options);

    internal static WorkspaceTheme Parse(string data)
    {
        try
        {
            var value = JsonSerializer.Deserialize<WorkspaceTheme>(data, Options);
            if (value is not { Version: 1, Appearance: { IsValid: true, BackgroundPath: null }, Layout: not null })
                throw new InvalidDataException("主题不兼容，或引用了本机背景文件。");
            return value;
        }
        catch (JsonException e) { throw new InvalidDataException("主题格式错误或包含不允许的字段。", e); }
    }
}
