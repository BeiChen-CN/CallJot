using System.Globalization;
using System.Text.Json;
using CallJot.Plugins;
using Microsoft.Data.Sqlite;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase : ITranscriptStore
{
    private const string TranscriptSchema = """
        CREATE UNIQUE INDEX IF NOT EXISTS media_owner ON media(recording_id,id);
        CREATE TABLE IF NOT EXISTS transcript_jobs(
            id TEXT PRIMARY KEY, recording_id TEXT NOT NULL, media_id TEXT NOT NULL, created TEXT NOT NULL,
            model TEXT NOT NULL, automatic INTEGER NOT NULL, state INTEGER NOT NULL, percent INTEGER NOT NULL,
            error TEXT, fingerprint TEXT NOT NULL,
            FOREIGN KEY(recording_id,media_id) REFERENCES media(recording_id,id) ON DELETE CASCADE);
        CREATE INDEX IF NOT EXISTS jobs_owner ON transcript_jobs(recording_id,media_id);
        CREATE TABLE IF NOT EXISTS transcript_chunks(
            job_id TEXT NOT NULL REFERENCES transcript_jobs(id) ON DELETE CASCADE,
            ordinal INTEGER NOT NULL, lines BLOB NOT NULL, PRIMARY KEY(job_id,ordinal));
        CREATE TABLE IF NOT EXISTS transcript_versions(
            seq INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, recording_id TEXT NOT NULL, media_id TEXT NOT NULL,
            created TEXT NOT NULL, model TEXT NOT NULL, text TEXT NOT NULL, lines BLOB NOT NULL, summary TEXT,
            FOREIGN KEY(recording_id,media_id) REFERENCES media(recording_id,id) ON DELETE CASCADE);
        CREATE INDEX IF NOT EXISTS versions_media ON transcript_versions(media_id);
        CREATE INDEX IF NOT EXISTS versions_recording ON transcript_versions(recording_id);
        CREATE TABLE IF NOT EXISTS commitments(
            version_id TEXT NOT NULL REFERENCES transcript_versions(id) ON DELETE CASCADE, line_id TEXT NOT NULL,
            title TEXT NOT NULL, owner TEXT NOT NULL, due TEXT NOT NULL, done INTEGER NOT NULL, PRIMARY KEY(version_id,line_id));
        CREATE TABLE IF NOT EXISTS commitment_numbers(version_id TEXT NOT NULL, line_id TEXT NOT NULL, body TEXT NOT NULL,
            PRIMARY KEY(version_id,line_id), FOREIGN KEY(version_id,line_id) REFERENCES commitments(version_id,line_id) ON DELETE CASCADE);
        CREATE TRIGGER IF NOT EXISTS purge_transcript BEFORE DELETE ON media
        WHEN OLD.id=(SELECT media_id FROM transcript_versions WHERE recording_id=OLD.recording_id ORDER BY seq DESC LIMIT 1)
        BEGIN
            UPDATE recordings SET (transcript,summary)=(
                SELECT text,summary FROM transcript_versions WHERE recording_id=OLD.recording_id AND media_id<>OLD.id
                ORDER BY seq DESC LIMIT 1)
            WHERE id=OLD.recording_id AND (transcript,summary) IS (
                SELECT text,summary FROM transcript_versions WHERE recording_id=OLD.recording_id ORDER BY seq DESC LIMIT 1);
        END;
        """ + SummarySchema;

    private T ReadTranscript<T>(Func<SqliteConnection, T> read)
    {
        try
        {
            lock (Gate)
            {
                using var db = Open();
                return read(db);
            }
        }
        catch (SqliteException e) { throw new IOException("无法读取转写记录。", e); }
        catch (Exception e) when (e is JsonException or FormatException or OverflowException or InvalidCastException)
        {
            throw new InvalidDataException("转写记录已损坏。", e);
        }
    }

    public TranscriptJob[] Jobs() => ReadTranscript(db =>
    {
        using var cmd = Sql(db, null, """
            SELECT id,recording_id,media_id,created,model,automatic,state,percent,error,fingerprint
            FROM transcript_jobs ORDER BY rowid
            """);
        using var reader = cmd.ExecuteReader();
        var jobs = new List<TranscriptJob>();
        while (reader.Read())
        {
            var state = (JobState)reader.GetInt32(6);
            if (!Enum.IsDefined(state)) throw new InvalidDataException("转写任务状态无效。");
            jobs.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture), reader.GetString(4),
                reader.GetBoolean(5), state, reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetString(9)));
        }
        return jobs.ToArray();
    });

    private void WriteTranscript(Action<SqliteConnection, SqliteTransaction> write)
    {
        try
        {
            lock (Gate)
            {
                using var db = Open();
                using var tx = db.BeginTransaction();
                write(db, tx);
                tx.Commit();
            }
        }
        catch (SqliteException e) { throw new IOException("无法保存转写记录。", e); }
    }

    private static void RequireTranscriptOwner(SqliteConnection db, SqliteTransaction tx, Guid id, Guid recording, Guid media)
    {
        using var cmd = Sql(db, tx, """
            SELECT 1 FROM media WHERE recording_id=@p0 AND id=@p1
              AND NOT EXISTS(SELECT 1 FROM transcript_jobs WHERE id=@p2 AND media_id<>@p1)
              AND NOT EXISTS(SELECT 1 FROM transcript_versions WHERE id=@p2 AND media_id<>@p1)
            """, recording.ToString("N"), media.ToString("N"), id.ToString("N"));
        if (id == Guid.Empty || cmd.ExecuteScalar() == null) throw new IOException("录音已移除或转写记录与录音不匹配。");
    }

    // The job ID is the version ID. A committed draft must never become resumable again.
    private static void FinishSavedJobs(SqliteConnection db, SqliteTransaction tx, string? id = null)
    {
        string scope = id == null ? "" : " AND id=@p1";
        int changed = Execute(db, tx, """
            UPDATE transcript_jobs SET state=@p0,percent=100,error=NULL
            WHERE state<>@p0 AND EXISTS(SELECT 1 FROM transcript_versions v
                WHERE v.id=transcript_jobs.id AND v.media_id=transcript_jobs.media_id)
            """ + scope, (int)JobState.Complete, id);
        if (changed != 0)
            Execute(db, tx, "DELETE FROM transcript_chunks WHERE job_id IN (SELECT id FROM transcript_jobs WHERE state=@p0" + scope + ")",
                (int)JobState.Complete, id);
    }

    public void SaveJob(TranscriptJob job) => WriteTranscript((db, tx) =>
    {
        RequireTranscriptOwner(db, tx, job.Id, job.RecordingId, job.MediaId);
        string id = job.Id.ToString("N");
        Execute(db, tx, """
            DELETE FROM transcript_chunks WHERE job_id=(
                SELECT id FROM transcript_jobs WHERE id=@p0 AND (@p1 OR model<>@p2 OR fingerprint<>@p3))
            """, id, job.State == JobState.Complete, job.Model, job.Fingerprint);
        Execute(db, tx, """
            INSERT INTO transcript_jobs(id,recording_id,media_id,created,model,automatic,state,percent,error,fingerprint)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9)
            ON CONFLICT(id) DO UPDATE SET model=excluded.model,automatic=excluded.automatic,state=excluded.state,
                percent=excluded.percent,error=excluded.error,fingerprint=excluded.fingerprint
            WHERE transcript_jobs.state<>@p10
            """, id, job.RecordingId.ToString("N"), job.MediaId.ToString("N"), job.Created.ToString("O"), job.Model,
            job.Automatic, (int)job.State, job.Percent, job.Error, job.Fingerprint, (int)JobState.Complete);
    });

    public void SaveChunk(Guid jobId, int index, TranscriptLine[] lines) => WriteTranscript((db, tx) =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ValidateLines(lines);
        if (Execute(db, tx, """
            INSERT INTO transcript_chunks(job_id,ordinal,lines)
            SELECT id,@p1,@p2 FROM transcript_jobs WHERE id=@p0 AND state<>@p3
            ON CONFLICT(job_id,ordinal) DO UPDATE SET lines=excluded.lines
            """, jobId.ToString("N"), index, JsonSerializer.SerializeToUtf8Bytes(lines), (int)JobState.Complete) != 1)
            throw new IOException("转写任务已结束或已移除。");
    });

    public Dictionary<int, TranscriptLine[]> Chunks(Guid jobId) => ReadTranscript(db =>
    {
        using var cmd = Sql(db, null, "SELECT ordinal,lines FROM transcript_chunks WHERE job_id=@p0 ORDER BY ordinal",
            jobId.ToString("N"));
        using var reader = cmd.ExecuteReader();
        var chunks = new Dictionary<int, TranscriptLine[]>();
        while (reader.Read()) chunks.Add(reader.GetInt32(0), ReadLines(reader, 1));
        return chunks;
    });

    private static void ValidateLines(TranscriptLine[] lines)
    {
        HashSet<Guid> ids = [];
        foreach (var line in lines)
            if (line == null || line.Id == Guid.Empty || !ids.Add(line.Id) || line.Text == null ||
                line.Annotation?.Length > 2048 || line.DisplayName?.Length > 64 || line.StartMs < 0 || line.EndMs < line.StartMs ||
                line.EndMs > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond ||
                !Enum.IsDefined(line.Channel) || !Enum.IsDefined(line.Precision))
                throw new InvalidDataException("转写片段时间或声道无效。");
    }

    private static TranscriptLine[] ReadLines(SqliteDataReader reader, int column)
    {
        var lines = JsonSerializer.Deserialize<TranscriptLine[]>(reader.GetFieldValue<byte[]>(column), ArchiveJson)
            ?? throw new InvalidDataException("转写片段无效。");
        ValidateLines(lines);
        return lines;
    }

    public void SaveVersion(TranscriptVersion version) => WriteTranscript((db, tx) =>
    {
        RequireTranscriptOwner(db, tx, version.Id, version.RecordingId, version.MediaId);
        ValidateLines(version.Lines);
        string id = version.Id.ToString("N"), recording = version.RecordingId.ToString("N");
        using var existing = Sql(db, tx, "SELECT seq FROM transcript_versions WHERE id=@p0", id);
        if (existing.ExecuteScalar() is long sequence)
        {
            using var matches = Sql(db, tx, """
                SELECT summary IS @p1 FROM transcript_versions WHERE seq=@p0 AND created=@p2 AND model=@p3 AND text=@p4 AND lines=@p5
                """, sequence, version.Summary, version.Created.ToString("O"), version.Model, version.Text,
                JsonSerializer.SerializeToUtf8Bytes(version.Lines));
            if (matches.ExecuteScalar() is not long sameSummary)
                throw new IOException("已有转写版本的原文、时间轴或模型不可修改，请创建新版本。");
            // A caller saving the original draft again must not erase summaries added since it was read.
            if (sameSummary == 0 && version.Summary is { Length: > 0 } text)
                AppendSummary(db, tx, new(Guid.NewGuid(), version.Id, DateTimeOffset.UtcNow, "", "", text));
            return;
        }

        // Older libraries stored only the call-wide text. Capture it once, without inventing timestamps for lines.
        if (Execute(db, tx, """
            INSERT INTO transcript_versions(id,recording_id,media_id,created,model,text,lines,summary)
            SELECT lower(hex(randomblob(16))),r.id,@p0,r.created,'旧版转写',r.transcript,CAST('[]' AS BLOB),r.summary FROM recordings r
            WHERE r.id=@p1 AND r.transcript<>'' AND NOT EXISTS(
                SELECT 1 FROM transcript_versions WHERE recording_id=r.id AND text=r.transcript AND summary IS r.summary)
            """, version.MediaId.ToString("N"), recording) == 1)
            Execute(db, tx, SeedSummaries + " AND v.seq=last_insert_rowid()");
        InsertVersion(db, tx, version);
        Execute(db, tx, "UPDATE recordings SET transcript=@p1,summary=@p2 WHERE id=@p0", recording, version.Text, version.Summary);
        FinishSavedJobs(db, tx, id);
    });

    private static void InsertVersion(SqliteConnection db, SqliteTransaction tx, TranscriptVersion version, bool seedSummary = true)
    {
        Execute(db, tx, """
            INSERT INTO transcript_versions(id,recording_id,media_id,created,model,text,lines,summary)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7)
            """, version.Id.ToString("N"), version.RecordingId.ToString("N"), version.MediaId.ToString("N"),
            version.Created.ToString("O"), version.Model, version.Text, JsonSerializer.SerializeToUtf8Bytes(version.Lines), version.Summary);
        if (seedSummary && version.Summary is { Length: > 0 } text)
            InsertSummary(db, tx, new(Guid.NewGuid(), version.Id, version.Created, "", "", text));
    }

    public TranscriptVersion[] Versions(Guid mediaId) => ReadTranscript(db => ReadVersions(db, mediaId).ToArray());

    private static IEnumerable<TranscriptVersion> ReadVersions(SqliteConnection db, Guid? mediaId = null, SqliteTransaction? transaction = null, string? recording = null)
    {
        const string select = "SELECT id,recording_id,media_id,created,model,text,lines,summary FROM transcript_versions ";
        using var cmd = mediaId.HasValue
            ? Sql(db, transaction, select + "WHERE media_id=@p0 ORDER BY seq DESC", mediaId.Value.ToString("N"))
            : Sql(db, transaction, select + "WHERE @p0 IS NULL OR recording_id=@p0 ORDER BY seq", recording);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            yield return new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture), reader.GetString(4), reader.GetString(5),
                ReadLines(reader, 6), reader.IsDBNull(7) ? null : reader.GetString(7));
    }
}
