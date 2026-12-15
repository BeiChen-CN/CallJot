using System.Text.Json;
using CallJot.Settings;

namespace CallJot.Recovery;

internal sealed record RecoveryLog(string Name, RecordingOptions Options, bool Video, DateTimeOffset Created,
    int Completed, long RecordedTicks, bool Paused, bool Saved, long[] Marks)
{
    internal const string FileName = "capture.json";
    internal static RecoveryLog? Read(string folder)
    {
        var path = Path.Combine(folder, FileName);
        if (new FileInfo(path) is not { Exists: true, Length: > 0 and <= 8388608 } info ||
            info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        try
        {
            using var input = File.OpenRead(path);
            var log = JsonSerializer.Deserialize<RecoveryLog>(input);
            if (log is not { Options.Valid: true, Completed: >= 0 and <= 100000, RecordedTicks: >= 0, Marks: not null } ||
                string.IsNullOrWhiteSpace(log.Name) || log.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                log.Name is "." or ".." || log.Marks.Any(t => t < 0)) return null;
            return log;
        }
        catch (JsonException) { return null; }
    }

    internal void Save(string folder)
    {
        string path = Path.Combine(folder, FileName), tmp = path + ".tmp";
        using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, this);
            output.Flush(true);
        }
        File.Move(tmp, path, true);
    }
}
