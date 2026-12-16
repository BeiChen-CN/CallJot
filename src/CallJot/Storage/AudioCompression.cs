using CallJot.Audio;
using CallJot.Recording;
using CallJot.Settings;
using NAudio.Wave;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    internal static bool CanCompress(RecordingFile file, int days, DateTimeOffset now) =>
        days is 30 or 90 or 180 or 365 && file.Created < now.AddDays(-days) && file.Format == "WAV" &&
        file.Playable && file.Length > TimeSpan.Zero && Skip(file) == null;

    internal bool Compress(RecordingFile file, int days, DateTimeOffset now, CancellationToken token)
    {
        if (!CanCompress(file, days, now)) return false;
        token.ThrowIfCancellationRequested();
        string output = Path.ChangeExtension(file.Path, ".flac");
        if (Path.Exists(output)) throw new IOException("同名 FLAC 已存在，已跳过。");
        var work = Path.Combine(Path.GetDirectoryName(file.Path)!, ".calljot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var temp = Path.Combine(work, "converted.flac");
        try
        {
            using (var input = File.OpenRead(file.Path))
            {
                if (input.Length != file.Bytes || File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks != file.ModifiedTicks) throw new IOException("原始文件已变化。");
                using var wav = new WaveFileReader(input);
                if (wav.WaveFormat is not { SampleRate: 48000, BitsPerSample: 16, Channels: 2, Encoding: WaveFormatEncoding.Pcm }) return false;
                AudioExportSession.Encode(file.Path, temp, new() { Audio = AudioFormat.Flac });
                if (new FileInfo(temp).Length >= file.Bytes) return false;
                using var flac = new MediaFoundationReader(temp);
                byte[] a = new byte[65536], b = new byte[65536];
                while (wav.Position < wav.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(wav.Length - wav.Position, a.Length);
                    wav.ReadExactly(a.AsSpan(0, n));
                    flac.ReadExactly(b.AsSpan(0, n));
                    if (!a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, n))) throw new InvalidDataException("无损校验失败，保留原件。");
                }
                if (flac.Read(b, 0, 4) != 0) throw new InvalidDataException("成品末尾存在额外采样。");
            }
            lock (Gate)
            {
                token.ThrowIfCancellationRequested();
                if (!CanCompress(Query().Single(f => f.MediaId == file.MediaId), days, now)) return false;
                using var db = Open();
                using var tx = db.BeginTransaction();
                RequireCurrent(db, tx, file);
                var current = new FileInfo(file.Path);
                if (current.Length != file.Bytes || current.LastWriteTimeUtc.Ticks != file.ModifiedTicks ||
                    (current.Attributes & FileAttributes.ReparsePoint) != 0 || File.Exists(file.Path + ".interrupted"))
                    throw new IOException("原件已更改，取消压缩。");
                if (writing.Contains(output) || HasMedia(db, tx, output, Guid.Empty)) throw new IOException("目标已在使用中。");
                var id = Guid.NewGuid();
                string trash = Path.Combine(Root, "Trash", id.ToString("N"), file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
                MoveWithRollback(temp, output, () => MoveWithRollback(file.Path, trash, () =>
                {
                    token.ThrowIfCancellationRequested();
                    var converted = new FileInfo(output);
                    var media = file.MediaId.ToString("N");
                    Execute(db, tx, "UPDATE media SET path=@p1,bytes=@p2,modified_ticks=@p3 WHERE id=@p0", media,
                        output, converted.Length, converted.LastWriteTimeUtc.Ticks);
                    Execute(db, tx, "DELETE FROM media_hash WHERE media_id=@p0", media);
                    Execute(db, tx, "INSERT INTO media(id,recording_id,path,original_path,bytes,modified_ticks,duration_ticks,status) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7)",
                        id.ToString("N"), file.RecordingId.ToString("N"), trash, file.Path, file.Bytes, File.GetLastWriteTimeUtc(trash).Ticks, file.Length?.Ticks, file.Status);
                    tx.Commit();
                }));
            }
            return true;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); Directory.Delete(work); }
    }
}
