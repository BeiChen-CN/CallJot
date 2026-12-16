using System.Globalization;
using CallJot.Plugins;
using Microsoft.Data.Sqlite;

namespace CallJot.Storage;

internal sealed partial class LibraryDatabase : ISummaryStore
{
    // Old drafts have no summary metadata. Retain their original time, without claiming a template or model.
    private const string SeedSummaries = """
        INSERT INTO summary_revisions(id,version_id,created,template,model,text)
        SELECT lower(hex(randomblob(16))),v.id,v.created,'','',v.summary FROM transcript_versions v
        WHERE v.summary<>'' AND NOT EXISTS(SELECT 1 FROM summary_revisions WHERE version_id=v.id)
        """;

    private const string SummarySchema = """
        CREATE TABLE IF NOT EXISTS summary_revisions(
            seq INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE,
            version_id TEXT NOT NULL REFERENCES transcript_versions(id) ON DELETE CASCADE,
            created TEXT NOT NULL, template TEXT NOT NULL, model TEXT NOT NULL, text TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS summaries_version ON summary_revisions(version_id);
        CREATE TRIGGER IF NOT EXISTS current_summary AFTER UPDATE OF summary ON transcript_versions
        WHEN OLD.summary IS NOT NEW.summary AND NEW.seq=(
            SELECT MAX(seq) FROM transcript_versions WHERE recording_id=NEW.recording_id)
        BEGIN
            UPDATE recordings SET summary=NEW.summary
            WHERE id=NEW.recording_id AND transcript=OLD.text AND summary IS OLD.summary;
        END;
        """ + SeedSummaries + ";";

    public SummaryRevision[] Summaries(Guid versionId) => ReadTranscript(db => ReadSummaries(db, versionId).ToArray());

    // Use insertion order, including for equal timestamps. Restore replays the archive oldest first.
    private static IEnumerable<SummaryRevision> ReadSummaries(SqliteConnection db, Guid? versionId = null,
        SqliteTransaction? transaction = null)
    {
        const string select = "SELECT id,version_id,created,template,model,text FROM summary_revisions ";
        using var cmd = versionId.HasValue
            ? Sql(db, transaction, select + "WHERE version_id=@p0 ORDER BY seq DESC", versionId.Value.ToString("N"))
            : Sql(db, transaction, select + "ORDER BY seq");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            yield return new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture), reader.GetString(3),
                reader.GetString(4), reader.GetString(5));
    }

    public void SaveSummary(SummaryRevision value) => WriteTranscript((db, tx) => AppendSummary(db, tx, value));

    private static void AppendSummary(SqliteConnection db, SqliteTransaction tx, SummaryRevision value)
    {
        if (value.Id == Guid.Empty || value.VersionId == Guid.Empty || string.IsNullOrWhiteSpace(value.Text))
            throw new InvalidDataException("摘要标识或正文无效。");
        InsertSummary(db, tx, value);
        Execute(db, tx, "UPDATE transcript_versions SET summary=@p1 WHERE id=@p0 AND summary IS NOT @p1",
            value.VersionId.ToString("N"), value.Text);
    }

    private static void InsertSummary(SqliteConnection db, SqliteTransaction tx, SummaryRevision value) =>
        Execute(db, tx, """
            INSERT INTO summary_revisions(id,version_id,created,template,model,text)
            VALUES(@p0,@p1,@p2,@p3,@p4,@p5)
            """, value.Id.ToString("N"), value.VersionId.ToString("N"), value.Created.ToString("O"),
            value.Template, value.Model, value.Text);

    public void DeleteSummary(Guid versionId, Guid summaryId) => WriteTranscript((db, tx) =>
    {
        string version = versionId.ToString("N");
        using var delete = Sql(db, tx, "DELETE FROM summary_revisions WHERE version_id=@p0 AND id=@p1 RETURNING seq",
            version, summaryId.ToString("N"));
        if (delete.ExecuteScalar() is not long sequence) throw new IOException("摘要已移除或不属于所选转写版本。");
        Execute(db, tx, """
            UPDATE transcript_versions SET summary=(
                SELECT text FROM summary_revisions WHERE version_id=@p0 ORDER BY seq DESC LIMIT 1)
            WHERE id=@p0 AND NOT EXISTS(SELECT 1 FROM summary_revisions WHERE version_id=@p0 AND seq>@p1)
            """, version, sequence);
    });
}
