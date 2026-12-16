using CallJot.Plugins;
using Microsoft.Data.Sqlite;

namespace CallJot.Storage;

internal sealed record LibraryHit(Guid MediaId, string Field, string Snippet, long? StartMs, Guid? VersionId);

internal sealed partial class LibraryDatabase
{
    // Writers only enqueue IDs. The first search also covers libraries created before the index existed.
    private const string SearchChanges = """
        CREATE TABLE IF NOT EXISTS search_pending(media_id TEXT PRIMARY KEY) WITHOUT ROWID;
        CREATE TRIGGER IF NOT EXISTS search_added AFTER INSERT ON media BEGIN
            INSERT OR IGNORE INTO search_pending SELECT id FROM media WHERE recording_id=NEW.recording_id;
        END;
        CREATE TRIGGER IF NOT EXISTS search_removed AFTER DELETE ON media BEGIN
            INSERT OR IGNORE INTO search_pending SELECT id FROM media WHERE recording_id=OLD.recording_id;
        END;
        CREATE TRIGGER IF NOT EXISTS search_path AFTER UPDATE OF path,original_path ON media BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(NEW.id);
        END;
        CREATE TRIGGER IF NOT EXISTS search_call AFTER UPDATE OF contact,transcript,summary ON recordings BEGIN
            INSERT OR IGNORE INTO search_pending SELECT id FROM media WHERE recording_id=NEW.id;
        END;
        CREATE TRIGGER IF NOT EXISTS search_version AFTER INSERT ON transcript_versions BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(NEW.media_id);
        END;
        CREATE TRIGGER IF NOT EXISTS search_summary AFTER UPDATE ON transcript_versions BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(NEW.media_id);
        END;
        CREATE TRIGGER IF NOT EXISTS search_version_removed AFTER DELETE ON transcript_versions BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(OLD.media_id);
        END;
        CREATE TRIGGER IF NOT EXISTS search_mark AFTER INSERT ON bookmarks BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(NEW.media_id);
        END;
        CREATE TRIGGER IF NOT EXISTS search_note AFTER UPDATE ON bookmarks BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(NEW.media_id);
        END;
        CREATE TRIGGER IF NOT EXISTS search_unmark AFTER DELETE ON bookmarks BEGIN
            INSERT OR IGNORE INTO search_pending VALUES(OLD.media_id);
        END;
        """;

    private const string CreateSearch = """
        DROP TABLE IF EXISTS search_entries;
        DROP TABLE IF EXISTS library_fts;
        CREATE TABLE search_entries(
            id INTEGER PRIMARY KEY, media_id TEXT NOT NULL REFERENCES media(id) ON DELETE CASCADE,
            field TEXT NOT NULL, body TEXT NOT NULL, start_ms INTEGER, version_id TEXT);
        CREATE INDEX search_owner ON search_entries(media_id);
        CREATE VIRTUAL TABLE library_fts USING fts5(body, content='search_entries', content_rowid='id', tokenize='trigram');
        CREATE TRIGGER search_insert AFTER INSERT ON search_entries BEGIN
            INSERT INTO library_fts(rowid,body) VALUES(NEW.id,NEW.body);
        END;
        CREATE TRIGGER search_delete AFTER DELETE ON search_entries BEGIN
            INSERT INTO library_fts(library_fts,rowid,body) VALUES('delete',OLD.id,OLD.body);
        END;
        INSERT OR IGNORE INTO search_pending SELECT id FROM media;
        """;

    // A call-wide legacy transcript has no media identity. Only the sole take can safely inherit it.
    private static readonly string IndexPending = $"""
        DELETE FROM search_entries WHERE media_id IN search_pending;
        WITH live AS MATERIALIZED (
            SELECT m.id, m.recording_id, m.path,
                   (SELECT max(seq) FROM transcript_versions WHERE media_id=m.id) AS latest,
                   NOT EXISTS(SELECT 1 FROM media s WHERE s.recording_id=m.recording_id AND s.id<>m.id) AS sole
            FROM search_pending p CROSS JOIN media m ON m.id=p.media_id WHERE m.original_path IS NULL OR m.id IN (SELECT media_id FROM retained_text)
        )
        INSERT INTO search_entries(media_id,field,body,start_ms,version_id)
        SELECT l.id,'文件名',leaf_name(l.path),NULL,NULL FROM live l
        UNION ALL SELECT l.id,'标题',a.title,NULL,NULL FROM live l JOIN recording_labels a ON a.recording_id=l.recording_id WHERE a.title<>''
        UNION ALL SELECT l.id,'标签',a.tags,NULL,NULL FROM live l JOIN recording_labels a ON a.recording_id=l.recording_id WHERE a.tags<>''
        UNION ALL SELECT l.id,'联系人',r.contact,NULL,NULL FROM live l JOIN recordings r ON r.id=l.recording_id
            WHERE r.contact<>''
        UNION ALL SELECT l.id,'转写',r.transcript,NULL,NULL FROM live l JOIN recordings r ON r.id=l.recording_id
            WHERE l.sole AND l.latest IS NULL AND r.transcript<>''
        UNION ALL SELECT l.id,'摘要',r.summary,NULL,NULL FROM live l JOIN recordings r ON r.id=l.recording_id
            WHERE l.sole AND l.latest IS NULL AND r.summary<>''
        UNION ALL SELECT l.id,'转写',v.text,NULL,v.id FROM live l JOIN transcript_versions v ON v.seq=l.latest
            WHERE v.text<>''
        UNION ALL SELECT l.id,'摘要',v.summary,NULL,v.id FROM live l JOIN transcript_versions v ON v.seq=l.latest
            WHERE v.summary<>''
        UNION ALL SELECT l.id,'转写',line.value->>'Text',
                CASE WHEN line.value->>'Precision'<>{(int)TimingPrecision.Unknown} THEN line.value->>'StartMs' END,v.id
            FROM live l JOIN transcript_versions v ON v.seq=l.latest, json_each(CAST(v.lines AS TEXT)) line
            WHERE line.value->>'Text'<>''
        UNION ALL SELECT l.id,'批注',line.value->>'Annotation',line.value->>'StartMs',v.id
            FROM live l JOIN transcript_versions v ON v.seq=l.latest, json_each(CAST(v.lines AS TEXT)) line
            WHERE line.value->>'Annotation'<>''
        UNION ALL SELECT l.id,'书签',printf('书签 %02d:%02d:%02d.%03d',b.ticks/{TimeSpan.TicksPerHour},
                b.ticks/{TimeSpan.TicksPerMinute}%60,b.ticks/{TimeSpan.TicksPerSecond}%60,
                b.ticks/{TimeSpan.TicksPerMillisecond}%1000),b.ticks/{TimeSpan.TicksPerMillisecond},NULL
            FROM live l JOIN bookmarks b ON b.media_id=l.id
        UNION ALL SELECT l.id,'截图',o.body,o.ticks/{TimeSpan.TicksPerMillisecond},NULL
            FROM live l JOIN bookmark_ocr o ON o.media_id=l.id
        UNION ALL SELECT l.id,'备注',b.note,b.ticks/{TimeSpan.TicksPerMillisecond},NULL
            FROM live l JOIN bookmarks b ON b.media_id=l.id
            WHERE b.note<>'';
        DELETE FROM search_pending;
        """;

