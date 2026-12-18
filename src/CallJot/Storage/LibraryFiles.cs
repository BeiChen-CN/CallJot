using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    private enum FileChange { Move, Recycle, Restore, Relink }

    internal void Rename(RecordingFile file, string newName) =>
        ChangePath(file, NamedPath(file.Path, newName), FileChange.Move);

    internal void Move(RecordingFile file, string folder) =>
        ChangePath(file, Path.Combine(Path.GetFullPath(folder), file.Name), FileChange.Move);

    internal void Recycle(RecordingFile file, bool keepText = false) =>
        ChangePath(file, Path.Combine(Root, "Trash", file.MediaId.ToString("N"), file.Name), FileChange.Recycle, keepText);

    internal void RestoreFile(RecordingFile file, string? newName = null)
    {
        var original = file.OriginalPath ?? throw new IOException("只能还原回收站中的文件。");
        ChangePath(file, newName == null ? original : NamedPath(original, newName), FileChange.Restore);
    }

    internal void Relink(RecordingFile file, string path) =>
        ChangePath(file, Path.GetFullPath(path), FileChange.Relink);

    private static string NamedPath(string path, string name)
    {
        if (!SafeMediaName(name) || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)))
            throw new ArgumentException("请输入有效的文件名，包含原扩展名，不含目录。");
        return Path.Combine(Path.GetDirectoryName(path)!, name);
    }

    private void RequireCurrent(SqliteConnection db, SqliteTransaction tx, RecordingFile file)
    {
        using var row = Sql(db, tx, """
            SELECT 1 FROM media WHERE id=@p0 AND recording_id=@p1 AND path COLLATE BINARY=@p2
                AND original_path IS @p3 AND bytes=@p4 AND modified_ticks=@p5 AND missing=@p6
            """, file.MediaId.ToString("N"), file.RecordingId.ToString("N"), file.Path, file.OriginalPath,
            file.Bytes, file.ModifiedTicks, file.Missing);
        if (writing.Contains(file.Path) || row.ExecuteScalar() == null)
            throw new IOException("文件正在录制或资料库记录已更改，请刷新后重试。");
    }

    private static bool HasMedia(SqliteConnection db, SqliteTransaction tx, string path, Guid except)
    {
        using var row = Sql(db, tx, "SELECT 1 FROM media WHERE path=@p0 AND missing=0 AND id<>@p1", path, except.ToString("N"));
        return row.ExecuteScalar() != null;
    }

    private void ChangePath(RecordingFile file, string target, FileChange change, bool keepText = false)
    {
        bool relink = change == FileChange.Relink;
        if (!relink && file.Referenced) throw new IOException("外部引用不会移动或删除原文件。");
        Settings.NetworkPolicy.RequireLocal(target);
        if (!relink) Settings.NetworkPolicy.RequireLocal(file.Path);
        if (file.Missing != relink || (file.OriginalPath != null) != (change == FileChange.Restore))
            throw new IOException("仅可重新指定缺失的录音，回收站中的文件请先还原。");
        if (!SafeMediaName(Path.GetFileName(target)) ||
            !Path.GetExtension(file.Path).Equals(Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择有效的文件名并保留原扩展名。");

        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            RequireCurrent(db, tx, file);
            if (change == FileChange.Recycle)
            {
                using var protect = Sql(db, tx, "SELECT 1 FROM protected_calls WHERE id=@p0", file.RecordingId.ToString("N"));
                if (protect.ExecuteScalar() != null) throw new IOException("请先解除重要项目保护。");
                if (keepText)
                {
                    var latest = ReadVersions(db, file.MediaId, tx).FirstOrDefault();
                    if (latest == null || string.IsNullOrWhiteSpace(latest.Text)) throw new IOException("需要完整的逐字稿版本才能仅回收媒体。");
                    using var images = Sql(db, tx, "SELECT 1 FROM bookmark_images WHERE media_id=@p0 AND length(png)=0", file.MediaId.ToString("N"));
                    if (images.ExecuteScalar() != null) throw new IOException("截帧附件不完整，请先检查资料库。");
                    Execute(db, tx, "INSERT INTO retained_text VALUES(@p0)", file.MediaId.ToString("N"));
                }
            }
            if (writing.Contains(target) || HasMedia(db, tx, target, file.MediaId))
                throw new IOException("目标文件正在录制或已作为另一条录音加入资料库，无法合并。请选择其他文件或名称。");

            if (change is FileChange.Restore or FileChange.Relink)
                Execute(db, tx, "DELETE FROM retained_text WHERE media_id=@p0", file.MediaId.ToString("N"));
            bool samePath = file.Path.Equals(target, StringComparison.OrdinalIgnoreCase);
            bool sourceOccupied = relink && Path.Exists(file.Path);
            if (sourceOccupied && !samePath && !HasMedia(db, tx, file.Path, file.MediaId))
                throw new IOException("原路径已有文件，请刷新资料库后重试。");
            if (!relink && (target == file.Path || (!samePath && Path.Exists(target))))
                throw new IOException("目标位置已存在同名文件，请更换文件名。");

            string marker = file.Path + ".interrupted", newMarker = target + ".interrupted";
            // An externally replaced recording owns the marker now at the old path.
            bool moveMarker = !sourceOccupied && Path.Exists(marker);
            if (!samePath && (!relink || moveMarker) && Path.Exists(newMarker))
                throw new IOException("目标位置已有同名中断标记，请更换文件名。");

            if (relink)
            {
                using var handle = File.OpenHandle(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (RandomAccess.GetLength(handle) != file.Bytes)
                    throw new IOException("所选文件与原录音的大小不符，请选择原文件。");
                using var hash = Sql(db, tx, "SELECT digest FROM media_hash WHERE media_id=@p0", file.MediaId.ToString("N"));
                using var input = new FileStream(handle, FileAccess.Read);
                if (hash.ExecuteScalar() is string digest && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)) != digest)
                    throw new IOException("内容指纹不同，请选择原录制。");
                if (file.Referenced) Save(); else MoveMarker();
            }
            else
            {
                var source = new FileInfo(file.Path);
                if (source.Length != file.Bytes || source.LastWriteTimeUtc.Ticks != file.ModifiedTicks)
                    throw new IOException("原文件已更改，请刷新资料库后重试。");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                MoveWithRollback(file.Path, target, MoveMarker);
            }

            void MoveMarker()
            {
                if (moveMarker) MoveWithRollback(marker, newMarker, Save);
                else Save();
            }

            void Save()
            {
                var info = new FileInfo(target);
                if (info.Length != file.Bytes) throw new IOException("操作期间文件大小发生变化，请刷新后重试。");
                if (Execute(db, tx, """
                    UPDATE media SET path=@p1,original_path=@p2,modified_ticks=@p3,missing=0,
                        status=CASE WHEN @p4 AND status='已保存' THEN '中断' ELSE status END
                    WHERE id=@p0
                    """, file.MediaId.ToString("N"), target, change == FileChange.Recycle ? file.Path : null,
                    info.LastWriteTimeUtc.Ticks, File.Exists(newMarker)) != 1)
                    throw new IOException("无法更新文件记录。");
                tx.Commit();
            }
        }
    }

    // Nest these moves so a marker, SQL or commit failure unwinds both paths, without overwriting a new file.
    private static void MoveWithRollback(string source, string target, Action commit)
    {
        File.Move(source, target);
        try
        {
            // Across volumes Windows may report a successful copy despite failing to remove the source.
            if (!source.Equals(target, StringComparison.OrdinalIgnoreCase) && Path.Exists(source))
                throw new IOException("移动后原路径仍有文件。");
            commit();
        }
        catch (Exception failure)
        {
            try { File.Move(target, source); }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"操作失败且无法移回原位置，请检查 {target} 和 {source}。", new AggregateException(failure, rollback));
            }
            throw;
        }
    }

    internal void Purge(RecordingFile file)
    {
        if (file.OriginalPath == null) throw new IOException("只能彻底删除回收站中的文件。");
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            RequireCurrent(db, tx, file);
            using var media = file.Missing ? null : OpenForDeletion(file.Path);
            if (media == null ? Path.Exists(file.Path) :
                media.Length != file.Bytes || File.GetLastWriteTimeUtc(media.SafeFileHandle).Ticks != file.ModifiedTicks)
                throw new IOException("回收站中的文件已更改，无法彻底删除。");
            var markerPath = file.Path + ".interrupted";
            using var marker = Path.Exists(markerPath) ? OpenForDeletion(markerPath) : null;
            using var keep = Sql(db, tx, "SELECT 1 FROM retained_text WHERE media_id=@p0", file.MediaId.ToString("N"));
            if (keep.ExecuteScalar() != null)
            {
                Execute(db, tx, "UPDATE media SET missing=1,original_path=NULL,path=@p1 WHERE id=@p0", file.MediaId.ToString("N"), file.OriginalPath);
                DeleteOnCommit(marker, () => DeleteOnCommit(media, tx.Commit));
                return;
            }
            if (Execute(db, tx, "DELETE FROM media WHERE id=@p0", file.MediaId.ToString("N")) != 1)
                throw new IOException("无法移除文件记录。");
            Execute(db, tx, "DELETE FROM recordings WHERE id=@p0 AND NOT EXISTS(SELECT 1 FROM media WHERE recording_id=@p0)",
                file.RecordingId.ToString("N"));
            DeleteOnCommit(marker, () => DeleteOnCommit(media, tx.Commit));
        }
    }

    private static FileStream OpenForDeletion(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("无法彻底删除目录或指向其他位置的链接。");
        return new FileInfo(path).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
            FileShare.None, 1, FileOptions.None, null);
    }

    // Windows deletes the file when the exclusive handle closes. Cancel the disposition if SQLite cannot commit.
    private static void DeleteOnCommit(FileStream? stream, Action commit)
    {
        if (stream == null) { commit(); return; }
        SetDisposition(stream, 1);
        try { commit(); }
        catch (Exception failure)
        {
            try { SetDisposition(stream, 0); }
            catch (IOException rollback)
            {
                throw new IOException("无法撤销删除，请检查原文件与恢复副本。", new AggregateException(failure, rollback));
            }
            throw;
        }
    }

    private static void SetDisposition(FileStream stream, byte delete)
    {
        const int FileDispositionInfo = 4;
        if (!SetFileInformationByHandle(stream.SafeFileHandle, FileDispositionInfo, ref delete, 1))
        {
            var error = new Win32Exception(Marshal.GetLastPInvokeError());
            throw new IOException($"无法更改文件删除状态。{error.Message}", error);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte disposition, uint size);
}
