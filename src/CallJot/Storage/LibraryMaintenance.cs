using CallJot.Settings;

namespace CallJot.Storage;

internal sealed record SpaceReport(long Audio, long Video, long Screenshots, long Models, long Trash, long References, long Encrypted);
internal sealed record RetentionCandidate(RecordingFile File, string? Reason)
{
    public override string ToString() => $"{Reason ?? "可回收"} · {File.Created.ToLocalTime():yyyy-MM-dd} · {File.DisplayTitle}";
}

internal sealed partial class LibraryDatabase
{
    internal void SetProtection(RecordingFile file, bool enabled)
    {
        lock (Gate)
        {
            using var db = Open();
            Execute(db, null, enabled ? "INSERT OR IGNORE INTO protected_calls VALUES(@p0)" : "DELETE FROM protected_calls WHERE id=@p0",
                file.RecordingId.ToString("N"));
        }
    }

    internal SpaceReport Space()
    {
        long audio = 0, video = 0, references = 0, trash = 0, images, models = 0;
        lock (Gate)
        {
            using var db = Open();
            using var picture = Sql(db, null, "SELECT coalesce(sum(length(png)),0) FROM bookmark_images");
            images = (long)picture.ExecuteScalar()!;
            using var cmd = Sql(db, null, "SELECT id,path,bytes,original_path IS NOT NULL,id IN (SELECT media_id FROM external_media) FROM media WHERE missing=0");
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                long bytes = rows.GetInt64(2);
                if (rows.GetBoolean(4)) references += bytes;
                else if (rows.GetBoolean(3)) trash += bytes;
                else if (Path.GetExtension(rows.GetString(1)).ToLowerInvariant() is ".mp4" or ".wmv") video += bytes;
                else audio += bytes;
            }
        }
        foreach (string directory in new[] { Path.Combine(Root, "Models"), Path.Combine(AppContext.BaseDirectory, "Models") }.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Directory.Exists(directory)) models += new DirectoryInfo(directory).EnumerateFiles().Sum(f => f.Length);
        return new(audio, video, images, models, trash, references, PrivateFiles().Sum(file => file.Length));
    }

    internal RetentionCandidate[] PreviewRetention(int days, DateTimeOffset now)
    {
        if (days <= 0) return [];
        var cutoff = now.AddDays(-days);
        return Query().Where(f => f.Created < cutoff).Select(f => new RetentionCandidate(f, Skip(f))).ToArray();
    }

    private static string? Skip(RecordingFile file) => file.TextOnly ? "仅文字" : file.Protected ? "已保护" : file.Favorite ? "已收藏" : file.Pinned ? "已置顶" :
        file.Referenced ? "外部引用" : file.Missing ? "文件缺失" : !file.Managed ? "非应用录制" :
        file.Status != "已保存" ? "录制异常" : NetworkPolicy.IsNetworkPath(file.Path) ? "网络文件" : null;

    internal void RetainRecycle(RecordingFile file, int days, DateTimeOffset now)
    {
        lock (Gate)
        {
            using var db = Open();
            using var row = Sql(db, null, """
                SELECT 1 FROM media m JOIN recordings r ON r.id=m.recording_id
                JOIN managed_media u ON m.id=u.media_id LEFT JOIN recording_labels l ON l.recording_id=r.id
                WHERE m.id=@p0 AND r.id=@p1 AND m.missing=0 AND m.original_path IS NULL AND m.status='已保存'
                AND NOT EXISTS (SELECT 1 FROM protected_calls WHERE id=r.id)
                AND NOT EXISTS (SELECT 1 FROM external_media WHERE media_id=m.id)
                AND coalesce(l.favorite,0)=0 AND coalesce(l.pinned,0)=0 AND r.created=@p2
                """, file.MediaId.ToString("N"), file.RecordingId.ToString("N"), file.Created.ToString("O"));
            if (days <= 0 || file.Created >= now.AddDays(-days) || Skip(file) != null || row.ExecuteScalar() == null)
                throw new IOException("录制已被保护或不在清理范围内。");
            Recycle(file);
        }
    }
}
