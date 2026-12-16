using System.Security.Cryptography;
using CallJot.Settings;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    internal async Task<string> FingerprintAsync(RecordingFile file, CancellationToken token)
    {
        string id = file.MediaId.ToString("N");
        if (!file.Missing)
        {
            NetworkPolicy.RequireLocal(file.Path);
            var info = new FileInfo(file.Path);
            if (!info.Exists || info.Length != file.Bytes || info.LastWriteTimeUtc.Ticks != file.ModifiedTicks)
                throw new IOException("文件已变化，请刷新资料库。");
        }
        lock (Gate)
        {
            using var db = Open();
            using var cmd = Sql(db, null, "SELECT digest FROM media_hash WHERE media_id=@p0 AND bytes=@p1 AND modified=@p2", id, file.Bytes, file.ModifiedTicks);
            if (cmd.ExecuteScalar() is string cached) return cached;
        }
        if (file.Missing) return "";
        await using var input = File.OpenRead(file.Path);
        string digest = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
        token.ThrowIfCancellationRequested();
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            RequireCurrent(db, tx, file);
            Execute(db, tx, "INSERT OR REPLACE INTO media_hash VALUES(@p0,@p1,@p2,@p3)", id, file.Bytes, file.ModifiedTicks, digest);
            tx.Commit();
        }
        return digest;
    }

    internal async Task<RecordingFile?> ImportMediaAsync(string path, string? copyDirectory,
        Func<RecordingFile, Task<bool>> acceptDuplicate, CancellationToken token, string? authorizedFolder = null)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        bool InScope(string candidate) => authorizedFolder == null ||
            string.Equals(Path.GetDirectoryName(candidate), Path.TrimEndingDirectorySeparator(Path.GetFullPath(authorizedFolder)), StringComparison.OrdinalIgnoreCase) &&
            !NetworkPolicy.IsNetworkPath(candidate) && File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) == 0;
        if (!InScope(path)) throw new IOException("文件不在授权的本机目录内。");
        NetworkPolicy.RequireLocal(path);
        if (!RecordingStore.Supports(Path.GetExtension(path))) throw new InvalidDataException("不支持的媒体格式");
        await using var source = File.OpenRead(path);
        if (source.Length == 0) throw new InvalidDataException("无法导入空文件");
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(source, token));
        foreach (var existing in Query().Where(f => f.Bytes == source.Length))
        {
            token.ThrowIfCancellationRequested();
            if (!existing.Missing && existing.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("文件已在资料库中");
            if (!InScope(existing.Path) || NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(existing.Path))
            {
                lock (Gate)
                {
                    using var db = Open();
                    using var hash = Sql(db, null, "SELECT digest FROM media_hash WHERE media_id=@p0 AND bytes=@p1 AND modified=@p2",
                        existing.MediaId.ToString("N"), existing.Bytes, existing.ModifiedTicks);
                    if (hash.ExecuteScalar() as string != digest) continue;
                }
            }
            else if (await FingerprintAsync(existing, token) != digest) continue;
            if (!await acceptDuplicate(existing)) return null;
            break;
        }
        token.ThrowIfCancellationRequested();
        string destination = path;
        string? temporary = null;
        bool copied = false;
        try
        {
            if (copyDirectory != null)
            {
                NetworkPolicy.RequireLocal(copyDirectory);
                Directory.CreateDirectory(copyDirectory);
                destination = Path.Combine(copyDirectory, Path.GetFileName(path));
                temporary = Path.Combine(copyDirectory, Guid.NewGuid().ToString("N") + ".import");
                source.Position = 0;
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    await source.CopyToAsync(stream, token);
                token.ThrowIfCancellationRequested();
            }
            lock (Gate)
            {
                token.ThrowIfCancellationRequested();
                using var db = Open();
                using var tx = db.BeginTransaction();
                if (writing.Contains(destination) || HasMedia(db, tx, destination, Guid.Empty)) throw new IOException("路径已在使用中");
                if (temporary != null) { File.Move(temporary, destination); copied = true; }
                var file = RecordingStore.Read(new FileInfo(destination)) with { Referenced = !copied };
                if (!file.Playable) throw new InvalidDataException("无法读取媒体，请检查文件和编解码器");
                token.ThrowIfCancellationRequested();
                Insert(db, tx, file);
                Execute(db, tx, "INSERT INTO media_hash VALUES(@p0,@p1,@p2,@p3)", file.MediaId.ToString("N"), file.Bytes, file.ModifiedTicks, digest);
                tx.Commit();
                copied = false;
                return file;
            }
        }
        finally
        {
            if (temporary != null) File.Delete(temporary);
            if (copied) File.Delete(destination);
        }
    }
}
