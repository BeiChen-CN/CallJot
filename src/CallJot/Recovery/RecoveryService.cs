using System.Globalization;
using CallJot.Recording;
using CallJot.Settings;
using CallJot.Video;

namespace CallJot.Recovery;

internal sealed record RecoveryCandidate(string Folder, RecoveryLog Log, bool AudioOnly)
{
    internal bool Video => Log.Video && !AudioOnly;
    internal string Extension => Video ? Log.Options.Extension(true) : ".wav";
    internal int Expected => Log.Completed + (Log.Paused ? 0 : 1);
    internal string Receipt => Path.Combine(Folder, Video ? "video.recovered" : "audio.recovered");
}

internal static class RecoveryService
{
    internal static RecoveryCandidate[] Scan(string outputDirectory) => Scan(outputDirectory, default);

    internal static RecoveryCandidate[] Scan(string outputDirectory, CancellationToken token)
    {
        NetworkPolicy.RequireLocal(outputDirectory);
        var root = new DirectoryInfo(Path.Combine(outputDirectory, SegmentedSession.WorkFolder));
        if (!Regular(root.Parent!) || !Regular(root)) return [];
        var results = new List<RecoveryCandidate>();
        foreach (var folder in root.EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            if (!SessionFolder(folder)) continue;
            try
            {
                using var owner = Acquire(folder.FullName);
                if (RecoveryLog.Read(folder.FullName) is not { Saved: false } log) continue;
                Include(new(folder.FullName, log, false));
                if (log.Video) Include(new(folder.FullName, log, true));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Active sessions have an exclusive owner.lock. A session can also
                // disappear between enumeration and opening the lock.
            }
        }
        return results.OrderByDescending(item => item.Log.Created).ToArray();

        void Include(RecoveryCandidate item)
        {
            if (!Path.Exists(item.Receipt) && Segments(item).Any()) results.Add(item);
        }
    }

