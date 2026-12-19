namespace CallJot.Storage;

internal interface IRecordingDatabase
{
    (TimeSpan Resume, TimeSpan[] Bookmarks) LoadHistory(Guid id);
    void SaveHistory(Guid id, TimeSpan resume, IReadOnlyList<TimeSpan> bookmarks);
    void SaveText(Guid recordingId, string transcript, string? summary);
}

public record RecordingFile(string Path, TimeSpan? Length, long Bytes, string Status)
{
    public Guid RecordingId { get; init; } = Guid.NewGuid();
    public Guid MediaId { get; init; } = Guid.NewGuid();
    public DateTimeOffset Created { get; init; }
    public long ModifiedTicks { get; init; }
    public string? Contact { get; init; }
    public Guid? ContactProfileId { get; init; }
    public string? Title { get; init; }
    public string Tags { get; init; } = "";
    public bool Favorite { get; init; }
    public bool Pinned { get; init; }
    public int LabelColor { get; init; }
    public bool Referenced { get; init; }
    public bool Protected { get; init; }
    public bool Managed { get; init; }
    public bool TextOnly { get; init; }
    public string DisplayTitle => (Pinned ? "[置顶] " : "") + (Favorite ? "[收藏] " : "") + (Title ?? Name);
    public string CleanTitle => Title ?? Name;
    public string PersonalVocabulary { get; init; } = "";
    public string PersonalTemplate { get; init; } = "";
    public string Source { get; init; } = "本地";
    public bool? SplitChannels { get; init; }
    public bool Missing { get; init; }
    public string? OriginalPath { get; init; }
    public string? Text { get; init; }
    public string? Summary { get; init; }
    public TimeSpan Resume { get; init; }
    public TimeSpan[] Bookmarks { get; init; } = [];
    internal IRecordingDatabase? Database { get; init; }
    internal string? StoredStatus { get; init; }
    public bool Playable => !TextOnly && !Missing && Length.HasValue && OriginalPath == null;
    public string Format => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public bool IsVideo => Format is "MP4" or "WMV";
    public string PlayGlyph => IsVideo ? "\uE714" : "\uE768";
    public string Name => System.IO.Path.GetFileName(Path);
    public string Duration => Length is { } time ? FormatDuration(time) : "—";
    public string Size => FormatSize(Bytes);
    public static string FormatDuration(TimeSpan time) => $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824d:F2} GB",
        >= 1 << 20 => $"{bytes / 1048576d:F1} MB",
        _ => $"{bytes / 1024d:F1} KB"
    };
}
