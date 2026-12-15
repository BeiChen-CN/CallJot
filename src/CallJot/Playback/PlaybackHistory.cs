using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CallJot.Settings;

namespace CallJot.Playback;

internal sealed class PlaybackHistory
{
    private sealed record State(TimeSpan Resume, List<TimeSpan>? Bookmarks);

    internal static readonly TimeSpan MinimumGap = TimeSpan.FromMilliseconds(250);
    private readonly string _path;
    private readonly TimeSpan _duration;
    private readonly List<TimeSpan> _bookmarks = [];

    private PlaybackHistory(string path, TimeSpan duration)
    {
        _path = path;
        _duration = duration;
        Bookmarks = _bookmarks.AsReadOnly();
    }

    public TimeSpan Resume
    {
        get;
        set => field = value >= TimeSpan.Zero && value < _duration ? value : TimeSpan.Zero;
    }

    public IReadOnlyList<TimeSpan> Bookmarks { get; }

    public static PlaybackHistory Load(string audioPath, TimeSpan duration, string? storageDirectory = null)
    {
        var file = new FileInfo(audioPath);
        string Key(string path)
        {
            string identity = FormattableString.Invariant($"{path.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".json";
        }
        storageDirectory ??= Path.Combine(UserPaths.Data, "Playback");
        var history = new PlaybackHistory(Path.Combine(storageDirectory, Key(file.FullName)), duration);
        var readPath = history._path;
        if (!File.Exists(readPath) && string.Equals(file.DirectoryName, UserPaths.Recordings, StringComparison.OrdinalIgnoreCase))
            readPath = Path.Combine(storageDirectory, Key(UserPaths.LegacyRecording(file.Name)));
        State? state;
        try
        {
            using var stream = File.OpenRead(readPath);
            state = JsonSerializer.Deserialize<State>(stream);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return history;
        }

        history.Resume = state?.Resume ?? TimeSpan.Zero;
        if (state?.Bookmarks is { } bookmarks)
            foreach (var position in bookmarks)
                history.Add(position);
        return history;
    }

    public bool Add(TimeSpan position)
    {
        if (position < TimeSpan.Zero || position >= _duration) return false;
        int index = _bookmarks.BinarySearch(position);
        if (index >= 0) return false;
        index = ~index;
        if (index > 0 && position - _bookmarks[index - 1] < MinimumGap) return false;
        if (index < _bookmarks.Count && _bookmarks[index] - position < MinimumGap) return false;
        _bookmarks.Insert(index, position);
        return true;
    }

    public void Remove(TimeSpan position) => _bookmarks.Remove(position);

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp))
                JsonSerializer.Serialize(stream, new State(Resume, _bookmarks));
            File.Move(temp, _path, true);
        }
        finally { File.Delete(temp); }
    }
}
