using System.Globalization;
using CallJot.Playback;
using CallJot.Settings;
using Microsoft.Data.Sqlite;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase(string dataDirectory)
{
    internal string Root { get; } = Path.GetFullPath(dataDirectory);
    internal object Gate { get; } = new();
    internal string MigrationReport { get; private set; } = "尚未扫描";
    private bool legacyChecked;
    private string legacyReport = "";
    private bool initialized;
    private readonly HashSet<string> writing = new(StringComparer.OrdinalIgnoreCase);
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS recordings(
            id TEXT PRIMARY KEY, contact TEXT, source TEXT NOT NULL, split INTEGER,
            created TEXT NOT NULL, transcript TEXT, summary TEXT);
        CREATE TABLE IF NOT EXISTS media(
            id TEXT PRIMARY KEY, recording_id TEXT NOT NULL REFERENCES recordings(id),
            path TEXT NOT NULL COLLATE NOCASE, original_path TEXT,
            bytes INTEGER NOT NULL, modified_ticks INTEGER NOT NULL, duration_ticks INTEGER,
            status TEXT NOT NULL, resume_ticks INTEGER NOT NULL DEFAULT 0, missing INTEGER NOT NULL DEFAULT 0);
        CREATE UNIQUE INDEX IF NOT EXISTS media_present ON media(path) WHERE missing=0;
        CREATE INDEX IF NOT EXISTS media_recording ON media(recording_id);
        CREATE TABLE IF NOT EXISTS bookmarks(
            media_id TEXT NOT NULL REFERENCES media(id) ON DELETE CASCADE, ticks INTEGER NOT NULL, note TEXT,
            PRIMARY KEY(media_id,ticks));
        CREATE TABLE IF NOT EXISTS retained_text(media_id TEXT PRIMARY KEY REFERENCES media(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS managed_media(media_id TEXT PRIMARY KEY REFERENCES media(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS protected_calls(id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS external_media(media_id TEXT PRIMARY KEY REFERENCES media(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS media_hash(media_id TEXT PRIMARY KEY REFERENCES media(id) ON DELETE CASCADE,
            bytes INTEGER NOT NULL, modified INTEGER NOT NULL, digest TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS recording_labels(
            recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE, title TEXT, tags TEXT NOT NULL,
            favorite INTEGER NOT NULL, pinned INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS recording_colors(
            recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE, color INTEGER NOT NULL CHECK(color BETWEEN 1 AND 6));
        CREATE TABLE IF NOT EXISTS contact_links(
            recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE, profile TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS bookmark_images(
            media_id TEXT NOT NULL REFERENCES media(id) ON DELETE CASCADE, ticks INTEGER NOT NULL,
            png BLOB NOT NULL, hidden INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(media_id,ticks));
        CREATE TABLE IF NOT EXISTS segments(
            media_id TEXT NOT NULL REFERENCES media(id) ON DELETE CASCADE, ordinal INTEGER NOT NULL,
            start_ms INTEGER NOT NULL, end_ms INTEGER, PRIMARY KEY(media_id,ordinal));
        CREATE TABLE IF NOT EXISTS legacy_imports(history_name TEXT PRIMARY KEY, outcome TEXT NOT NULL);
        """ + TranscriptSchema + SearchChanges + ReviewSchema + ReportSchema + OcrSchema + """
        CREATE TABLE IF NOT EXISTS queue_order(ordinal INTEGER PRIMARY KEY, job_id TEXT UNIQUE NOT NULL REFERENCES transcript_jobs(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS review_vectors(
            version_id TEXT NOT NULL REFERENCES transcript_versions(id) ON DELETE CASCADE,
            line_id TEXT NOT NULL,
            model TEXT NOT NULL,
            text_hash TEXT NOT NULL,
            vector BLOB NOT NULL,
            PRIMARY KEY(version_id, line_id, model));
        PRAGMA user_version=4;
        """;

    internal SqliteConnection Open()
    {
        Directory.CreateDirectory(Root);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Root, "library.db"), ForeignKeys = true, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            db.Open();
            if (!initialized)
            {
                using var transaction = db.BeginTransaction();
                using var version = Sql(db, transaction, "PRAGMA user_version");
                long previous = (long)version.ExecuteScalar()!;
                if (previous > 4) throw new InvalidDataException("资料库版本较新，请升级声笺。");
                Execute(db, transaction, Schema);
                FinishSavedJobs(db, transaction);
                if (previous < 3)
                {
                    using var note = Sql(db, transaction, "SELECT 1 FROM pragma_table_info('bookmarks') WHERE name='note'");
                    if (note.ExecuteScalar() == null) Execute(db, transaction, "ALTER TABLE bookmarks ADD COLUMN note TEXT");
                }
                transaction.Commit();
                initialized = true;
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static SqliteCommand Sql(SqliteConnection db, SqliteTransaction? tx, string text, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = text;
        for (int i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("@p" + i, values[i] ?? DBNull.Value);
        return cmd;
    }

    private static int Execute(SqliteConnection db, SqliteTransaction? tx, string text, params object?[] values)
    {
        using var command = Sql(db, tx, text, values);
        return command.ExecuteNonQuery();
    }

    internal void Import(RecordingFile file) => ImportMany(new[] { file });

    internal void ImportMany(ICollection<RecordingFile> files) => ImportMany(files, []);

    private void ImportMany(ICollection<RecordingFile> files, IReadOnlyList<Plugins.TranscriptVersion> versions,
        Dictionary<Guid, Dictionary<long, string>>? notes = null)
    {
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            foreach (var file in files) Insert(db, tx, file, notes?.GetValueOrDefault(file.MediaId));
            foreach (var version in versions) InsertVersion(db, tx, version);
            tx.Commit();
        }
    }

    private static void Insert(SqliteConnection db, SqliteTransaction tx, RecordingFile file, Dictionary<long, string>? notes = null)
    {
        string recording = file.RecordingId.ToString("N"), media = file.MediaId.ToString("N");
        Execute(db, tx, """
            INSERT INTO recordings(id,contact,source,split,created,transcript,summary) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)
            ON CONFLICT(id) DO NOTHING
            """, recording, file.Contact, file.Source, file.SplitChannels, file.Created.ToString("O"), file.Text, file.Summary);
        Execute(db, tx, """
            INSERT INTO media(id,recording_id,path,original_path,bytes,modified_ticks,duration_ticks,status,resume_ticks,missing)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9)
            """, media, recording, Path.GetFullPath(file.Path), file.OriginalPath, file.Bytes, file.ModifiedTicks,
            file.Length?.Ticks, file.Status, file.Resume.Ticks, file.Missing);
        if (file.Referenced) Execute(db, tx, "INSERT INTO external_media VALUES(@p0)", media);
        if (file.TextOnly) Execute(db, tx, "INSERT INTO retained_text VALUES(@p0)", media);
        if (file.Title != null || file.Tags.Length != 0 || file.Favorite || file.Pinned)
            Execute(db, tx, "INSERT OR IGNORE INTO recording_labels VALUES(@p0,@p1,@p2,@p3,@p4)", recording,
                file.Title, file.Tags, file.Favorite, file.Pinned);
        if (file.LabelColor != 0)
            Execute(db, tx, "INSERT OR IGNORE INTO recording_colors VALUES(@p0,@p1)", recording, file.LabelColor);
        Execute(db, tx, "INSERT INTO segments VALUES(@p0,0,0,@p1)", media, file.Length?.Ticks / TimeSpan.TicksPerMillisecond);
        foreach (var bookmark in file.Bookmarks)
            Execute(db, tx, "INSERT INTO bookmarks(media_id,ticks,note) VALUES(@p0,@p1,@p2)",
                media, bookmark.Ticks, notes?.GetValueOrDefault(bookmark.Ticks));
    }

    internal RecordingFile[] Query(bool trash = false)
    {
        lock (Gate)
        {
            using var db = Open();
            return Rows(db, null, trash);
        }
    }

    private RecordingFile[] Rows(SqliteConnection db, SqliteTransaction? tx, bool trash, string? recording = null)
    {
        using var command = Sql(db, tx, """
            SELECT m.id,r.id,m.path,m.duration_ticks,m.bytes,m.status,m.original_path,m.missing,m.modified_ticks,
                   r.contact,r.source,r.split,r.created,r.transcript,r.summary,m.resume_ticks,
                   (SELECT group_concat(ticks) FROM bookmarks WHERE media_id=m.id ORDER BY ticks),
                   (SELECT profile FROM contact_links WHERE recording_id=r.id), labels.title, labels.tags, labels.favorite, labels.pinned,
                   EXISTS(SELECT 1 FROM external_media WHERE media_id=m.id),
                   EXISTS(SELECT 1 FROM protected_calls WHERE id=r.id), EXISTS(SELECT 1 FROM managed_media WHERE media_id=m.id),
                   EXISTS(SELECT 1 FROM retained_text WHERE media_id=m.id),
                   coalesce((SELECT color FROM recording_colors WHERE recording_id=r.id),0)
            FROM media m JOIN recordings r ON r.id=m.recording_id LEFT JOIN recording_labels labels ON labels.recording_id=r.id
            WHERE ((m.original_path IS NOT NULL)=@p0 OR (@p0=0 AND m.id IN (SELECT media_id FROM retained_text)))
                AND (@p1 IS NULL OR m.recording_id=@p1)
            ORDER BY m.modified_ticks DESC, m.path
            """, trash, recording);
        using var reader = command.ExecuteReader();
        var rows = new List<RecordingFile>();
        string? Optional(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        while (reader.Read())
        {
            bool missing = reader.GetBoolean(7);
            rows.Add(new(reader.GetString(2), reader.IsDBNull(3) ? null : TimeSpan.FromTicks(reader.GetInt64(3)),
                reader.GetInt64(4), reader.GetBoolean(25) && !trash ? "仅文字" : missing ? "文件缺失" : reader.GetString(5))
            {
                Database = this, StoredStatus = reader.GetString(5), MediaId = Guid.Parse(reader.GetString(0)), RecordingId = Guid.Parse(reader.GetString(1)),
                OriginalPath = Optional(6), Missing = missing, ModifiedTicks = reader.GetInt64(8),
                Contact = Optional(9), Source = reader.GetString(10), SplitChannels = reader.IsDBNull(11) ? null : reader.GetBoolean(11),
                ContactProfileId = Optional(17) is string profile ? Guid.Parse(profile) : null,
                Title = Optional(18), Tags = Optional(19) ?? "", Favorite = !reader.IsDBNull(20) && reader.GetBoolean(20),
                Pinned = !reader.IsDBNull(21) && reader.GetBoolean(21),
                Referenced = reader.GetBoolean(22), Protected = reader.GetBoolean(23), Managed = reader.GetBoolean(24),
                TextOnly = reader.GetBoolean(25), LabelColor = reader.GetInt32(26),
                Created = DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture), Text = Optional(13), Summary = Optional(14),
                Resume = TimeSpan.FromTicks(reader.GetInt64(15)),
                Bookmarks = Optional(16)?.Split(',').Select(s => TimeSpan.FromTicks(long.Parse(s, CultureInfo.InvariantCulture))).Order().ToArray() ?? []
            });
        }
        return rows.ToArray();
    }

    internal void BeginCapture(string path) { lock (Gate) writing.Add(path); }

    internal void EndCapture(string path, Guid recordingId, string? contact, bool split, DateTimeOffset created,
        IReadOnlyList<TimeSpan>? marks, IReadOnlyList<TimeSpan>? durations = null, string source = "微信",
        IReadOnlyDictionary<TimeSpan, string>? notes = null, IReadOnlyDictionary<TimeSpan, byte[]>? pictures = null, Guid? profile = null)
    {
        lock (Gate)
        {
            writing.Remove(path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return;
            var file = RecordingStore.Read(info);
            var history = PlaybackHistory.Empty(file.Length ?? TimeSpan.Zero);
            Dictionary<long, string>? normalized = null;
            Dictionary<long, byte[]>? frames = null;
            if (marks != null && file.Length is { } length)
                foreach (var mark in marks)
                {
                    var position = mark < length ? mark : length - TimeSpan.FromTicks(1);
                    if (!history.Add(position)) continue;
                    if (notes?.TryGetValue(mark, out var text) == true) (normalized ??= [])[position.Ticks] = text;
                    if (pictures?.TryGetValue(mark, out var image) == true) (frames ??= [])[position.Ticks] = image;
                }
            using var db = Open();
            using var tx = db.BeginTransaction();
            Execute(db, tx, "UPDATE media SET missing=1 WHERE path=@p0 AND missing=0", path);
            Insert(db, tx, file with { RecordingId = recordingId, Source = source, Contact = contact,
                SplitChannels = split, Created = created, Bookmarks = history.Bookmarks.ToArray() }, normalized);
            Execute(db, tx, "INSERT INTO managed_media VALUES(@p0)", file.MediaId.ToString("N"));
            if (profile.HasValue) Execute(db, tx, "INSERT OR REPLACE INTO contact_links VALUES(@p0,@p1)", recordingId.ToString("N"), profile.Value.ToString("N"));
            if (frames != null)
                foreach (var (ticks, png) in frames)
                    Execute(db, tx, "INSERT INTO bookmark_images(media_id,ticks,png) VALUES(@p0,@p1,@p2)", file.MediaId.ToString("N"), ticks, png);
            if (durations is { Count: > 1 })
            {
                string id = file.MediaId.ToString("N");
                Execute(db, tx, "DELETE FROM segments WHERE media_id=@p0", id);
                long ticks = 0;
                for (int i = 0; i < durations.Count; i++)
                {
                    long start = ticks;
                    ticks += durations[i].Ticks;
                    Execute(db, tx, "INSERT INTO segments VALUES(@p0,@p1,@p2,@p3)", id, i,
                        start / TimeSpan.TicksPerMillisecond, ticks / TimeSpan.TicksPerMillisecond);
                }
            }
            tx.Commit();
        }
    }

    internal void LinkContact(RecordingFile file, ContactProfile? profile)
    {
        if (profile != null && (file.Source != profile.Source || !profile.Enabled)) throw new InvalidOperationException("请选择同来源的启用联系人。");
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var id = file.RecordingId.ToString("N");
            if (profile != null)
            {
                using var existing = Sql(db, tx, "SELECT profile FROM contact_links WHERE recording_id=@p0", id);
                if (existing.ExecuteScalar() as string == profile.Id.ToString("N")) return;
            }
            Execute(db, tx, "DELETE FROM contact_links WHERE recording_id=@p0", id);
            if (profile != null && Execute(db, tx, "INSERT INTO contact_links SELECT id,@p1 FROM recordings WHERE id=@p0 AND source=@p2",
                id, profile.Id.ToString("N"), profile.Source) != 1) throw new IOException("来源或录制已变化");
            tx.Commit();
        }
    }

    internal RecordingFile[] Scan(string directory, IEnumerable<string> active)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            var skip = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
            skip.UnionWith(writing);
            string legacy = Path.Combine(Root, "Playback");
            using var db = Open();
            using var tx = db.BeginTransaction();
            var existing = Rows(db, tx, false);
            var old = existing.Where(f => !f.Missing && !f.TextOnly).ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int imported = 0;
            foreach (var info in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (!RecordingStore.Supports(info.Extension) || skip.Contains(info.FullName) || info.Length == 0) continue;
                seen.Add(info.FullName);
                if (old.TryGetValue(info.FullName, out var current))
                {
                    if (current.Bytes == info.Length && current.ModifiedTicks == info.LastWriteTimeUtc.Ticks && current.Length.HasValue) continue;
                    if (current.Bytes == info.Length && current.ModifiedTicks == info.LastWriteTimeUtc.Ticks)
                    {
                        var retry = RecordingStore.Read(info);
                        if (retry.Length.HasValue)
                        {
                            changed = true;
                            Execute(db, tx, "UPDATE media SET duration_ticks=@p1,status=@p2 WHERE id=@p0",
                                current.MediaId.ToString("N"), retry.Length.Value.Ticks, retry.Status);
                            Execute(db, tx, "UPDATE segments SET end_ms=@p1 WHERE media_id=@p0 AND ordinal=0",
                                current.MediaId.ToString("N"), retry.Length.Value.Ticks / TimeSpan.TicksPerMillisecond);
                        }
                        continue;
                    }
                    Execute(db, tx, "UPDATE media SET missing=1 WHERE id=@p0", current.MediaId.ToString("N"));
                }
                changed = true;
                if (Execute(db, tx, """
                    UPDATE media SET missing=0 WHERE id=(SELECT id FROM media WHERE missing=1 AND original_path IS NULL
                        AND path=@p0 AND bytes=@p1 AND modified_ticks=@p2 LIMIT 1)
                    """, info.FullName, info.Length, info.LastWriteTimeUtc.Ticks) != 0) continue;
                var file = RecordingStore.Read(info);
                var history = PlaybackHistory.ReadLegacy(file.Path, file.Length ?? TimeSpan.MaxValue, legacy, out var match, out bool corrupt);
                if (match != null) Execute(db, tx, "INSERT OR REPLACE INTO legacy_imports VALUES(@p0,@p1)",
                    Path.GetFileName(match), corrupt ? "损坏" : "已迁移");
                Insert(db, tx, file with { Resume = history.Resume, Bookmarks = history.Bookmarks.ToArray() });
                imported++;
            }
            foreach (var file in old.Values)
            {
                if (seen.Contains(file.Path) || skip.Contains(file.Path) || NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(file.Path) || File.Exists(file.Path)) continue;
                changed = true;
                Execute(db, tx, "UPDATE media SET missing=1 WHERE id=@p0", file.MediaId.ToString("N"));
            }
            var result = changed ? Rows(db, tx, false) : existing;
            if (skip.Count > 0 || NetworkPolicy.Offline)
                result = Array.FindAll(result, f => !skip.Contains(f.Path) && !(NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(f.Path)));
            var notes = new List<string>();
            if ((!legacyChecked || imported > 0) && Directory.Exists(legacy))
            {
                using var cmd = Sql(db, tx, "SELECT history_name,outcome FROM legacy_imports");
                using var reader = cmd.ExecuteReader();
                var mapped = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                while (reader.Read()) mapped[reader.GetString(0)] = reader.GetString(1);
                foreach (var path in Directory.EnumerateFiles(legacy, "*.json"))
                {
                    var name = Path.GetFileName(path);
                    var state = mapped.GetValueOrDefault(name, "未匹配");
                    if (state != "已迁移") notes.Add($"{name} · {state}");
                }
            }
            tx.Commit();
            if (!legacyChecked || imported > 0) legacyReport = string.Join('\n', notes);
            legacyChecked = true;
            MigrationReport = $"资料库 {result.Length} 项 · 本次导入 {imported} · 缺失 {result.Count(f => f.Missing)} · 书签 {result.Sum(f => f.Bookmarks.Length)}\n旧版媒体和播放记录保留原位，完整备份请使用“备份”。\n" + legacyReport;
            return result;
        }
    }

    internal (byte[]? Image, bool Hidden) BookmarkImage(Guid id, TimeSpan time)
    {
        lock (Gate)
        {
            using var db = Open();
            using var query = Sql(db, null, "SELECT CASE WHEN hidden=0 THEN png END,hidden FROM bookmark_images WHERE media_id=@p0 AND ticks=@p1", id.ToString("N"), time.Ticks);
            using var result = query.ExecuteReader();
            return result.Read() ? (result.IsDBNull(0) ? null : (byte[])result[0], result.GetBoolean(1)) : default;
        }
    }

    internal void HideBookmarkImage(Guid id, TimeSpan time, bool hide)
    {
        lock (Gate)
        {
            using var db = Open();
            Execute(db, null, "UPDATE bookmark_images SET hidden=@p2 WHERE media_id=@p0 AND ticks=@p1", id.ToString("N"), time.Ticks, hide);
        }
    }

    internal (TimeSpan Resume, TimeSpan[] Bookmarks) LoadHistory(Guid id)
    {
        lock (Gate)
        {
            using var db = Open();
            using var cmd = Sql(db, null, "SELECT resume_ticks FROM media WHERE id=@p0", id.ToString("N"));
            var ticks = (long?)cmd.ExecuteScalar() ?? throw new IOException("找不到对应的录制记录");
            using var marks = Sql(db, null, "SELECT ticks FROM bookmarks WHERE media_id=@p0 ORDER BY ticks", id.ToString("N"));
            using var reader = marks.ExecuteReader();
            var values = new List<TimeSpan>();
            while (reader.Read()) values.Add(TimeSpan.FromTicks(reader.GetInt64(0)));
            return (TimeSpan.FromTicks(ticks), values.ToArray());
        }
    }

    internal void SaveHistory(Guid id, TimeSpan resume, IReadOnlyList<TimeSpan> bookmarks)
    {
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            string key = id.ToString("N");
            if (Execute(db, tx, "UPDATE media SET resume_ticks=@p1 WHERE id=@p0", key, resume.Ticks) == 0)
                throw new IOException("文件记录已移除");
            // Keep unchanged rows and their notes when playback only advances the resume position.
            Execute(db, tx, """
                DELETE FROM bookmarks WHERE media_id=@p0 AND ticks NOT IN (SELECT value FROM json_each(@p1));
                INSERT OR IGNORE INTO bookmarks(media_id,ticks) SELECT @p0,value FROM json_each(@p1);
                """, key, System.Text.Json.JsonSerializer.Serialize(bookmarks.Select(t => t.Ticks)));
            tx.Commit();
        }
    }

    internal void SaveBookmarkNote(Guid mediaId, TimeSpan position, string? note)
    {
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (Execute(db, tx, "UPDATE bookmarks SET note=@p2 WHERE media_id=@p0 AND ticks=@p1",
                mediaId.ToString("N"), position.Ticks, string.IsNullOrWhiteSpace(note) ? null : note) != 1)
                throw new IOException("书签已移除，请刷新后重试。");
            tx.Commit();
        }
    }

    internal Dictionary<TimeSpan, string> BookmarkNotes(Guid mediaId)
    {
        lock (Gate)
        {
            using var db = Open();
            return ReadBookmarkNotes(db, mediaId).ToDictionary(n => TimeSpan.FromTicks(n.Ticks), n => n.Note);
        }
    }

    private static IEnumerable<(Guid MediaId, long Ticks, string Note)> ReadBookmarkNotes(SqliteConnection db, Guid? mediaId = null)
    {
        const string select = "SELECT media_id,ticks,note FROM bookmarks WHERE note IS NOT NULL";
        using var cmd = mediaId.HasValue ? Sql(db, null, select + " AND media_id=@p0", mediaId.Value.ToString("N"))
            : Sql(db, null, select);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) yield return (Guid.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetString(2));
    }

    internal void SaveText(Guid recordingId, string transcript, string? summary)
    {
        try
        {
            lock (Gate)
            {
                using var db = Open();
                using var tx = db.BeginTransaction();
                if (Execute(db, tx, "UPDATE recordings SET transcript=@p1,summary=@p2 WHERE id=@p0",
                    recordingId.ToString("N"), transcript, summary) != 1) throw new IOException("原记录已移除，请另存转写结果。");
                tx.Commit();
            }
        }
        catch (SqliteException ex) { throw new IOException("写入资料库失败，请另存转写结果。", ex); }
    }
}
