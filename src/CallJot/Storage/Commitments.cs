using CallJot.Plugins;
using System.Text.RegularExpressions;

namespace CallJot.Storage;

internal sealed record Commitment(Guid MediaId, Guid VersionId, Guid LineId, string Quote, long? Milliseconds,
    string Title, string Owner, string Due, bool Done = false, bool Saved = false, string? ReviewedNumbers = null)
{
    public override string ToString() => $"{(Saved ? Done ? "已完成" : "待办" : "候选")} · {(Owner.Length == 0 ? "待确认" : Owner)} · {Title} {Due}";
    internal static Commitment From(TranscriptVersion version, TranscriptLine line, DateTimeOffset created)
    {
        bool firstPerson = Regex.IsMatch(line.Text, "我(会|来|负责|明天|今天|后天|保证|下周|本周|下星期|这周)", RegexOptions.NonBacktracking);
        string owner = firstPerson ? line.Speaker(null) : "";
        return new(version.MediaId, version.Id, line.Id, line.Text, line.Precision == TimingPrecision.Unknown ? null : line.StartMs,
            line.Text, owner, CommitmentFacts.Deadline(line.Text, created));
    }
    internal string Numbers => ReviewedNumbers ?? CommitmentFacts.Numbers(Quote);

    internal static IEnumerable<Commitment> Suggest(TranscriptVersion version, DateTimeOffset created) => version.Lines
        .Where(line => Regex.IsMatch(line.Text, "我会|我来|我负责|我保证|请|记得|需要|务必|待办|之前|截止|答应|必须|最迟|我(?:今|明|后)天|我(?:下下?|本|这)(?:周|星期)", RegexOptions.NonBacktracking))
        .Select(line => From(version, line, created));
}

internal sealed partial class LibraryDatabase
{
    internal void ConfirmTask(Commitment task)
    {
        if (string.IsNullOrWhiteSpace(task.Title) || task.Title.Length > 2000 || task.Owner.Length > 80 || task.Due.Length > 80 || task.ReviewedNumbers?.Length > 2000)
            throw new ArgumentException("请检查任务标题、负责人、期限和核对数字。");
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var version = ReadVersions(db, task.MediaId, tx).FirstOrDefault(v => v.Id == task.VersionId);
            var line = version?.Lines.SingleOrDefault(l => l.Id == task.LineId);
            if (line == null || task.Quote != line.Text || (line.Precision == TimingPrecision.Unknown ? (long?)null : line.StartMs) != task.Milliseconds)
                throw new InvalidDataException("引用不属于所选录制或版本。");
            Execute(db, tx, """
                INSERT INTO commitments(version_id,line_id,title,owner,due,done) VALUES(@p0,@p1,@p2,@p3,@p4,@p5)
                ON CONFLICT(version_id,line_id) DO UPDATE SET title=excluded.title,owner=excluded.owner,due=excluded.due,done=excluded.done
                """, task.VersionId.ToString("N"), task.LineId.ToString("N"), task.Title.Trim(), task.Owner.Trim(), task.Due.Trim(), task.Done);
            if (task.ReviewedNumbers != null)
                Execute(db, tx, "INSERT OR REPLACE INTO commitment_numbers VALUES(@p0,@p1,@p2)",
                    task.VersionId.ToString("N"), task.LineId.ToString("N"), task.ReviewedNumbers.Trim());
            tx.Commit();
        }
    }

    internal Commitment[] Tasks(Guid? mediaId = null, Guid? contactId = null)
    {
        lock (Gate)
        {
            using var db = Open();
            return ReadTasks(db, mediaId, contactId);
        }
    }

    private static Commitment[] ReadTasks(Microsoft.Data.Sqlite.SqliteConnection db, Guid? mediaId, Guid? contactId)
    {
            using var cmd = Sql(db, null, """
                SELECT m.id,v.id,t.line_id,line.value->>'Text',CASE WHEN line.value->>'Precision'<>2 THEN line.value->>'StartMs' END,
                       t.title,t.owner,t.due,t.done,n.body FROM commitments t JOIN transcript_versions v ON t.version_id=v.id
                LEFT JOIN commitment_numbers n ON n.version_id=t.version_id AND n.line_id=t.line_id
                JOIN media m ON m.id=v.media_id LEFT JOIN contact_links c ON c.recording_id=m.recording_id,
                json_each(CAST(v.lines AS TEXT)) line
                WHERE (@p0 IS NULL OR m.id=@p0) AND (@p1 IS NULL OR c.profile=@p1)
                  AND (m.original_path IS NULL OR m.id IN (SELECT media_id FROM retained_text))
                  AND (@p1 IS NULL OR (m.original_path IS NULL
                      AND NOT EXISTS(SELECT 1 FROM protected_calls WHERE id=m.recording_id)
                      AND NOT EXISTS(SELECT 1 FROM review_cards WHERE recording_id=m.recording_id AND hidden=1)))
                  AND replace(line.value->>'Id','-','')=t.line_id ORDER BY t.done, v.seq DESC
                """, mediaId?.ToString("N"), contactId?.ToString("N"));
            using var rows = cmd.ExecuteReader();
            var output = new List<Commitment>();
            while (rows.Read()) output.Add(new(Guid.Parse(rows.GetString(0)), Guid.Parse(rows.GetString(1)), Guid.Parse(rows.GetString(2)),
                rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.GetString(5), rows.GetString(6), rows.GetString(7), rows.GetBoolean(8), true,
                rows.IsDBNull(9) ? null : rows.GetString(9)));
            return output.ToArray();
    }
}
