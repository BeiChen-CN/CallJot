using System.Globalization;

namespace CallJot.Storage;

internal sealed record ReviewReport(long Id, DateTimeOffset Created, string Text)
{
    public override string ToString() => Id == 0 ? "本次预览" : $"#{Id} · {Created.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

    internal static ReviewReport Generate(ReviewCall[] calls, ReviewScope scope, bool weekly, DateTimeOffset now)
    {
        var periods = CallReview.Daily(calls, scope).Select(d => weekly ? d.Date.AddDays(-(((int)d.Date.DayOfWeek + 6) % 7)) : d.Date).Distinct();
        string report = string.Join("\n\n", periods.Select(day =>
        {
            var end = weekly ? day.AddDays(6) : day;
            var period = scope with { From = day < scope.From ? scope.From : day, To = end > scope.To ? scope.To : end };
            return CallReview.Report(calls, period, now);
        }));
        return new(0, now, report);
    }
}

internal sealed partial class LibraryDatabase
{
    // A saved report is indivisible. Losing even one source revokes that whole snapshot.
    private const string ReportSchema = """
        CREATE TABLE IF NOT EXISTS review_reports(
            id INTEGER PRIMARY KEY AUTOINCREMENT, created TEXT NOT NULL, weekly INTEGER NOT NULL,
            date_from INTEGER NOT NULL, date_to INTEGER NOT NULL, zone TEXT NOT NULL, body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS report_sources(
            report INTEGER NOT NULL REFERENCES review_reports(id) ON DELETE CASCADE,
            recording TEXT NOT NULL REFERENCES recordings(id) ON DELETE CASCADE, PRIMARY KEY(recording,report));
        CREATE INDEX IF NOT EXISTS reports_by_id ON report_sources(report);
        CREATE TRIGGER IF NOT EXISTS report_protected AFTER INSERT ON protected_calls BEGIN
            DELETE FROM review_reports WHERE id IN (SELECT report FROM report_sources WHERE recording=NEW.id);
        END;
        CREATE TRIGGER IF NOT EXISTS report_hidden AFTER INSERT ON review_cards WHEN NEW.hidden=1 BEGIN
            DELETE FROM review_reports WHERE id IN (SELECT report FROM report_sources WHERE recording=NEW.recording_id);
        END;
        CREATE TRIGGER IF NOT EXISTS report_recycled AFTER UPDATE OF original_path ON media WHEN NEW.original_path IS NOT NULL BEGIN
            DELETE FROM review_reports WHERE id IN (SELECT report FROM report_sources WHERE recording=NEW.recording_id);
        END;
        CREATE TRIGGER IF NOT EXISTS report_removed BEFORE DELETE ON media BEGIN
            DELETE FROM review_reports WHERE id IN (SELECT report FROM report_sources WHERE recording=OLD.recording_id);
        END;
        CREATE TRIGGER IF NOT EXISTS report_pair_removed BEFORE DELETE ON profile_pairs BEGIN
            DELETE FROM review_reports WHERE id IN (
                SELECT s.report FROM report_sources s JOIN contact_links c ON c.recording_id=s.recording
                WHERE c.profile IN (OLD.wechat, OLD.qq) GROUP BY s.report HAVING count(DISTINCT c.profile)=2);
        END;
        CREATE TRIGGER IF NOT EXISTS report_unlinked BEFORE DELETE ON contact_links BEGIN
            DELETE FROM review_reports WHERE id IN (SELECT report FROM report_sources WHERE recording=OLD.recording_id);
        END;
        """;

    internal void SaveReport(ReviewScope scope, bool weekly, ReviewReport preview)
    {
        lock (Gate)
        {
            var calls = Review(scope);
            if (preview.Id != 0 || calls.Length == 0 || calls.Length != scope.Selected.Count ||
                ReviewReport.Generate(calls, scope, weekly, preview.Created) != preview)
                throw new InvalidDataException("报告内容或授权范围已变化，请重新预览。");
            WriteTranscript((db, tx) =>
            {
                using var cmd = Sql(db, tx, """
                    INSERT INTO review_reports(created,weekly,date_from,date_to,zone,body)
                    VALUES(@p0,@p1,@p2,@p3,@p4,@p5) RETURNING id
                    """, preview.Created.ToString("O"), weekly, scope.From.DayNumber, scope.To.DayNumber, scope.Zone.Id, preview.Text);
                var id = (long)cmd.ExecuteScalar()!;
                foreach (var recording in scope.Selected)
                    Execute(db, tx, "INSERT INTO report_sources VALUES(@p0,@p1)", id, recording.ToString("N"));
            });
        }
    }

    internal ReviewReport[] Reports(ReviewScope scope, bool weekly) => ReadTranscript(db =>
    {
        if (!Authorized(db, scope)) return [];
        using var cmd = Sql(db, null, """
            SELECT id,created,body FROM review_reports r
            WHERE weekly=@p0 AND date_from=@p1 AND date_to=@p2 AND zone=@p3
            AND (SELECT count(*) FROM report_sources WHERE report=r.id)=@p4
            AND NOT EXISTS(SELECT 1 FROM report_sources s WHERE s.report=r.id AND s.recording NOT IN (SELECT value FROM json_each(@p5)))
            AND (@p6 IS NULL OR NOT EXISTS(SELECT 1 FROM report_sources s LEFT JOIN contact_links c ON c.recording_id=s.recording
                WHERE s.report=r.id AND (c.profile IS NULL OR c.profile NOT IN (@p6,coalesce(@p7,@p6)))))
            ORDER BY id DESC
            """, weekly, scope.From.DayNumber, scope.To.DayNumber, scope.Zone.Id, scope.Selected.Count,
                System.Text.Json.JsonSerializer.Serialize(scope.Selected.Select(id => id.ToString("N"))), scope.Profile?.ToString("N"), scope.Partner?.ToString("N"));
        using var reader = cmd.ExecuteReader();
        var output = new List<ReviewReport>();
        while (reader.Read()) output.Add(new(reader.GetInt64(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture), reader.GetString(2)));
        return output.ToArray();
    });

    internal void DeleteReport(long id) => WriteTranscript((db, tx) => Execute(db, tx, "DELETE FROM review_reports WHERE id=@p0", id));
}
