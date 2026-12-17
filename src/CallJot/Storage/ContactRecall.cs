using CallJot.Settings;
using System.Globalization;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    internal string[] Recall(ContactProfile profile, bool english)
    {
        if (!profile.Enabled || !profile.AllowRecall || string.IsNullOrWhiteSpace(profile.Account)) return [];
        return ReadTranscript(db =>
        {
            // Only confirmed tasks from this exact profile. Never fetch the transcripts, cards or related accounts.
            using var cmd = Sql(db, null, """
                WITH eligible AS (
                    SELECT r.id,r.created,t.title,t.due,t.done,p.topic,v.seq,t.line_id
                    FROM contact_links c JOIN recordings r ON r.id=c.recording_id
                    JOIN transcript_versions v ON v.recording_id=r.id JOIN commitments t ON t.version_id=v.id
                    JOIN media m ON m.id=v.media_id
                    LEFT JOIN tracked_promises p ON p.version_id=t.version_id AND p.line_id=t.line_id
                    WHERE c.profile=@p0 AND r.source=@p1 AND m.original_path IS NULL
                    AND NOT EXISTS(SELECT 1 FROM protected_calls WHERE id=r.id)
                    AND NOT EXISTS(SELECT 1 FROM review_cards WHERE recording_id=r.id AND hidden=1)
                ), ranked AS (
                    SELECT *,row_number() OVER (PARTITION BY id ORDER BY seq DESC,line_id) AS slot FROM eligible WHERE done=0
                )
                SELECT a.created,a.title,a.due,EXISTS(
                    SELECT 1 FROM eligible b WHERE b.id<>a.id AND b.topic=a.topic AND (b.done<>a.done OR b.due<>a.due)
                ) FROM ranked a ORDER BY a.slot,julianday(a.created) DESC,a.seq DESC LIMIT 2
                """, profile.Id.ToString("N"), profile.Source);
            using var reader = cmd.ExecuteReader();
            var items = new List<string>(2);
            while (reader.Read())
            {
                var date = DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture).ToLocalTime();
                string due = reader.GetString(2);
                string status = reader.GetBoolean(3) ? (english ? " · Check changes" : " · 变更待核对") : "";
                items.Add($"{date:MM-dd}{status} · {reader.GetString(1)}" + (due.Length == 0 ? "" : $" · {due}"));
            }
            return items.ToArray();
        });
    }
}
