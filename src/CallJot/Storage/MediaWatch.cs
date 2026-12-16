using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using CallJot.Recording;
using CallJot.Settings;
using CallJot.Video;

namespace CallJot.Storage;

internal sealed partial class MediaWatch(LibraryDatabase database, AppSettings settings)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly record struct Observation(long Bytes, long Modified, TimeSpan? Since);
    private Dictionary<string, Observation> previous = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Observation> next = new(StringComparer.OrdinalIgnoreCase);

    internal bool Matches(LibraryDatabase db, AppSettings value) => db == database &&
        settings.WatchFolder == value.WatchFolder && settings.OutputDirectory == value.OutputDirectory &&
        settings.Vault.Folder == value.Vault.Folder && settings.Contacts.Equals(value.Contacts);

    internal static string CheckFolder(string path, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new IOException("请选择本机文件夹。");
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (NetworkPolicy.IsNetworkPath(folder)) throw new IOException("不能监听网络路径或映射的网络驱动器。");
        if (Inside(settings.OutputDirectory) || Inside(UserPaths.Recordings) || Inside(UserPaths.Data) || Inside(settings.Vault.Folder) ||
            settings.Contacts.Any(profile => Inside(profile.Folder)))
            throw new IOException("请选择录制目录（含联系人专用目录）、笔记库和声笺数据目录以外的文件夹。");
        CheckParents(new DirectoryInfo(folder));
        return folder;

        bool Inside(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            return folder.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Inspect from the drive down so a junction cannot redirect the next lookup to a share.
    private static void CheckParents(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent) CheckParents(parent);
        if (directory.Name.StartsWith(SegmentedSession.WorkFolder, StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(directory.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("不能监听链接、挂载点或声笺工作目录。");
    }

    [GeneratedRegex(@"(?:^|[._-])(?:tmp|temp|part|partial|download|crdownload|import|calljot|ai)(?:[._-]|$)|^片段-\d{8}-\d{6}\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedOrTemporary();

    [GeneratedRegex(@"^(.+)-\d+-\d+\.(?:wav|mp4)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExportedRange();

    private static bool Eligible(FileInfo file) =>
        (file.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Temporary | FileAttributes.Offline)) == 0 &&
        file.Name[0] is not ('.' or '~') && RecordingStore.Supports(file.Extension) && !GeneratedOrTemporary().IsMatch(file.Name) && file.Length > 0;

    // Only the caller's single background loop enters here. A null Since marks a handled version.
    internal async Task<(int Imported, int Invalid)> ScanAsync(TimeSpan now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string folder = CheckFolder(settings.WatchFolder, settings);
        HashSet<string>? known = null;
        int imported = 0, invalid = 0;
        next.Clear();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if (!Eligible(file)) continue;
            string path = file.FullName;
            if (!previous.TryGetValue(path, out var seen) || seen.Bytes != file.Length || seen.Modified != file.LastWriteTimeUtc.Ticks)
            {
                next[path] = new(file.Length, file.LastWriteTimeUtc.Ticks, now);
                continue;
            }
            next[path] = seen;
            if (seen.Since is not { } since || now - since < Interval) continue;
            known ??= database.Query().Where(f => !f.Missing).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var range = ExportedRange().Match(file.Name);
            if (known.Contains(path) || range.Success && known.Any(p => range.Groups[1].Value.Equals(Path.GetFileNameWithoutExtension(p), StringComparison.OrdinalIgnoreCase)))
            {
                next[path] = seen with { Since = null };
                continue;
            }

            CheckParents(file.Directory!);
            try
            {
                // First require exclusive access. Keep a read lease throughout validation and hashing
                // so a writer cannot resume or replace the file between those operations.
                file.Refresh();
                if (!Eligible(file)) continue;
                using (File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                using var lease = File.OpenRead(path);
                file.Refresh();
                if (!Eligible(file) || lease.Length != seen.Bytes || file.LastWriteTimeUtc.Ticks != seen.Modified)
                {
                    next.Remove(path);
                    continue;
                }
                if (File.Exists(path + ".interrupted")) continue;
                await ValidateAsync(file, lease, token);
                if (await database.ImportMediaAsync(path, null, static _ => Task.FromResult(false), token, authorizedFolder: folder) != null)
                {
                    known.Add(path);
                    imported++;
                }
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 2 or 3 or 32 or 33)
            {
                // Renamed, deleted or still in use. Require another quiet interval after a lock.
                next[path] = seen with { Since = now };
                continue;
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or ArgumentException or COMException or
                NotSupportedException or OverflowException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                invalid++;
            }
            next[path] = seen with { Since = null };
        }
        (previous, next) = (next, previous);
        return (imported, invalid);
    }

    private static async Task ValidateAsync(FileInfo file, FileStream lease, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Extension.ToLowerInvariant() is ".mp4" or ".wmv")
        {
            await MovieTools.ValidateAsync(file.FullName, token);
            return;
        }
        if (file.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            // WaveFileReader can clamp a truncated data chunk to a valid frame boundary.
            Span<byte> header = stackalloc byte[8];
            lease.ReadExactly(header);
            if (!header[..4].SequenceEqual("RIFF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != lease.Length - 8)
                throw new InvalidDataException("WAV 文件尚未写完。");
        }
        SegmentedSession.ValidateAudio(file.FullName, token);
    }
}
