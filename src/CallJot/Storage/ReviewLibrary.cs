using CallJot.Plugins;
using CallJot.Settings;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase
{
    private const string ReviewSchema = """
        CREATE TABLE IF NOT EXISTS profile_pairs(wechat TEXT PRIMARY KEY, qq TEXT UNIQUE NOT NULL);
        CREATE TABLE IF NOT EXISTS project_calls(project TEXT NOT NULL, recording_id TEXT REFERENCES recordings(id) ON DELETE CASCADE,
            PRIMARY KEY(project,recording_id));
        CREATE TABLE IF NOT EXISTS review_cards(recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE,
            version_id TEXT REFERENCES transcript_versions(id) ON DELETE CASCADE, body TEXT, hidden INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS mind_maps(version_id TEXT PRIMARY KEY REFERENCES transcript_versions(id) ON DELETE CASCADE, nodes BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS generated_review(version_id TEXT PRIMARY KEY REFERENCES transcript_versions(id) ON DELETE CASCADE, data BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS chapter_starts(version_id TEXT NOT NULL REFERENCES transcript_versions(id) ON DELETE CASCADE,
            line_id TEXT NOT NULL, title TEXT NOT NULL, PRIMARY KEY(version_id,line_id));
        CREATE TABLE IF NOT EXISTS suggested_bookmarks(media_id TEXT NOT NULL, ticks INTEGER NOT NULL,
            PRIMARY KEY(media_id,ticks), FOREIGN KEY(media_id,ticks) REFERENCES bookmarks(media_id,ticks) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS tracked_promises(topic TEXT NOT NULL, version_id TEXT NOT NULL, line_id TEXT NOT NULL,
            PRIMARY KEY(version_id,line_id), FOREIGN KEY(version_id,line_id) REFERENCES commitments(version_id,line_id) ON DELETE CASCADE);
        """;

    internal Guid? Partner(Guid profile)
    {
        lock (Gate)
        {
            using var db = Open();
            using var sql = Sql(db, null, "SELECT CASE WHEN wechat=@p0 THEN qq ELSE wechat END FROM profile_pairs WHERE wechat=@p0 OR qq=@p0", profile.ToString("N"));
            return sql.ExecuteScalar() is string id ? Guid.Parse(id) : null;
        }
    }

    internal void Pair(ContactProfile profile, ContactProfile? partner)
    {
        if (profile.Source is not ("微信" or "QQ") || partner != null && (partner.Id == profile.Id || partner.Source == profile.Source ||
            partner.Source is not ("微信" or "QQ") || !profile.Enabled || !partner.Enabled)) throw new ArgumentException("只可关联两个不同来源的启用联系人。");
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var id = profile.Id.ToString("N");
            var linked = partner?.Id.ToString("N");
            if (linked != null)
            {
                using var prior = Sql(db, tx, "SELECT 1 FROM profile_pairs WHERE (wechat=@p0 AND qq=@p1) OR (qq=@p0 AND wechat=@p1)", id, linked);
                if (prior.ExecuteScalar() != null) return;
            }
            Execute(db, tx, "DELETE FROM profile_pairs WHERE wechat=@p0 OR qq=@p0", id);
            if (linked != null)
            {
                if (Execute(db, tx, "INSERT OR IGNORE INTO profile_pairs VALUES(@p0,@p1)", profile.Source == "微信" ? id : linked,
                    profile.Source == "QQ" ? id : linked) != 1) throw new IOException("另一联系人已有关联，请先解除原关联。");
            }
            tx.Commit();
        }
    }

    internal void SaveCard(ReviewCall call, string? text, bool hide)
    {
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (text?.Length > 8000) throw new ArgumentException("卡片过长");
            if (call.Draft is { } draft) RequireTranscriptOwner(db, tx, draft.Id, call.File.RecordingId, call.File.MediaId);
            Execute(db, tx, "INSERT OR REPLACE INTO review_cards VALUES(@p0,@p1,@p2,@p3)", call.File.RecordingId.ToString("N"),
                call.Draft?.Id.ToString("N"), string.IsNullOrWhiteSpace(text) ? null : text.Trim(), hide);
            tx.Commit();
        }
    }

    private static bool Authorized(Microsoft.Data.Sqlite.SqliteConnection db, ReviewScope scope)
    {
        if (scope.Partner == null) return true;
        if (scope.Profile == null) return false;
        using var link = Sql(db, null, "SELECT 1 FROM profile_pairs WHERE (wechat=@p0 AND qq=@p1) OR (qq=@p0 AND wechat=@p1)",
            scope.Profile.Value.ToString("N"), scope.Partner.Value.ToString("N"));
        return link.ExecuteScalar() != null;
    }

    internal ReviewCall[] Review(ReviewScope scope, bool manageHidden = false)
    {
        if (scope.Selected.Count == 0 || scope.From > scope.To) return [];
        DateTimeOffset from = CallReview.Midnight(scope.From, scope.Zone), until = CallReview.Midnight(scope.To.AddDays(1), scope.Zone);
        lock (Gate)
        {
            using var db = Open();
            if (!Authorized(db, scope)) return [];
            var files = Rows(db, null, false).Where(f => scope.Selected.Contains(f.RecordingId) && f.OriginalPath == null && !f.Protected &&
                (scope.Profile == null || f.ContactProfileId == scope.Profile || scope.Partner != null && f.ContactProfileId == scope.Partner) &&
                f.Created < until && (f.Created >= from || f.Created + (f.Length ?? TimeSpan.Zero) > from)).ToArray();
            var calls = new List<ReviewCall>();
            using var card = Sql(db, null, """
                SELECT c.version_id, c.body, c.hidden, v.media_id FROM review_cards c
                LEFT JOIN transcript_versions v ON v.id=c.version_id AND v.recording_id=c.recording_id
                WHERE c.recording_id=@p0
                """, "");
            using var latest = Sql(db, null, """
                SELECT v.media_id FROM transcript_versions v JOIN media m ON m.id=v.media_id
                WHERE v.recording_id=@p0 AND m.original_path IS NULL ORDER BY v.seq DESC LIMIT 1
                """, "");
            foreach (var group in files.GroupBy(f => f.RecordingId))
            {
                string key = group.Key.ToString("N");
                card.Parameters[0].Value = key;
                string? text = null, version = null, cardMedia = null;
                bool hidden = false;
                using (var row = card.ExecuteReader())
                    if (row.Read())
                    {
                        version = row.IsDBNull(0) ? null : row.GetString(0);
                        text = row.IsDBNull(1) ? null : row.GetString(1);
                        hidden = row.GetBoolean(2);
                        cardMedia = row.IsDBNull(3) ? null : row.GetString(3);
                    }
                if (hidden && !manageHidden) continue;
                latest.Parameters[0].Value = key;
                // A card belongs to its original draft. Questions and comparisons use the latest visible draft.
                var original = cardMedia == null ? null : group.FirstOrDefault(f => f.MediaId.ToString("N") == cardMedia);
                if (version != null && original == null) text = null;
                bool useOriginal = manageHidden && original != null && text != null;
                var media = useOriginal ? cardMedia : latest.ExecuteScalar() as string;
                var file = group.FirstOrDefault(f => f.MediaId.ToString("N") == media) ?? group.First();
                var draft = media == null ? null : ReadVersions(db, file.MediaId)
                    .FirstOrDefault(v => !useOriginal || v.Id.ToString("N") == version);
                var tasks = group.SelectMany(f => ReadTasks(db, f.MediaId, null)).ToArray();
                calls.Add(new(file, draft, tasks, text, hidden));
            }
            return calls.OrderByDescending(c => c.File.Created).ToArray();
        }
    }

    internal void TrackPromise(Commitment evidence, string topic)
    {
        string title = topic.Trim();
        if (title.Length > 120) throw new InvalidDataException("追踪主题过长。");
        lock (Gate)
        {
            using var db = Open();
            var version = evidence.VersionId.ToString("N");
            var line = evidence.LineId.ToString("N");
            if (title.Length == 0) Execute(db, null, "DELETE FROM tracked_promises WHERE version_id=@p0 AND line_id=@p1", version, line);
            else Execute(db, null, "INSERT OR REPLACE INTO tracked_promises VALUES(@p0,@p1,@p2)", title, version, line);
        }
    }

    internal string PromiseTopic(Commitment item)
    {
        lock (Gate)
        {
            using var db = Open();
            using var sql = Sql(db, null, "SELECT topic FROM tracked_promises WHERE version_id=@p0 AND line_id=@p1",
                item.VersionId.ToString("N"), item.LineId.ToString("N"));
            return sql.ExecuteScalar() as string ?? "";
        }
    }
}
