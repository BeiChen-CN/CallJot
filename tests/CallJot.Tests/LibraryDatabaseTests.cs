using System.Security.Cryptography;
using CallJot.Audio;
using CallJot.Playback;
using CallJot.Storage;
using Microsoft.Data.Sqlite;

namespace CallJot.Tests;

[TestClass]
public sealed class LibraryDatabaseTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Audio => Path.Combine(root.FullName, "custom", "same.wav");
    private string Data => Path.Combine(root.FullName, "profile");
    private string Legacy => Path.Combine(Data, "Playback");
    private string Folder => Path.GetDirectoryName(Audio)!;
    private static void Wave(string path, int seconds = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new PcmOutput(File.Create(path));
        var samples = new float[96000 * seconds];
        writer.Write(samples, samples.Length);
    }
    [TestCleanup] public void Cleanup() => root.Delete(true);

    [TestMethod]
    public void ImportRetainsLegacyFilesAndReopensStableIdentities()
    {
        var database = new LibraryDatabase(Data);
        Assert.IsEmpty(database.Scan(Folder, []));
        Wave(Audio);
        var history = PlaybackHistory.Load(Audio, TimeSpan.FromSeconds(1), Legacy);
        history.Resume = TimeSpan.FromMilliseconds(333);
        history.Add(TimeSpan.FromMilliseconds(250));
        history.Save();
        string json = Directory.GetFiles(Legacy).Single();
        var content = File.ReadAllBytes(json);
        var hash = SHA256.HashData(File.ReadAllBytes(Audio));
        File.SetAttributes(Audio, FileAttributes.ReadOnly);
        File.SetAttributes(json, FileAttributes.ReadOnly);
        try
        {
            var file = database.Scan(Folder, []).Single();
            Assert.AreEqual(TimeSpan.FromSeconds(1), file.Length);
            Assert.IsNull(file.SplitChannels);
            Assert.AreEqual(history.Resume, file.Resume);
            Assert.AreEqual(history.Bookmarks.Single(), file.Bookmarks.Single());
            var updated = PlaybackHistory.Load(file, file.Length!.Value);
            updated.Resume = TimeSpan.FromMilliseconds(612);
            updated.Add(TimeSpan.FromMilliseconds(811));
            updated.Save();
            var again = new LibraryDatabase(Data).Scan(Folder, []).Single();
            Assert.AreEqual(file.MediaId, again.MediaId);
            Assert.AreEqual(file.RecordingId, again.RecordingId);
            Assert.AreEqual(updated.Resume, again.Resume);
            CollectionAssert.AreEqual(updated.Bookmarks.ToArray(), again.Bookmarks);
            CollectionAssert.AreEqual(content, File.ReadAllBytes(json));
            CollectionAssert.AreEqual(hash, SHA256.HashData(File.ReadAllBytes(Audio)));
        }
        finally { File.SetAttributes(Audio, FileAttributes.Normal); File.SetAttributes(json, FileAttributes.Normal); }
    }

    [TestMethod]
    public void ImportListsUnmatchedAndDamagedHistoryAndExcludesLiveFiles()
    {
        Wave(Audio);
        PlaybackHistory.Load(Audio, TimeSpan.FromSeconds(1), Legacy).Save();
        string bad = Directory.GetFiles(Legacy).Single();
        File.WriteAllText(bad, "{");
        File.WriteAllText(Path.Combine(Legacy, "orphan.json"), "{}");
        Wave(Path.Combine(Folder, "active.wav"));
        var database = new LibraryDatabase(Data);
        var active = new[] { Path.Combine(Folder, "active.wav") };
        var file = database.Scan(Folder, active).Single();
        Assert.AreEqual(Audio, file.Path);
        Assert.Contains(Path.GetFileName(bad), database.MigrationReport);
        Assert.Contains("损坏", database.MigrationReport);
        Assert.Contains("orphan.json", database.MigrationReport);
        Assert.AreEqual("{", File.ReadAllText(bad));
        File.Delete(Audio);
        var missing = database.Scan(Folder, active).Single();
        Assert.IsTrue(missing.Missing);
        Assert.IsFalse(missing.Playable);
        Assert.AreEqual(file.MediaId, missing.MediaId);
    }

    [TestMethod]
    public void InterruptedScanRollsBackAndCanRetry()
    {
        Wave(Audio);
        Wave(Path.Combine(Folder, "next.wav"));
        var database = new LibraryDatabase(Data);
        using (var db = database.Open())
        using (var sql = db.CreateCommand())
        {
            sql.CommandText = "CREATE TRIGGER fail_second BEFORE INSERT ON media WHEN (SELECT count(*) FROM media) > 0 BEGIN SELECT RAISE(ABORT,'failure'); END;";
            sql.ExecuteNonQuery();
            Assert.ThrowsExactly<SqliteException>(() => database.Scan(Folder, []));
            Assert.IsEmpty(database.Query());
            sql.CommandText = "DROP TRIGGER fail_second";
            sql.ExecuteNonQuery();
        }
        Assert.HasCount(2, new LibraryDatabase(Data).Scan(Folder, []));
        Assert.HasCount(2, database.Scan(Folder, []));
    }

    [TestMethod]
    public void SqliteFullRollsBackOnlyTheFailedWriteAndLeavesPlayableMedia()
    {
        Wave(Audio);
        var library = new LibraryDatabase(Data);
        var file = library.Scan(Folder, []).Single();
        using (var connection = library.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA page_count";
            long pages = (long)command.ExecuteScalar()!;
            command.CommandText = $"PRAGMA max_page_count={pages}";
            Assert.AreEqual(pages, (long)command.ExecuteScalar()!);
            command.CommandText = "UPDATE recordings SET transcript=zeroblob(1048576)";
            var failure = Assert.ThrowsExactly<SqliteException>(() => command.ExecuteNonQuery());
            Assert.AreEqual(13, failure.SqliteErrorCode);
        }
        var untouched = library.Scan(Folder, []).Single();
        Assert.AreEqual(file.RecordingId, untouched.RecordingId);
        Assert.IsNull(untouched.Text);
        Assert.IsTrue(untouched.Playable);
        library.SaveText(file.RecordingId, "正常重试", null);
        Assert.AreEqual("正常重试", library.Query().Single().Text);
    }

    [TestMethod]
    public void DatabaseUnavailableLeavesMediaReadableByFolderMode()
    {
        Wave(Audio);
        File.WriteAllText(Data, "occupied");
        var store = new RecordingStore(new LibraryDatabase(Data));
        Assert.Throws<IOException>(() => store.List(Folder, []));
        store.Fallback("已回退");
        Assert.IsTrue(store.List(Folder, []).Single().Playable);
        Assert.AreEqual("occupied", File.ReadAllText(Data));
    }

    [TestMethod]
    public void SameCallDifferentTakesKeepContactSplitAndNonoverlappingBookmarks()
    {
        var database = new LibraryDatabase(Data);
        var call = Guid.NewGuid();
        var now = DateTimeOffset.Now;
        var second = Path.Combine(Folder, "take-two.wav");
        foreach (var path in new[] { Audio, second })
        {
            database.BeginCapture(path);
            Wave(path);
            Assert.IsFalse(database.Scan(Folder, []).Any(f => f.Path == path));
            database.EndCapture(path, call, "测试联系人", true, now, path == Audio ? new[] { TimeSpan.FromMilliseconds(120) } : null);
        }
        var result = database.Scan(Folder, []);
        Assert.HasCount(2, result);
        Assert.IsTrue(result.All(f => f.RecordingId == call && f.Contact == "测试联系人" && f.SplitChannels == true && f.Created == now));
        Assert.AreNotEqual(result[0].MediaId, result[1].MediaId);
        Assert.IsEmpty(result.Single(f => f.Path == second).Bookmarks);
        Assert.AreEqual(TimeSpan.FromMilliseconds(120), result.Single(f => f.Path == Audio).Bookmarks.Single());
    }

    [TestMethod]
    public void ReplacementDoesNotInheritOldPrivateHistory()
    {
        Wave(Audio);
        var db = new LibraryDatabase(Data);
        var first = db.Scan(Folder, []).Single();
        db.SaveHistory(first.MediaId, TimeSpan.FromMilliseconds(330), new[] { TimeSpan.Zero });
        Wave(Audio, 2);
        var result = db.Scan(Folder, []);
        Assert.AreEqual(first.MediaId, result.Single(f => f.Missing).MediaId);
        var next = result.Single(f => !f.Missing);
        Assert.AreNotEqual(first.RecordingId, next.RecordingId);
        Assert.IsEmpty(next.Bookmarks);
        Assert.AreEqual(TimeSpan.Zero, next.Resume);
    }
}
