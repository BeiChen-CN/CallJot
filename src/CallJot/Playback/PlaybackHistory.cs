using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.Data.Sqlite;

namespace CallJot.Playback;

internal sealed class PlaybackHistory : IPlaybackHistory
{
    private sealed record State(TimeSpan Resume, List<TimeSpan>? Bookmarks);

    internal static readonly TimeSpan MinimumGap = TimeSpan.FromMilliseconds(250);
    private readonly string? _path;
    private readonly RecordingFile? file;
    private readonly TimeSpan _duration;
    private readonly List<TimeSpan> _bookmarks = [];

    private PlaybackHistory(string? path, TimeSpan duration, RecordingFile? media = null)
    {
        file = media;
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

    internal static PlaybackHistory Empty(TimeSpan duration) => new(null, duration);

    internal static PlaybackHistory Load(RecordingFile media, TimeSpan duration)
    {
        if (media.Database == null) return Load(media.Path, duration);
        try
        {
            var (position, marks) = media.Database.LoadHistory(media.MediaId);
            var history = new PlaybackHistory(null, duration, media) { Resume = position };
            foreach (var mark in marks) history.Add(mark);
            return history;
        }
        catch (SqliteException ex) { throw new IOException("无法读取播放记录", ex); }
    }

    public static PlaybackHistory Load(string audioPath, TimeSpan duration, string? storageDirectory = null) =>
        ReadLegacy(audioPath, duration, storageDirectory ?? Path.Combine(UserPaths.Data, "Playback"), out _, out _);

    internal static PlaybackHistory ReadLegacy(string audioPath, TimeSpan duration, string storageDirectory,
        out string? matched, out bool corrupt)
    {
        matched = null;
        corrupt = false;
        var file = new FileInfo(audioPath);
        string Key(string path)
        {
            string identity = FormattableString.Invariant($"{path.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".json";
        }
        var readPath = Path.Combine(storageDirectory, Key(file.FullName));
        var history = new PlaybackHistory(readPath, duration);
        if (!File.Exists(readPath) && string.Equals(file.DirectoryName, UserPaths.Recordings, StringComparison.OrdinalIgnoreCase))
            readPath = Path.Combine(storageDirectory, Key(UserPaths.LegacyRecording(file.Name)));
        State? state;
        try
        {
            using var stream = File.OpenRead(readPath);
            matched = readPath;
            state = JsonSerializer.Deserialize<State>(stream);
            corrupt = state == null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            corrupt = e is JsonException;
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
        if (file?.Database != null)
        {
            try { file.Database.SaveHistory(file.MediaId, Resume, Bookmarks); }
            catch (SqliteException ex) { throw new IOException("无法写入播放记录", ex); }
            return;
        }
        if (_path == null) throw new InvalidOperationException("播放记录未绑定文件");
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