    internal void RebuildSearch() => RunSearch(null, default);

    internal LibraryHit[] Search(string query, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        query = query.Trim();
        return query.Length == 0 || query.Contains('\0') ? [] : RunSearch(query, token);
    }

    private LibraryHit[] RunSearch(string? query, CancellationToken token)
    {
        SqliteConnection connection;
        lock (Gate) connection = Open();
        using var db = connection;
        using var registration = token.Register(static handle => SQLitePCL.raw.sqlite3_interrupt((SQLitePCL.sqlite3)handle!), db.Handle);
        try
        {
            token.ThrowIfCancellationRequested();
            // Keep the pending check and result set in the same snapshot, even if a file is recycled concurrently.
            if (query != null)
            {
                using var read = db.BeginTransaction(deferred: true);
                using var ready = Sql(db, read, """
                    SELECT 1 FROM sqlite_schema WHERE name='library_fts' AND NOT EXISTS(SELECT 1 FROM search_pending)
                    """);
                if (ready.ExecuteScalar() != null) return ReadHits(db, read, query, token);
            }
            using var tx = db.BeginTransaction();
            token.ThrowIfCancellationRequested();
            using var exists = Sql(db, tx, "SELECT 1 FROM sqlite_schema WHERE name='library_fts'");
            if (query == null || exists.ExecuteScalar() == null) Execute(db, tx, CreateSearch);
            db.CreateFunction("leaf_name", (string path) => Path.GetFileName(path), isDeterministic: true);
            Execute(db, tx, IndexPending);
            token.ThrowIfCancellationRequested();
            LibraryHit[] hits = query == null ? [] : ReadHits(db, tx, query, token);
            tx.Commit();
            return hits;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("检索已取消。", ex, token);
        }
    }

    private static LibraryHit[] ReadHits(SqliteConnection db, SqliteTransaction tx, string query, CancellationToken token)
    {
        // Trigrams count Unicode scalars, not UTF-16 code units. Scan only current, searchable entries for shorter terms.
        const string select = "SELECT e.media_id,e.field,e.start_ms,e.version_id,e.body FROM search_entries e ";
        var runes = query.EnumerateRunes();
        bool indexed = runes.MoveNext() && runes.MoveNext() && runes.MoveNext();
        using var cmd = indexed
            ? Sql(db, tx, select + "JOIN library_fts ON library_fts.rowid=e.id WHERE library_fts MATCH @p0",
                "\"" + query.Replace("\"", "\"\"") + "\"")
            : Sql(db, tx, select + "WHERE e.body LIKE @p0 ESCAPE '\\'",
                "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        using var reader = cmd.ExecuteReader();
        var hits = new Dictionary<Guid, LibraryHit>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var mediaId = Guid.Parse(reader.GetString(0));
            var field = reader.GetString(1);
            long? start = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            if (hits.TryGetValue(mediaId, out var best) &&
                Priority(best.Field, best.StartMs).CompareTo(Priority(field, start)) <= 0) continue;
            var body = reader.GetString(4);
            int index = body.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            hits[mediaId] = new(mediaId, field, Snippet(body, index, query.Length), start,
                reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)));
        }
        return hits.Values.ToArray();

        static (int Rank, long Time) Priority(string field, long? start) =>
            (start == null ? 2 : field == "转写" ? 0 : 1, start ?? 0);
    }

    private static string Snippet(string body, int index, int matchLength)
    {
        const int length = 94;
        if (body.Length <= length) return body;
        int context = Math.Clamp((length - matchLength) / 2, 0, 20);
        int first = Math.Clamp(index - context, 0, body.Length - length);
        int end = Math.Min(first + length, body.Length);
        if (first > 0 && char.IsLowSurrogate(body[first])) first++;
        if (end < body.Length && char.IsLowSurrogate(body[end])) end--;
        return string.Concat(first > 0 ? "…" : "", body.AsSpan(first, end - first), end < body.Length ? "…" : "");
    }
}
