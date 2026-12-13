using System.Globalization;
using System.Security.Cryptography;
using NAudio.Wave;

namespace CallJot.Storage;

internal record RecordingFile(string Path, TimeSpan? Length, long Bytes, string Status)
{
    public bool Playable => Length.HasValue;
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

internal sealed class RecordingStore
{
    internal string Reserve(string directory)
    {
        Directory.CreateDirectory(directory);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        while (true)
        {
            var path = Path.Combine(directory, $"{stamp}_{RandomNumberGenerator.GetHexString(8)}.wav");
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
        if (!empty)
        {
            try { using var reader = new WaveFileReader(path); empty = reader.Length == 0; }
            catch (Exception e) when (Unreadable(e)) { /* Preserve damaged recordings. */ }
        }
        if (empty) File.Delete(path);
        else File.WriteAllText(path + ".interrupted", string.Empty);
    }

    private static bool Unreadable(Exception e) => e is IOException or InvalidDataException or FormatException or
        ArgumentException or UnauthorizedAccessException or NotSupportedException or OverflowException or InvalidOperationException;

    internal RecordingFile[] List(string directory, IEnumerable<string> active)
    {
        Directory.CreateDirectory(directory);
        var excluded = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
        return new DirectoryInfo(directory).EnumerateFiles("*.wav").Where(f => !excluded.Contains(f.FullName))
            .OrderByDescending(f => f.LastWriteTimeUtc).Select(Read).ToArray();
    }

    internal static RecordingFile Read(FileInfo file)
    {
        string path = file.FullName;
        long bytes = 0;
        try
        {
            bytes = file.Length;
            using var reader = new WaveFileReader(path);
            if (reader.Length <= 0 || reader.WaveFormat.AverageBytesPerSecond <= 0) throw new InvalidDataException();
            return new(path, reader.TotalTime, bytes, File.Exists(path + ".interrupted") ? "中断" : "已保存");
        }
        catch (Exception e) when (Unreadable(e)) { return new(path, null, bytes, "不可读取"); }
    }
}
