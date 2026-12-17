using CallJot.Plugins;
using System.Text.Json;

namespace CallJot.Storage;

internal sealed record ReviewCandidates(Guid Version, string Title, string Summary, Guid[] Tasks)
{
    internal static ReviewCandidates Create(RecordingFile file, TranscriptVersion draft)
    {
        if (file.RecordingId != draft.RecordingId || file.MediaId != draft.MediaId) throw new InvalidDataException("候选与录制来源不一致。");
        var facts = draft.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).ToArray();
        var points = facts.Where(l => l.Favorite || l.Text.Contains("决定") || l.Text.Contains("结论") || l.Text.Contains("确认"))
            .Concat(facts).DistinctBy(l => l.Id).Take(3).OrderBy(l => l.StartMs);
        string summary = string.Join("\n", points.Select(l => l.Precision == TimingPrecision.Unknown ? l.Text :
            $"[{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(l.StartMs))}] {l.Text}"));
        return new(draft.Id, RecordingLabels.Suggest(file with { Title = null }, draft).Title, summary,
            Commitment.Suggest(draft, file.Created).Select(t => t.LineId).ToArray());
    }
}

internal sealed partial class LibraryDatabase
{
    internal void ProposeReview(RecordingFile file, Guid version) => WriteTranscript((db, tx) =>
    {
        using var permitted = Sql(db, tx, """
            SELECT 1 FROM media m WHERE m.id=@p0 AND m.recording_id=@p1 AND m.original_path IS NULL
            AND NOT EXISTS(SELECT 1 FROM protected_calls WHERE id=m.recording_id)
            """, file.MediaId.ToString("N"), file.RecordingId.ToString("N"));
        if (permitted.ExecuteScalar() == null) return;
        var draft = ReadVersions(db, file.MediaId, tx).FirstOrDefault(v => v.Id == version);
        if (draft == null || draft.Lines.Length == 0) return;
        var result = ReviewCandidates.Create(file, draft);
        Execute(db, tx, "INSERT OR IGNORE INTO generated_review VALUES(@p0,@p1)", version.ToString("N"), JsonSerializer.SerializeToUtf8Bytes(result));
    });

    internal ReviewCandidates? Candidates(Guid version) => ReadTranscript(db =>
    {
        return ReadCandidates(db, null, version);
    });

    private static ReviewCandidates? ReadCandidates(Microsoft.Data.Sqlite.SqliteConnection db, Microsoft.Data.Sqlite.SqliteTransaction? tx, Guid version)
    {
        using var pending = Sql(db, tx, """
            SELECT data FROM generated_review g JOIN transcript_versions v ON v.id=g.version_id
            JOIN media m ON m.id=v.media_id WHERE v.id=@p0 AND m.original_path IS NULL
            AND NOT EXISTS(SELECT 1 FROM protected_calls WHERE id=m.recording_id)
            """, version.ToString("N"));
        return pending.ExecuteScalar() is byte[] bytes ? JsonSerializer.Deserialize<ReviewCandidates>(bytes) : null;
    }

    internal void ApplyCandidates(RecordingFile file, Guid version, string? title, string? summary, Guid[] lines) => WriteTranscript((db, tx) =>
    {
        RequireCurrent(db, tx, file);
        RequireTranscriptOwner(db, tx, version, file.RecordingId, file.MediaId);
        if (ReadCandidates(db, tx, version) is not { } candidate || candidate.Version != version || lines.Except(candidate.Tasks).Any())
            throw new InvalidDataException("候选已失效或录制已受保护，请重新核对。");
        var draft = ReadVersions(db, file.MediaId, tx).Single(v => v.Id == version);
        if (title != null)
        {
            var clean = new RecordingLabels(title, "", false, false).Normalize();
            if (clean.Title.Length == 0) throw new ArgumentException("标题不能为空");
            Execute(db, tx, """
                INSERT INTO recording_labels VALUES(@p0,@p1,'',0,0) ON CONFLICT(recording_id) DO UPDATE SET title=excluded.title
                """, file.RecordingId.ToString("N"), clean.Title);
            Execute(db, tx, "INSERT OR IGNORE INTO search_pending SELECT id FROM media WHERE recording_id=@p0", file.RecordingId.ToString("N"));
        }
        if (summary != null) AppendSummary(db, tx, new(Guid.NewGuid(), version, DateTimeOffset.UtcNow, "本机摘录", "原句提取", summary));
        foreach (var line in draft.Lines.Where(l => lines.Contains(l.Id)))
        {
            var task = Commitment.From(draft, line, file.Created);
            Execute(db, tx, "INSERT OR IGNORE INTO commitments VALUES(@p0,@p1,@p2,@p3,@p4,0)", version.ToString("N"), line.Id.ToString("N"), task.Title, task.Owner, task.Due);
        }
        Execute(db, tx, "DELETE FROM generated_review WHERE version_id=@p0", version.ToString("N"));
    });
}
