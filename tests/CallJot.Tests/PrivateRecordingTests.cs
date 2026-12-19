using CallJot.Plugins;
using CallJot.Storage;
using Microsoft.Data.Sqlite;
using NAudio.Wave;
using System.Security.Cryptography;
using System.Text;

namespace CallJot.Tests;

[TestClass]
public class PrivateRecordingTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private const string Password = "isolated-test-password";
    private readonly string recovery = PrivateRecording.NewRecoveryCode();
    private string Target => Path.Combine(root.FullName, "out");
    private LibraryDatabase Library => new(Path.Combine(root.FullName, "app"));

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    private RecordingFile Take(string name, Guid call)
    {
        string path = Path.Combine(root.FullName, name + ".wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1))) writer.Write(RandomNumberGenerator.GetBytes(320000));
        return RecordingStore.Read(new FileInfo(path)) with { RecordingId = call, Bookmarks = [TimeSpan.Zero] };
    }

    [TestMethod]
    public void SealingRemovesOnlySelectedCallAndFullTextIndexAndBothKeysRecoverMetadata()
    {
        var db = Library;
        var first = Take("机密原件", Guid.NewGuid());
        var second = Take("second", first.RecordingId);
        var other = Take("不相干的记录", Guid.NewGuid());
        db.ImportMany([first, second, other]);
        db.SetLabels(first, new("加密标题", "测试", true, false, 4));
        var draft = new TranscriptVersion(Guid.NewGuid(), first.RecordingId, first.MediaId, DateTimeOffset.Now, "local", "季度敏感原句",
            [new(0, 900, "季度敏感原句", SpeechChannel.Microphone, TimingPrecision.Segment)], "不公开的摘要");
        db.SaveVersion(draft);
        db.ConfirmTask(Commitment.From(draft, draft.Lines[0], first.Created) with { ReviewedNumbers = "金额复核 12.50 元" });
        db.SaveBookmarkNote(second.MediaId, TimeSpan.Zero, "会议手写备注");
        var bytes = File.ReadAllBytes(first.Path);
        Assert.HasCount(1, db.Search("季度敏感原句"));
        string path = db.Seal(db.PreviewSeal(first), Password, recovery);
        Assert.IsFalse(File.Exists(first.Path));
        Assert.IsFalse(File.Exists(second.Path));
        Assert.AreEqual(other.MediaId, Library.Query().Single().MediaId);
        Assert.IsEmpty(Library.Search("敏感"));
        Assert.IsEmpty(db.Search("会议手写备注"));
        Assert.IsEmpty(db.Search("不公开的摘要"));
        Assert.AreEqual(other.MediaId, db.Search("不相干的记录").Single().MediaId);
        Assert.IsEmpty(db.Versions(first.MediaId));
        byte[] cipher = File.ReadAllBytes(path);
        Assert.AreEqual((long)cipher.Length, db.Space().Encrypted);
        Assert.AreEqual(-1, cipher.AsSpan().IndexOf(bytes.AsSpan(500, 100)));
        foreach (string word in new[] { "季度敏感原句", "不公开的摘要", "机密原件", "会议手写备注", Password, recovery })
        {
            Assert.AreEqual(-1, cipher.AsSpan().IndexOf(Encoding.UTF8.GetBytes(word)));
            Assert.AreEqual(-1, File.ReadAllBytes(Path.Combine(db.Root, "library.db")).AsSpan().IndexOf(Encoding.UTF8.GetBytes(word)));
        }
        string backup = Path.Combine(root.FullName, "copy.cjseal");
        LibraryDatabase.CopyPrivate(path, backup);
        CollectionAssert.AreEqual(cipher, File.ReadAllBytes(backup));
        Assert.Throws<IOException>(() => LibraryDatabase.CopyPrivate(path, backup));
        var fresh = new LibraryDatabase(Path.Combine(root.FullName, "other"));
        fresh.RestorePrivate(backup, Target, recovery);
        Assert.HasCount(2, fresh.Query());
        Assert.IsTrue(fresh.Query().All(new LabelFilter(4, Favorite: true, Tag: "测试").Matches));
        Assert.AreEqual(draft.Id, fresh.Search("不公开的摘要").Single().VersionId);
        Assert.AreEqual("金额复核 12.50 元", fresh.Tasks().Single().Numbers);
        Assert.AreEqual(second.MediaId, fresh.Search("会议手写备注").Single().MediaId);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(fresh.Query().Single(f => f.MediaId == first.MediaId).Path));
        db.RestorePrivate(path, Target, Password);
        Assert.AreEqual(first.MediaId, db.Search("季度敏感原句").Single().MediaId);
        Assert.IsTrue(File.Exists(path));
    }

    [TestMethod]
    public void WrongCredentialOrDamagedSlotAndInnerBlockNeverPublishMediaOrText()
    {
        var db = Library;
        var file = Take("sample", Guid.NewGuid());
        db.Import(file);
        var path = db.Seal([file], Password, recovery);
        Assert.ThrowsExactly<InvalidDataException>(() => db.RestorePrivate(path, Target, Password + "x"));
        Assert.ThrowsExactly<InvalidDataException>(() => db.RestorePrivate(path, Target, PrivateRecording.NewRecoveryCode()));
        var data = File.ReadAllBytes(path);
        foreach (int index in new[] { 112, 20000, data.Length - 1 })
        {
            data[index] ^= 1;
            File.WriteAllBytes(path, data);
            Assert.ThrowsExactly<InvalidDataException>(() => db.RestorePrivate(path, Target, Password));
            data[index] ^= 1;
            Assert.IsEmpty(db.Query());
            Assert.IsFalse(Directory.Exists(Target) && Directory.EnumerateFileSystemEntries(Target).Any());
        }
        File.WriteAllBytes(path, data);
        Assert.Throws<OperationCanceledException>(() => db.RestorePrivate(path, Target, Password, new CancellationToken(true)));
        Assert.IsEmpty(db.Query());
    }

    [TestMethod]
    public void CommitFailureRestoresEveryOriginalAndPreservesTheSearchIndex()
    {
        var db = Library;
        var one = Take("需要保留原件", Guid.NewGuid());
        var two = Take("other", one.RecordingId);
        db.ImportMany([one, two]);
        db.RebuildSearch();
        using (var connection = db.Open())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE reject_seal(id TEXT REFERENCES recordings(id) DEFERRABLE INITIALLY DEFERRED);
                CREATE TRIGGER fail_commit AFTER DELETE ON media BEGIN INSERT INTO reject_seal VALUES('absent'); END;
                """;
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => db.Seal(db.PreviewSeal(one), Password, recovery));
        Assert.IsTrue(File.Exists(one.Path) && File.Exists(two.Path));
        Assert.AreEqual(one.MediaId, db.Search("需要保留原件").Single().MediaId);
        var backup = db.PrivateFiles().Single();
        var fresh = new LibraryDatabase(Path.Combine(root.FullName, "restore"));
        fresh.RestorePrivate(backup.FullName, Target, recovery);
        Assert.HasCount(2, fresh.Query());
    }

    [TestMethod]
    public void StaleOrRestrictedSourceCannotBeRemovedAndCancellationLeavesNoArtifacts()
    {
        var db = Library;
        var one = Take("one", Guid.NewGuid());
        var other = Take("foreign", Guid.NewGuid()) with { Referenced = true };
        db.ImportMany([one, other]);
        Assert.Throws<IOException>(() => db.PreviewSeal(other));
        var confirmed = db.PreviewSeal(one);
        db.SetProtection(one, true);
        Assert.Throws<IOException>(() => db.Seal(confirmed, Password, recovery));
        db.SetProtection(one, false);
        Assert.Throws<ArgumentException>(() => db.Seal(confirmed, "short", recovery));
        Assert.Throws<OperationCanceledException>(() => db.Seal(confirmed, Password, recovery, new CancellationToken(true)));
        using (File.OpenRead(one.Path)) Assert.Throws<IOException>(() => db.Seal(confirmed, Password, recovery));
        var added = Take("late", one.RecordingId);
        db.Import(added);
        Assert.Throws<IOException>(() => db.Seal(confirmed, Password, recovery));
        db.Recycle(added);
        Assert.Throws<IOException>(() => db.PreviewSeal(one));
        Assert.IsTrue(File.Exists(one.Path) && File.Exists(other.Path));
        Assert.IsEmpty(Directory.EnumerateFiles(db.PrivateFolder));
    }
}
