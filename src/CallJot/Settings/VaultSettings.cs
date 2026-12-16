namespace CallJot.Settings;

internal sealed record VaultSettings
{
    public bool Enabled { get; init; }
    public string Folder { get; init; } = "";
    public string Template { get; init; } = "{日期}-{时间}-{来源}";
    public bool IncludeImages { get; init; }
    public bool MaskNumbers { get; init; } = true;
    public bool Valid => Folder != null && (!Enabled && Folder.Length == 0 || Path.IsPathFullyQualified(Folder) && !NetworkPolicy.IsNetworkPath(Folder)) &&
        !string.IsNullOrWhiteSpace(Template) && Template.Length <= 70 && Template.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        Template.Replace("{日期}", "").Replace("{时间}", "").Replace("{来源}", "").IndexOfAny(['{', '}']) < 0;
}
