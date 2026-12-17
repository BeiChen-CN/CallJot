using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CallJot.Plugins;
using CallJot.Storage;
using Microsoft.Data.Sqlite;

namespace CallJot.Tests;

[TestClass]
public sealed class TranscriptStoreTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private static readonly DateTimeOffset Created = new(2025, 6, 12, 12, 30, 0, TimeSpan.FromHours(8));
    private LibraryDatabase Open(string name = "library") => new(Path.Combine(root.FullName, name));
    private string Archive => Path.Combine(root.FullName, "backup.zip");
    private string Destination => Path.Combine(root.FullName, "restored");

    [TestCleanup] public void Cleanup() => root.Delete(true);

    private RecordingFile Take(string name = "first.wav") =>
        new(Path.Combine(root.FullName, name), TimeSpan.FromSeconds(5), 100, "已保存") { Created = Created, Missing = true };

    private static TranscriptJob Job(RecordingFile file) => new(Guid.NewGuid(), file.RecordingId, file.MediaId,
        Created.AddMinutes(1), "测试模型", true, JobState.Running, 40, null, "private-fingerprint");

    private static TranscriptVersion Version(TranscriptJob job, string text) => new(job.Id, job.RecordingId, job.MediaId,
        job.Created.AddSeconds(2), job.Model, text,
        [new(40, 150, "重叠发言甲", SpeechChannel.Remote, TimingPrecision.Segment),
         new(65, 170, "重叠发言乙", SpeechChannel.Microphone, TimingPrecision.Chunk)]);

    private static void Execute(LibraryDatabase library, string sql)
    {
        using var db = library.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [TestMethod]
    public void ExistingVersionOneLibraryKeepsMediaAndLegacyTextThroughUpgrade()
    {
        var db = Open();
        Directory.CreateDirectory(db.Root);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(db.Root, "library.db"), Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE recordings(id TEXT PRIMARY KEY, contact TEXT, source TEXT NOT NULL, split INTEGER,
                    created TEXT NOT NULL, transcript TEXT, summary TEXT);
                CREATE TABLE media(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL REFERENCES recordings(id),
                    path TEXT NOT NULL COLLATE NOCASE, original_path TEXT, bytes INTEGER NOT NULL, modified_ticks INTEGER NOT NULL,
                    duration_ticks INTEGER, status TEXT NOT NULL, resume_ticks INTEGER NOT NULL DEFAULT 0, missing INTEGER NOT NULL DEFAULT 0);
                INSERT INTO recordings VALUES('11111111111111111111111111111111',NULL,'本地',NULL,'2025-06-12T12:30:00+08:00','旧原文','旧摘要');
                INSERT INTO media VALUES('22222222222222222222222222222222','11111111111111111111111111111111',
                    @path,NULL,100,0,50000000,'已保存',10000,1);
                PRAGMA user_version=1;
                """;
            command.Parameters.AddWithValue("@path", Path.Combine(root.FullName, "old.wav"));
            command.ExecuteNonQuery();
        }
        var original = db.Query().Single();
        Assert.AreEqual("旧原文", original.Text);
        db.SaveVersion(Version(Job(original), "新原文"));
        var upgraded = Open().Query().Single();
        Assert.AreEqual(original.MediaId, upgraded.MediaId);
        Assert.AreEqual(TimeSpan.FromMilliseconds(1), upgraded.Resume);
        Assert.AreEqual("新原文", upgraded.Text);
        Assert.IsNull(upgraded.Summary);
        var legacy = db.Versions(upgraded.MediaId).Single(v => v.Text == "旧原文");
        Assert.AreEqual("旧摘要", legacy.Summary);
    }

    [TestMethod]
    public void RestartResumesSparseChunksIncludingSilenceAndCompletionClearsOnlyThisJob()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var job = Job(file);
        var other = Job(file) with { Automatic = false };
        db.SaveJob(job);
        db.SaveJob(other);
        var lines = Version(job, "原文").Lines;
        db.SaveChunk(job.Id, 0, []);
        db.SaveChunk(job.Id, 2, lines);
        db.SaveChunk(job.Id, 2, lines);
        db.SaveChunk(other.Id, 0, lines);
        var failed = job with { State = JobState.Failed, Percent = 68, Error = "中断" };
        db.SaveJob(failed);

        ITranscriptStore restarted = Open();
        var saved = restarted.Jobs().Single(j => j.Id == job.Id);
        Assert.AreEqual(failed, saved);
        Assert.AreEqual(failed.Created.Offset, saved.Created.Offset);
        var chunks = restarted.Chunks(job.Id);
        Assert.HasCount(2, chunks);
        Assert.IsEmpty(chunks[0]);
        CollectionAssert.AreEqual(lines, chunks[2]);
        var complete = job with { State = JobState.Complete, Percent = 100 };
        restarted.SaveJob(complete);
        Assert.Throws<IOException>(() => restarted.SaveChunk(job.Id, 3, lines));
        Assert.IsEmpty(db.Chunks(job.Id));
        Assert.AreEqual(complete, db.Jobs().Single(j => j.Id == job.Id));
        CollectionAssert.AreEqual(lines, db.Chunks(other.Id)[0]);
        db.SaveJob(other with { Fingerprint = "different-input" });
        Assert.IsEmpty(db.Chunks(other.Id));
    }

    [TestMethod]
    public void SavingDraftCommitsProgressAndRepairsInterruptedOlderWritesOnRestart()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var job = Job(file);
        var other = Job(file);
        db.SaveJob(job);
        db.SaveJob(other);
        db.SaveChunk(job.Id, 0, []);
        db.SaveChunk(other.Id, 0, []);
        db.SaveVersion(Version(job, "已写入"));
        db.SaveJob(job with { Percent = 93 });
        var complete = job with { State = JobState.Complete, Percent = 100 };
        Assert.AreEqual(complete, db.Jobs().Single(j => j.Id == job.Id));
        Assert.IsEmpty(db.Chunks(job.Id));
        Execute(db, $"""
            UPDATE transcript_jobs SET state={(int)JobState.Running},percent=90 WHERE id='{job.Id:N}';
            INSERT INTO transcript_chunks VALUES('{job.Id:N}',0,CAST('[]' AS BLOB));
            """);
        var restart = Open();
        Assert.AreEqual(complete, restart.Jobs().Single(j => j.Id == job.Id));
        Assert.IsEmpty(restart.Chunks(job.Id));
        Assert.AreEqual(other, restart.Jobs().Single(j => j.Id == other.Id));
        Assert.IsTrue(restart.Chunks(other.Id).ContainsKey(0));
        Assert.AreEqual("已写入", restart.Versions(file.MediaId).Single().Text);
    }

    [TestMethod]
    public void CompletionWriteFailurePreservesCheckpointAndDoesNotPublishDraft()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var job = Job(file);
        db.SaveJob(job);
        db.SaveChunk(job.Id, 0, []);
        Execute(db, "CREATE TRIGGER reject_completion BEFORE UPDATE OF state ON transcript_jobs BEGIN SELECT RAISE(ABORT,'failed'); END;");
        Assert.Throws<IOException>(() => db.SaveVersion(Version(job, "新稿")));
        Assert.IsEmpty(db.Versions(file.MediaId));
        Assert.IsNull(db.Query().Single().Text);
        Assert.AreEqual(job, db.Jobs().Single());
        Assert.IsTrue(db.Chunks(job.Id).ContainsKey(0));
    }

    [TestMethod]
    public void MismatchedOwnersAndReusedJobIdsCannotMoveResultsOrChunks()
    {
        var db = Open();
        var first = Take();
        var other = Take("other.wav");
        db.ImportMany([first, other]);
        var job = Job(first);
        var wrong = job with { MediaId = other.MediaId };
        Assert.Throws<IOException>(() => db.SaveJob(wrong));
        Assert.Throws<IOException>(() => db.SaveVersion(Version(wrong, "错误")));
        Assert.Throws<IOException>(() => db.SaveChunk(job.Id, 0, []));
        db.SaveJob(job);
        db.SaveChunk(job.Id, 0, []);
        var stolen = Job(other) with { Id = job.Id };
        Assert.Throws<IOException>(() => db.SaveJob(stolen with { State = JobState.Complete }));
        Assert.Throws<IOException>(() => db.SaveVersion(Version(stolen, "错误")));
        Assert.AreEqual(job, db.Jobs().Single());
        Assert.IsTrue(db.Chunks(job.Id).ContainsKey(0));
        Assert.IsEmpty(db.Versions(other.MediaId));
        Assert.IsTrue(db.Query().All(f => f.Text == null));
    }

    [TestMethod]
    public void RerunKeepsLegacyAndPriorDraftsAndLateSummaryCannotReplaceCurrentText()
    {
        var db = Open();
        var file = Take() with { Text = "旧稿", Summary = "旧摘要" };
        db.Import(file);
        var first = Version(Job(file), "初稿");
        db.SaveVersion(first);
        Assert.IsNull(db.Query().Single().Summary);
        db.SaveVersion(first with { Summary = "初稿摘要" });
        Assert.AreEqual("初稿摘要", db.Query().Single().Summary);
        var latest = Version(Job(file), "重跑原文");
        db.SaveVersion(latest);
        db.SaveVersion(first with { Summary = "补充初稿摘要" });
        var restarted = Open();
        var current = restarted.Query().Single();
        Assert.AreEqual(latest.Text, current.Text);
        Assert.IsNull(current.Summary);
        var versions = restarted.Versions(file.MediaId);
        Assert.HasCount(3, versions);
        Assert.AreEqual(latest.Id, versions[0].Id);
        Assert.AreEqual(first.Id, versions[1].Id);
        Assert.AreEqual("补充初稿摘要", versions[1].Summary);
        CollectionAssert.AreEqual(first.Lines, versions[1].Lines);
        Assert.AreEqual(file.Text, versions[2].Text);
        Assert.AreEqual(file.Summary, versions[2].Summary);
        Assert.IsEmpty(versions[2].Lines);
    }

    [TestMethod]
    public void SameIdAllowsOnlySummaryAndFailedChangesLeaveBothViewsUntouched()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var version = Version(Job(file), "原文");
        db.SaveVersion(version);
        var edited = version with { Summary = "错误摘要" };
        Assert.Throws<IOException>(() => db.SaveVersion(edited with { Text = "另一份" }));
        Assert.Throws<IOException>(() => db.SaveVersion(edited with { Model = "另一模型" }));
        Assert.Throws<IOException>(() => db.SaveVersion(edited with { Created = Created }));
        Assert.Throws<IOException>(() => db.SaveVersion(edited with { Lines = [version.Lines[0] with { EndMs = 300 }] }));
        var stored = db.Versions(file.MediaId).Single();
        Assert.AreEqual(version, stored with { Lines = version.Lines });
        CollectionAssert.AreEqual(version.Lines, stored.Lines);
        var current = db.Query().Single();
        Assert.AreEqual(version.Text, current.Text);
        Assert.IsNull(current.Summary);
    }

    [TestMethod]
    public void FailingRecordingUpdateRollsBackBothLegacyAndNewVersions()
    {
        var db = Open();
        var file = Take() with { Text = "旧稿", Summary = "摘要" };
        db.Import(file);
        Execute(db, """
            CREATE TRIGGER reject_text BEFORE UPDATE OF transcript ON recordings
            BEGIN SELECT RAISE(ABORT,'failed'); END;
            """);
        Assert.Throws<IOException>(() => db.SaveVersion(Version(Job(file), "新稿")));
        Assert.IsEmpty(db.Versions(file.MediaId));
        var row = db.Query().Single();
        Assert.AreEqual(file.Text, row.Text);
        Assert.AreEqual(file.Summary, row.Summary);
    }

    [TestMethod]
    public void PurgeRemovesJobsChunksAndVersionsAndRestoresSurvivingTake()
    {
        var db = Open();
        var file = Take();
        var trash = Take("trash.wav") with { RecordingId = file.RecordingId, OriginalPath = file.Path };
        db.ImportMany([file, trash]);
        var survivor = Version(Job(file), "保留") with { Summary = "保留摘要" };
        db.SaveVersion(survivor);
        var job = Job(trash);
        db.SaveJob(job);
        db.SaveChunk(job.Id, 1, []);
        db.SaveVersion(Version(job, "删除"));
        Assert.AreEqual("删除", db.Query().Single().Text);
        db.Purge(db.Query(true).Single());
        Assert.IsEmpty(db.Jobs());
        Assert.IsEmpty(db.Chunks(job.Id));
        Assert.IsEmpty(db.Versions(job.MediaId));
        Assert.Throws<IOException>(() => db.SaveJob(job));
        Assert.AreEqual(survivor.Id, db.Versions(file.MediaId).Single().Id);
        var remaining = db.Query().Single();
        Assert.AreEqual(survivor.Text, remaining.Text);
        Assert.AreEqual(survivor.Summary, remaining.Summary);
    }

    [TestMethod]
    public void ArchiveRestoresAllTakesAndRemapsRepeatedImportsWithoutPrivateQueueOrOptIn()
    {
        var db = Open();
        var file = Take();
        var other = Take("trash.wav") with { RecordingId = file.RecordingId, OriginalPath = file.Path };
        db.ImportMany([file, other]);
        var job = Job(file);
        db.SaveJob(job);
        var first = Version(job, "初稿");
        db.SaveVersion(first);
        db.SaveJob(job with { State = JobState.Complete, Percent = 100 });
        var second = Version(Job(other), "另一段");
        db.SaveVersion(second);
        var latest = Version(Job(file), "新稿") with { Summary = "新摘要" };
        db.SaveVersion(latest);
        var pending = Job(other) with { State = JobState.Failed, Error = "private-error" };
        db.SaveJob(pending);
        db.SaveChunk(pending.Id, 1, [new(0, 5, "private-chunk", SpeechChannel.Mixed, TimingPrecision.Unknown)]);
        db.Backup(Archive, new() { Ai = new() { AutoTranscribe = true, Hotwords = "private-words", EncryptedKey = "private-key" } });
        using (var zip = ZipFile.OpenRead(Archive))
        using (var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open()))
        {
            string manifest = reader.ReadToEnd();
            foreach (var secret in new[] { job.Fingerprint, pending.Error!, "private-chunk", "private-words", "private-key" })
                Assert.DoesNotContain(secret, manifest);
        }
        var restored = Open("clean");
        Assert.IsFalse(restored.Restore(Archive, Destination).Ai.AutoTranscribe);
        Assert.IsEmpty(restored.Jobs());
        Assert.IsEmpty(restored.Chunks(pending.Id));
        var history = restored.Versions(file.MediaId);
        Assert.HasCount(2, history);
        Assert.AreEqual(latest, history[0] with { Lines = latest.Lines });
        Assert.AreEqual(latest.Created.Offset, history[0].Created.Offset);
        CollectionAssert.AreEqual(latest.Lines, history[0].Lines);
        Assert.AreEqual(first.Id, history[1].Id);
        Assert.AreEqual(second.Id, restored.Versions(other.MediaId).Single().Id);

        restored.Restore(Archive, Destination);
        var copy = restored.Query().Single(f => f.MediaId != file.MediaId);
        var trashCopy = restored.Query(true).Single(f => f.MediaId != other.MediaId);
        Assert.AreNotEqual(file.RecordingId, copy.RecordingId);
        Assert.AreEqual(copy.RecordingId, trashCopy.RecordingId);
        Assert.AreEqual(latest.Text, copy.Text);
        Assert.AreEqual(latest.Summary, copy.Summary);
        var copied = restored.Versions(copy.MediaId);
        Assert.HasCount(2, copied);
        Assert.IsTrue(copied.All(v => v.RecordingId == copy.RecordingId && v.Id != first.Id && v.Id != latest.Id));
        Assert.AreNotEqual(latest.Lines[0].Id, copied[0].Lines[0].Id);
        Assert.AreEqual(latest.Lines[0].Text, copied[0].Lines[0].Text);
        var otherCopy = restored.Versions(trashCopy.MediaId).Single();
        Assert.AreNotEqual(second.Id, otherCopy.Id);
        Assert.AreEqual(copy.RecordingId, otherCopy.RecordingId);
        restored.SaveVersion(copied[0] with { Summary = "副本摘要" });
        Assert.AreEqual(latest.Summary, restored.Versions(file.MediaId)[0].Summary);
        Assert.AreEqual("副本摘要", restored.Query().Single(f => f.MediaId == copy.MediaId).Summary);
    }

    [TestMethod]
    public void ForgedArchiveCannotAttachVersionToAnotherRecording()
    {
        var db = Open();
        var file = Take();
        var other = Take("other.wav");
        db.ImportMany([file, other]);
        db.SaveVersion(Version(Job(file), "原文"));
        db.Backup(Archive, new());
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
        {
            JsonNode manifest;
            using (var input = zip.GetEntry("manifest.json")!.Open()) manifest = JsonNode.Parse(input)!;
            var call = manifest["Calls"]!.AsArray().Single(c => c!["Versions"] != null)!;
            call["Versions"]![0]!["MediaId"] = other.MediaId.ToString();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            Replace("manifest.json", bytes);
            Replace("manifest.sha256", Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes))));
            void Replace(string name, byte[] content)
            {
                zip.GetEntry(name)!.Delete();
                using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                output.Write(content);
            }
        }
        var target = Open("clean");
        Assert.Throws<InvalidDataException>(() => target.Restore(Archive, Destination));
        Assert.IsEmpty(target.Query());
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public void VersionImportFailureRollsBackFilesAndRecordsTogether()
    {
        var db = Open();
        var file = Take() with { Bytes = 3, Missing = false };
        File.WriteAllBytes(file.Path, [1, 2, 3]);
        db.Import(file);
        db.SaveVersion(Version(Job(file), "原文"));
        db.Backup(Archive, new());
        var target = Open("clean");
        Execute(target, """
            CREATE TRIGGER reject_version BEFORE INSERT ON transcript_versions
            BEGIN SELECT RAISE(ABORT,'failed'); END;
            """);
        Assert.Throws<SqliteException>(() => target.Restore(Archive, Destination));
        Assert.IsEmpty(target.Query());
        Assert.IsEmpty(Directory.GetFileSystemEntries(Destination));
    }

    [TestMethod]
    public void DamagedMetadataAndTimelinesExposeDataErrorsAndMissingTablesExposeIoErrors()
    {
        var db = Open();
        var file = Take();
        var job = Job(file);
        db.Import(file);
        db.SaveJob(job);
        db.SaveChunk(job.Id, 0, []);
        db.SaveVersion(Version(Job(file), "原文"));
        Execute(db, """
            UPDATE transcript_jobs SET created='invalid';
            UPDATE transcript_chunks SET lines=CAST('{' AS BLOB);
            UPDATE transcript_versions SET lines=CAST('[null]' AS BLOB);
            """);
        Assert.Throws<InvalidDataException>(() => db.Jobs());
        Assert.Throws<InvalidDataException>(() => db.Chunks(job.Id));
        Assert.Throws<InvalidDataException>(() => db.Versions(file.MediaId));
        Execute(db, "DROP TABLE transcript_chunks; DROP TABLE transcript_jobs; DROP TABLE transcript_versions;");
        Assert.Throws<IOException>(() => db.Jobs());
        Assert.Throws<IOException>(() => db.Chunks(job.Id));
        Assert.Throws<IOException>(() => db.Versions(file.MediaId));
    }
}
