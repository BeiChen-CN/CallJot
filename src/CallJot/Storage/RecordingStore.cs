using System.Runtime.InteropServices;
using CallJot.Settings;
using NAudio.Wave;

namespace CallJot.Storage;

internal record RecordingFile(string Path, TimeSpan? Length, long Bytes, string Status)
{
    public Guid RecordingId { get; init; } = Guid.NewGuid();
    public Guid MediaId { get; init; } = Guid.NewGuid();
    public DateTimeOffset Created { get; init; }
    public long ModifiedTicks { get; init; }
    public string? Contact { get; init; }
    public string Source { get; init; } = "本地";
    public bool? SplitChannels { get; init; }
    public bool Missing { get; init; }
    public string? OriginalPath { get; init; }
    public string? Text { get; init; }
    public string? Summary { get; init; }
    public TimeSpan Resume { get; init; }
    public TimeSpan[] Bookmarks { get; init; } = [];
    internal LibraryDatabase? Database { get; init; }
    internal string? StoredStatus { get; init; }
    public bool Playable => !Missing && Length.HasValue && OriginalPath == null;
    public string Format => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public bool IsVideo => Format is "MP4" or "WMV";
    public string PlayGlyph => IsVideo ? "\uE714" : "\uE768";
    public string Name => System.IO.Path.GetFileName(Path);
    public string Duration => Length is { } time ? FormatDuration(time) : "—";
    public string Size => FormatSize(Bytes);
    internal static string FormatDuration(TimeSpan time) => $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    internal static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824d:F2} GB",
        >= 1 << 20 => $"{bytes / 1048576d:F1} MB",
        _ => $"{bytes / 1024d:F1} KB"
    };
}

internal sealed class RecordingStore(LibraryDatabase? library = null)
{
    internal LibraryDatabase? Library { get; private set; } = library;
    internal string? LibraryWarning { get; private set; }
    internal void Fallback(string warning)
    {
        LibraryWarning = warning;
        Library = null;
    }
    internal string Reserve(string directory, RecordingOptions options, string? contact, bool video, int attempt = 1)
    {
        Directory.CreateDirectory(directory);
        var name = options.FileStem(DateTime.Now, contact, video);
        var extension = options.Extension(video);
        for (int copy = attempt; ; copy++)
        {
            var path = Path.Combine(directory, name + (copy == 1 ? "" : $" ({copy})") + extension);
            try
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return path;
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 80 or 183) { }
        }
    }

    internal void Interrupt(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        bool empty = info.Length == 0;
        if (!empty && info.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            try { using var reader = new WaveFileReader(path); empty = reader.Length == 0; }
            catch (Exception e) when (Unreadable(e)) { /* Preserve damaged recordings. */ }
        }
        if (empty) File.Delete(path);
        else File.WriteAllText(path + ".interrupted", string.Empty);
    }

    private static bool Unreadable(Exception e) => e is IOException or InvalidDataException or FormatException or COMException or
        ArgumentException or UnauthorizedAccessException or NotSupportedException or OverflowException or InvalidOperationException;

    internal RecordingFile[] List(string directory, IEnumerable<string> active)
    {
        if (NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(directory)) throw new IOException("离线模式下请选择本地录制目录。");
        if (Library != null) return Library.Scan(directory, active);
        Directory.CreateDirectory(directory);
        var excluded = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
        return new DirectoryInfo(directory).EnumerateFiles().Where(f => !excluded.Contains(f.FullName) &&
                Supports(f.Extension))
            .OrderByDescending(f => f.LastWriteTimeUtc).Select(Read).ToArray();
    }

    internal static bool Supports(string extension) => extension.ToLowerInvariant() is ".wav" or ".mp3" or ".m4a" or ".mp4" or ".wmv";

    internal static RecordingFile Read(FileInfo file)
    {
        string path = file.FullName;
        long bytes = 0;
        try
        {
            bytes = file.Length;
            TimeSpan duration;
            if (file.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new WaveFileReader(path);
                if (reader.Length <= 0 || reader.WaveFormat.AverageBytesPerSecond <= 0) throw new InvalidDataException();
                duration = reader.TotalTime;
            }
            else
            {
                using var reader = new MediaFoundationReader(path);
                duration = reader.TotalTime;
                if (duration <= TimeSpan.Zero) throw new InvalidDataException();
            }
            return new(path, duration, bytes, File.Exists(path + ".interrupted") ? "中断" : "已保存")
                { Created = file.LastWriteTime, ModifiedTicks = file.LastWriteTimeUtc.Ticks };
        }
        catch (Exception e) when (Unreadable(e))
        {
            return new(path, null, bytes, "不可读取") { Created = file.LastWriteTime, ModifiedTicks = file.LastWriteTimeUtc.Ticks };
        }
    }
}
