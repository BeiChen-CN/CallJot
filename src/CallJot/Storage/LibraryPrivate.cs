using CallJot.Plugins;
using CallJot.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    internal string PrivateFolder => Path.Combine(Root, "Private");

    internal FileInfo[] PrivateFiles() => Directory.Exists(PrivateFolder)
        ? new DirectoryInfo(PrivateFolder).EnumerateFiles("*.cjseal").OrderByDescending(f => f.LastWriteTimeUtc).ToArray() : [];

    internal static void CopyPrivate(string source, string destination, CancellationToken token = default)
    {
        NetworkPolicy.RequireLocal(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $"{Guid.NewGuid():N}.tmp");
        using var input = File.OpenRead(source);
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                var hash = CopyAndHash(input, output, buffer, input.Length, token);
                output.Flush(true);
                output.Position = 0;
                if (CopyAndHash(output, Stream.Null, buffer, output.Length, token) != hash) throw new InvalidDataException("备份密文校验失败。");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally { File.Delete(temporary); }
    }

    internal RecordingFile[] PreviewSeal(RecordingFile file) => ReadTranscript(db =>
    {
        string id = file.RecordingId.ToString("N");
        var files = Rows(db, null, false, id);
        using var blocked = Sql(db, null, """
            SELECT 1 FROM media WHERE recording_id=@p0 AND original_path IS NOT NULL
            UNION ALL SELECT 1 FROM transcript_jobs WHERE recording_id=@p0 AND state IN (@p1,@p2,@p3)
            """, id, (int)JobState.Queued, (int)JobState.Running, (int)JobState.Waiting);
        if (blocked.ExecuteScalar() != null) throw new IOException("请先还原同次通话的回收项，并完成等待中的转写任务。");
        if (!files.Any(f => f.MediaId == file.MediaId) || files.Any(f => f.Missing || f.TextOnly || f.Referenced || f.Protected ||
            writing.Contains(f.Path) || NetworkPolicy.IsNetworkPath(f.Path) || Path.Exists(f.Path + ".interrupted")))
            throw new IOException("仅可加密完整的本机通话。请检查缺失、受保护、外部引用或中断的录制。");
        return files;
    });

    // A hard link would keep a second plaintext name after deleting the selected directory entry.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileStandardInfo info, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo { public long Allocation, Length; public uint Links; public byte DeletePending, Directory; }

    internal string Seal(RecordingFile[] confirmed, string password, string recovery, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var first = confirmed.First();
        string id = first.RecordingId.ToString("N");
        if (NetworkPolicy.IsNetworkPath(PrivateFolder)) throw new IOException("加密库必须位于本机磁盘。");
        var folder = Directory.CreateDirectory(PrivateFolder);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("加密库不能使用目录链接。");
        string target = Path.Combine(PrivateFolder, $"{Guid.NewGuid():N}.cjseal");
        string temporary = target + ".tmp";
        var sources = new List<FileStream>(confirmed.Length);
        SqliteConnection connection;
        lock (Gate) connection = Open();
        using var db = connection;
        using var version = Sql(db, null, "PRAGMA data_version");
        long revision = (long)version.ExecuteScalar()!;
        bool published = false, keep = false;
        try
        {
            var files = PreviewSeal(first);
            if (files.Length != confirmed.Length || !files.Zip(confirmed).All(pair => pair.First.MediaId == pair.Second.MediaId &&
                pair.First.Path == pair.Second.Path && pair.First.ModifiedTicks == pair.Second.ModifiedTicks && pair.First.Bytes == pair.Second.Bytes))
                throw new IOException("通话文件已变化，请重新确认。");
            foreach (var file in files)
            {
                var source = OpenForDeletion(file.Path);
                sources.Add(source);
                if (!GetFileInformationByHandleEx(source.SafeFileHandle, 1, out var info, (uint)Marshal.SizeOf<FileStandardInfo>()) ||
                    info.Links != 1 || source.Length != file.Bytes || File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks != file.ModifiedTicks)
                    throw new IOException("媒体有其他硬链接、已变化或无法独占读取，请检查后重试。");
            }
            var buffer = new byte[81920];
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var encrypted = PrivateRecording.Create(output, password, recovery))
                using (var zip = new ZipArchive(encrypted, ZipArchiveMode.Create, true))
                {
                    var media = new ArchivedMedia[files.Length];
                    for (int i = 0; i < files.Length; i++)
                    {
                        var file = files[i];
                        var notes = ReadBookmarkNotes(db, file.MediaId).ToDictionary(n => n.Ticks, n => n.Note);
                        var item = new ArchivedMedia(file.MediaId, file.Name, file.Bytes, file.ModifiedTicks, file.Status, file.Resume,
                            file.Bookmarks, false, file.Length, BookmarkNotes: notes.Count == 0 ? null : notes);
                        using var entry = zip.CreateEntry(MediaEntry(item), CompressionLevel.NoCompression).Open();
                        media[i] = item with { Sha256 = CopyAndHash(sources[i], entry, buffer, file.Bytes, token) };
                    }
                    var current = files[0];
                    var versions = ReadVersions(db, recording: id).ToArray();
                    var summaries = versions.SelectMany(v => ReadSummaries(db, v.Id).Reverse()).ToArray();
                    ArchivedCall[] calls = [new(current.RecordingId, current.Source, current.Created, media, current.Contact,
                        current.SplitChannels, current.Text, current.Summary, versions, new(current.Title ?? "", current.Tags, current.Favorite, current.Pinned))];
                    WriteManifest(zip, new(2, PortableSettings(new(), ""), calls, BackupImages(db, zip, id), summaries, ReviewData(db, calls)));
                }
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            published = true;
            // Reopen both credential slots against the published file before marking any source for deletion.
            using var verified = File.OpenRead(target);
            using (var primary = PrivateRecording.Open(verified, password))
                if (primary.Length == 0) throw new InvalidDataException("加密文件为空。");
            verified.Position = 0;
            using (var input = PrivateRecording.Open(verified, recovery))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
            {
                var manifest = ReadManifest(zip, input.Length);
                if (manifest.Calls is not [var call] || call.RecordingId != first.RecordingId || call.Media.Length != sources.Count)
                    throw new InvalidDataException("加密录制校验失败。");
                foreach (var item in call.Media)
                {
                    using var entry = zip.GetEntry(MediaEntry(item))!.Open();
                    if (CopyAndHash(entry, Stream.Null, buffer, item.Bytes, token) != item.Sha256) throw new InvalidDataException("媒体校验失败。");
                }
                foreach (var image in manifest.BookmarkImages!)
                {
                    using var entry = zip.GetEntry(ImageEntry(image))!.Open();
                    if (CopyAndHash(entry, Stream.Null, buffer, image.Bytes, token) != image.Sha256) throw new InvalidDataException("截图校验失败。");
                }
            }
            lock (Gate)
            {
                token.ThrowIfCancellationRequested();
                Execute(db, null, "PRAGMA secure_delete=ON; PRAGMA temp_store=MEMORY;");
                using var tx = db.BeginTransaction();
                using var check = Sql(db, tx, "PRAGMA data_version");
                if ((long)check.ExecuteScalar()! != revision) throw new IOException("资料库已变化，原件未移除，请重新确认。");
                foreach (var file in files) RequireCurrent(db, tx, file);
                // FTS5 normally retains tombstoned tokens. Discard its shadow tables and lazily rebuild from surviving rows.
                Execute(db, tx, "DROP TABLE IF EXISTS search_entries; DROP TABLE IF EXISTS library_fts;");
                if (Execute(db, tx, "DELETE FROM media WHERE recording_id=@p0", id) != files.Length ||
                    Execute(db, tx, "DELETE FROM recordings WHERE id=@p0", id) != 1) throw new IOException("无法移除原录制。");
                token.ThrowIfCancellationRequested();
                keep = true;
                int marked = 0;
                try
                {
                    for (; marked < sources.Count; marked++) SetDisposition(sources[marked], 1);
                    tx.Commit();
                }
                catch (Exception failure)
                {
                    List<Exception>? errors = null;
                    while (marked > 0)
                    {
                        try { SetDisposition(sources[--marked], 0); }
                        catch (IOException error) { (errors ??= [failure]).Add(error); }
                    }
                    if (errors != null) throw new IOException("部分原件未能恢复，请从本机加密库恢复已核验的密文。", new AggregateException(errors));
                    throw;
                }
            }
            return target;
        }
        finally
        {
            foreach (var source in sources) source.Dispose();
            if (published && !keep) File.Delete(target);
            else if (!published) File.Delete(temporary);
        }
    }

    internal string RestorePrivate(string path, string destination, string credential, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (NetworkPolicy.IsNetworkPath(path) || NetworkPolicy.IsNetworkPath(destination)) throw new IOException("请选择本机文件和目录。");
        using var file = File.OpenRead(path);
        using var input = PrivateRecording.Open(file, credential);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var manifest = ReadManifest(zip, input.Length);
        if (manifest.Calls is not [var call] || call.Media.Any(m => m.Missing || m.TextOnly || m.OriginalName != null))
            throw new InvalidDataException("请选择完整的单次通话加密文件。");
        return RestoreContents(zip, manifest, destination, token).OutputDirectory;
    }
}