    private static bool Regular(FileSystemInfo entry) => entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) == 0;
    private static bool SessionFolder(DirectoryInfo folder) => folder.Name.Length == 32 && Guid.TryParseExact(folder.Name, "N", out _) && Regular(folder);

    private static FileStream Acquire(string folder)
    {
        NetworkPolicy.RequireLocal(folder);
        var session = new DirectoryInfo(folder);
        var owner = new FileInfo(Path.Combine(folder, "owner.lock"));
        if (session.Parent is not { Name: SegmentedSession.WorkFolder, Parent: { } output } root ||
            !Regular(output) || !Regular(root) || !SessionFolder(session) || !Regular(owner)) throw new IOException("找不到有效的录制会话。");
        return owner.Open(FileMode.Open, FileAccess.Read, FileShare.None);
    }

    private static IEnumerable<(int Number, string Path)> Segments(RecoveryCandidate item)
    {
        var extension = item.Log.Video ? item.Log.Options.Extension(true) : ".wav";
        foreach (var file in new DirectoryInfo(item.Folder).EnumerateFiles())
        {
            string name = file.Name;
            if (name.Length < 10 || !int.TryParse(name.AsSpan(0, 6), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                || number < 1 || number > item.Expected) continue;
            if (item.AudioOnly ? !AudioCompanion(name, extension) : !name.AsSpan(6).Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
            if (Regular(file) && file.Length > 0) yield return (number, file.FullName);
        }
    }

    private static bool AudioCompanion(string name, string extension)
    {
        // VideoSession keeps 000001.mp4.<guid>.wav.partial while capturing and
        // drops the .partial suffix when a graceful stop reports an encoder error.
        var suffix = name.AsSpan(6);
        if (!suffix.StartsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
        suffix = suffix[extension.Length..];
        return suffix.Length >= 37 && suffix[0] == '.' && Guid.TryParseExact(suffix.Slice(1, 32), "N", out _)
            && (suffix[33..].Equals(".wav.partial", StringComparison.OrdinalIgnoreCase) || suffix[33..].Equals(".wav", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> RenderAsync(RecoveryCandidate item, string path, CancellationToken token)
    {
        if (RecoveryLog.Read(item.Folder) is not { Saved: false } current || current.Created != item.Log.Created ||
            current.Video != item.Log.Video || current.Options != item.Log.Options || current.Completed != item.Log.Completed ||
            current.Paused != item.Log.Paused || Path.Exists(item.Receipt)) throw new IOException("录制状态已更改，请刷新后重试。");
        var clips = new SortedDictionary<int, string>();
        foreach (var (number, source) in Segments(item))
        {
            token.ThrowIfCancellationRequested();
            if (!clips.TryAdd(number, source)) throw new InvalidDataException($"第 {number} 段有多个同名来源，原文件已保留。");
        }
        var recovered = new List<int>(clips.Count);
        if (item.Video) await JoinMovieAsync(item.Log.Options, clips, path, recovered, token);
        else WaveRepair.Join(clips, path, recovered, token);
        token.ThrowIfCancellationRequested();

        var gaps = new List<string>();
        int next = 1;
        foreach (int number in recovered.Append(item.Expected + 1))
        {
            if (number > next) gaps.Add(number == next + 1 ? next.ToString() : $"{next}–{number - 1}");
            next = number + 1;
        }
        string report = $"已恢复 {recovered.Count} 段";
        if (gaps.Count > 0) report += $"，缺失或损坏的第 {string.Join("、", gaps)} 段已跳过";
        if (!item.Log.Paused) report += "。中断处可能缺少末尾内容";
        return report;
    }

    private static async Task JoinMovieAsync(RecordingOptions options, SortedDictionary<int, string> clips,
        string path, List<int> recovered, CancellationToken token)
    {
        var valid = new List<string>(clips.Count);
        TimeSpan expected = default;
        foreach (var (index, clip) in clips)
        {
            token.ThrowIfCancellationRequested();
            try { expected += await MovieTools.ValidateAsync(clip, token); }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
            {
                continue;
            }
            valid.Add(clip);
            recovered.Add(index);
        }
        if (valid.Count == 0) throw new InvalidDataException("没有可播放的视频分段，原文件已保留。若列表中有伴随音频，可单独恢复。");
        if (valid.Count == 1)
        {
            using var input = File.OpenRead(valid[0]);
            using var output = File.OpenWrite(path);
            await input.CopyToAsync(output, token);
        }
        else await MovieTools.JoinAsync(valid, path, options, token);
        var duration = await MovieTools.ValidateAsync(path, token);
        if (Math.Abs((duration - expected).TotalSeconds) > .25 + valid.Count / (double)options.FrameRate)
            throw new InvalidDataException("恢复后的视频时长与分段不符，原文件已保留。");
    }

    internal static Task<(FileStream Stream, string Summary)> PreviewAsync(RecoveryCandidate item, CancellationToken token) => Task.Run(async () =>
    {
        using var owner = Acquire(item.Folder);
        string path = Path.Combine(Path.GetTempPath(), $"CallJot-{Guid.NewGuid():N}{item.Extension}");
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            string summary = await RenderAsync(item, path, token);
            return (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.DeleteOnClose), summary);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }, token);

    internal static async Task<string> RecoverAsync(RecoveryCandidate candidate, string destinationFolder) =>
        (await SaveAsync(candidate, destinationFolder, default)).Path;

    internal static Task<(string Path, string Summary)> SaveAsync(RecoveryCandidate item, string destinationFolder, CancellationToken token) => Task.Run(async () =>
    {
        using var owner = Acquire(item.Folder);
        var destination = new DirectoryInfo(destinationFolder);
        NetworkPolicy.RequireLocal(destination.FullName);
        if (Path.Exists(item.Receipt))
        {
            var receipt = new FileInfo(item.Receipt);
            if (Regular(receipt) && receipt.Length <= 131072)
            {
                string existing = File.ReadAllText(receipt.FullName);
                if (string.Equals(Path.GetDirectoryName(existing), destination.FullName, StringComparison.OrdinalIgnoreCase) &&
                    Path.GetExtension(existing).Equals(item.Extension, StringComparison.OrdinalIgnoreCase) && Regular(new FileInfo(existing)))
                    return (existing, "副本已保存");
            }
            throw new IOException("此项目已另存，请刷新列表。");
        }
        var privateRoot = Path.GetDirectoryName(item.Folder)!;
        if (destination.FullName.Equals(privateRoot, StringComparison.OrdinalIgnoreCase) ||
            destination.FullName.StartsWith(privateRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请在录制临时目录以外另存副本。");
        destination.Create();
        if (!Regular(destination)) throw new IOException("请选择普通文件夹保存副本。");
        // Render next to the destination so the final move is atomic. Neither
        // incomplete media nor in-progress transcodes enter the recording list.
        string stage = Path.Combine(destination.FullName, $".calljot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        string media = Path.Combine(stage, "copy" + item.Extension);
        using (File.Open(media, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            string summary = await RenderAsync(item, media, token);
            string path = Publish(item, destination.FullName, media, summary);
            return (path, summary);
        }
        finally
        {
            File.Delete(media);
            Directory.Delete(stage);
        }
    }, token);

    private static string Publish(RecoveryCandidate item, string destination, string media, string summary)
    {
        var naming = new RecordingOptions { Template = item.AudioOnly ? "恢复音频_{联系人}" : "恢复_{联系人}" };
        string stem = naming.FileStem(item.Log.Created.LocalDateTime, Path.GetFileNameWithoutExtension(item.Log.Name), item.Video);
        string path = Path.Combine(destination, stem + item.Extension);
        for (int i = 2; Path.Exists(path) || Path.Exists(path + ".interrupted"); i++)
            path = Path.Combine(destination, $"{stem} ({i}){item.Extension}");

        // Publish the interrupted status before the media becomes visible. A
        // receipt belongs to just this output kind, leaving any audio salvage available.
        string pending = Path.Combine(item.Folder, $"{Guid.NewGuid():N}.tmp");
        var receipt = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (receipt)
            {
                receipt.Write(System.Text.Encoding.UTF8.GetBytes(path));
                receipt.Flush(true);
            }
            string marker = path + ".interrupted";
            var status = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (status) status.Write(System.Text.Encoding.UTF8.GetBytes(summary));
                File.Move(media, path);
                try { File.Move(pending, item.Receipt); }
                catch { File.Move(path, media); throw; }
            }
            catch { File.Delete(marker); throw; }
            return path;
        }
        finally { File.Delete(pending); }
    }
}
