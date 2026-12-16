using CallJot.Plugins;
using System.Text.RegularExpressions;
using System.Globalization;

namespace CallJot.Storage;

internal sealed record Commitment(Guid MediaId, Guid VersionId, Guid LineId, string Quote, long? Milliseconds,
    string Title, string Owner, string Due, bool Done = false, bool Saved = false)
{
    public override string ToString() => $"{(Saved ? Done ? "已完成" : "待办" : "候选")} · {(Owner.Length == 0 ? "待确认" : Owner)} · {Title} {Due}";
    internal static Commitment From(TranscriptVersion version, TranscriptLine line, DateTimeOffset created)
    {
        string owner = Regex.IsMatch(line.Text, "我(会|来|负责|明天|今天|后天|保证)", RegexOptions.NonBacktracking) ? line.Channel switch
        {
            SpeechChannel.Microphone => "我方", SpeechChannel.Remote => "对方", _ => ""
        } : "";
        var dates = Regex.Matches(line.Text, @"今天|明天|后天|\d{4}[-年/]\d{1,2}[-月/]\d{1,2}日?", RegexOptions.NonBacktracking);
        string due = "";
        if (dates.Count == 1 && Regex.IsMatch(line.Text, @"(?:我会|我来|我负责|我保证|请|截止|务必|需要|记得)[^。！？；]{0,20}(?:今天|明天|后天|\d{4}[-年/])|(?:今天|明天|后天|\d{1,2}日)(?:之前|前|截止|务必|必须|请)", RegexOptions.NonBacktracking))
        {
            string date = dates[0].Value;
            int days = date switch { "今天" => 0, "明天" => 1, "后天" => 2, _ => -1 };
            if (days >= 0) due = DateOnly.FromDateTime(created.Date).AddDays(days).ToString("yyyy-MM-dd");
            else if (DateOnly.TryParse(date.Replace('年','-').Replace('月','-').TrimEnd('日'), CultureInfo.InvariantCulture, out var parsed))
                due = parsed.ToString("yyyy-MM-dd");
        }
        return new(version.MediaId, version.Id, line.Id, line.Text, line.Precision == TimingPrecision.Unknown ? null : line.StartMs,
            line.Text, owner, due);
    }
    internal string Numbers => string.Join(" · ", Regex.Matches(Quote, @"[0-9]+(?:\.[0-9]+)?(?:万元|元|万|%|个|天|小时)?", RegexOptions.NonBacktracking)
        .Select(match => match.Value.EndsWith("万元", StringComparison.Ordinal) && decimal.TryParse(match.Value[..^2], NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var value) && value < decimal.MaxValue / 10000 ? $"{match.Value}（{value * 10000:G29} 元）" : match.Value));

    internal static IEnumerable<Commitment> Suggest(TranscriptVersion version, DateTimeOffset created) => version.Lines
        .Where(line => Regex.IsMatch(line.Text, "我会|我来|我负责|我保证|请|记得|需要|务必|待办|之前|截止|答应", RegexOptions.NonBacktracking))
        .Select(line => From(version, line, created));
}

internal sealed partial class LibraryDatabase
{
    internal void ConfirmTask(Commitment task)
    {
        if (string.IsNullOrWhiteSpace(task.Title) || task.Title.Length > 2000 || task.Owner.Length > 80 || task.Due.Length > 80)
            throw new ArgumentException("请检查任务标题、负责人和期限。");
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
                       t.title,t.owner,t.due,t.done FROM commitments t JOIN transcript_versions v ON t.version_id=v.id
                JOIN media m ON m.id=v.media_id LEFT JOIN contact_links c ON c.recording_id=m.recording_id,
                json_each(CAST(v.lines AS TEXT)) line
                WHERE (@p0 IS NULL OR m.id=@p0) AND (@p1 IS NULL OR c.profile=@p1)
                  AND (m.original_path IS NULL OR m.id IN (SELECT media_id FROM retained_text))
                  AND replace(line.value->>'Id','-','')=t.line_id ORDER BY t.done, v.seq DESC
                """, mediaId?.ToString("N"), contactId?.ToString("N"));
            using var rows = cmd.ExecuteReader();
            var output = new List<Commitment>();
            while (rows.Read()) output.Add(new(Guid.Parse(rows.GetString(0)), Guid.Parse(rows.GetString(1)), Guid.Parse(rows.GetString(2)),
                rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.GetString(5), rows.GetString(6), rows.GetString(7), rows.GetBoolean(8), true));
            return output.ToArray();
    }
}
