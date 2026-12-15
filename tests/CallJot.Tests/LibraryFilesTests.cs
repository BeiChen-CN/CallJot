using CallJot.Storage;
using Microsoft.Data.Sqlite;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class LibraryFilesTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Data => Path.Combine(root.FullName, "data");
    private string Folder => Path.Combine(root.FullName, "录音");
    private string Other => Path.Combine(root.FullName, "其他");
    private const string Marker = ".interrupted";
    private static readonly TimeSpan Resume = TimeSpan.FromTicks(123456);
    private static readonly TimeSpan[] Marks = [TimeSpan.Zero, TimeSpan.FromMilliseconds(50)];

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    private RecordingFile Sample(LibraryDatabase library)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, "通话.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(8000, 16, 1)))
            writer.Write(new byte[1600], 0, 1600);
        File.WriteAllText(path + Marker, "marker");
        var file = library.Scan(Folder, []).Single();
        library.SaveHistory(file.MediaId, Resume, Marks);
        library.SaveText(file.RecordingId, "原文", "摘要");
        return file;
    }

    private static void AssertRetained(RecordingFile original, RecordingFile current, string path)
    {
        Assert.AreEqual(original.RecordingId, current.RecordingId);
        Assert.AreEqual(original.MediaId, current.MediaId);
        Assert.AreEqual(path, current.Path);
        Assert.AreEqual(original.Length, current.Length);
        Assert.AreEqual(Resume, current.Resume);
        CollectionAssert.AreEqual(Marks, current.Bookmarks);
        Assert.AreEqual("原文", current.Text);
        Assert.AreEqual("摘要", current.Summary);
        Assert.AreEqual("中断", current.Status);
        Assert.IsFalse(current.Missing);
        Assert.AreEqual(original.Bytes, new FileInfo(path).Length);
        Assert.AreEqual("marker", File.ReadAllText(path + Marker));
    }

    [TestMethod]
    public void RenameMoveRecycleAndRestoreRetainHistoryAcrossScansAndRestarts()
    {
        var library = new LibraryDatabase(Data);
        var original = Sample(library);
        library.Rename(original, "会议.wav");
        var renamed = library.Scan(Folder, []).Single();
        AssertRetained(original, renamed, Path.Combine(Folder, "会议.wav"));
        Assert.IsFalse(File.Exists(original.Path));
        Assert.IsFalse(File.Exists(original.Path + Marker));

        library.Move(renamed, Other);
        var moved = new LibraryDatabase(Data).Scan(Folder, []).Single();
        AssertRetained(original, moved, Path.Combine(Other, renamed.Name));
        Assert.IsFalse(File.Exists(renamed.Path));
        library.Recycle(moved);
        Assert.IsEmpty(library.Scan(Other, []));
        var trashed = library.Query(true).Single();
        Assert.AreEqual(moved.Path, trashed.OriginalPath);
        AssertRetained(original, trashed, trashed.Path);
        Directory.Delete(Other);
        new LibraryDatabase(Data).RestoreFile(trashed);
        Assert.IsEmpty(library.Query(true));
        AssertRetained(original, library.Scan(Other, []).Single(), moved.Path);
        Assert.IsFalse(File.Exists(trashed.Path + Marker));
    }

    [TestMethod]
    public void RestoreConflictsLeaveBothRecordingsAndAllowAnAlternateName()
    {
        var library = new LibraryDatabase(Data);
        var original = Sample(library);
        library.Recycle(original);
        var trashed = library.Query(true).Single();
        File.WriteAllText(original.Path, "replacement");
        File.WriteAllText(original.Path + Marker, "unrelated");
        Assert.Throws<IOException>(() => library.RestoreFile(trashed));
        AssertRetained(original, library.Query(true).Single(), trashed.Path);
        library.RestoreFile(trashed, "副本.wav");
        AssertRetained(original, library.Query().Single(), Path.Combine(Folder, "副本.wav"));
        Assert.AreEqual("replacement", File.ReadAllText(original.Path));
        Assert.AreEqual("unrelated", File.ReadAllText(original.Path + Marker));
    }

    [TestMethod]
    public void RenameRejectsUnsafeNamesAndOrphanMarkerConflicts()
    {
        var library = new LibraryDatabase(Data);
        var file = Sample(library);
        foreach (string name in new[] { "..\\other.wav", "NUL.wav", "changed.mp4", "no-extension" })
            Assert.Throws<ArgumentException>(() => library.Rename(file, name));
        var marker = Path.Combine(Folder, "occupied.wav" + Marker);
        File.WriteAllText(marker, "other");
        Assert.Throws<IOException>(() => library.Rename(file, "occupied.wav"));
        Assert.AreEqual("other", File.ReadAllText(marker));
        AssertRetained(file, library.Query().Single(), file.Path);
    }

    [TestMethod]
    public void RelinkMovesAnOrphanMarkerAndRetainsHistoryDespiteChangedTimestamp()
    {
        var library = new LibraryDatabase(Data);
        var original = Sample(library);
        var external = Path.Combine(Directory.CreateDirectory(Other).FullName, "外部移动.wav");
        File.Move(original.Path, external);
        File.SetLastWriteTimeUtc(external, new DateTime(2024, 7, 1, 0, 0, 0, DateTimeKind.Utc));
        var missing = library.Scan(Folder, []).Single();
        Assert.IsTrue(missing.Missing);
        Assert.Throws<IOException>(() => library.Relink(original, external));
        var wrong = Path.Combine(root.FullName, "wrong.wav");
        File.WriteAllText(wrong, "wrong size");
        Assert.Throws<IOException>(() => library.Relink(missing, wrong));
        library.Relink(missing, external);
        AssertRetained(original, new LibraryDatabase(Data).Scan(Other, []).Single(), external);
        Assert.IsFalse(File.Exists(original.Path + Marker));
    }

    [TestMethod]
    public void RelinkCannotClaimAnIndexedFileOrStealAReplacementsMarker()
    {
        var library = new LibraryDatabase(Data);
        var original = Sample(library);
        var external = Path.Combine(root.FullName, "external.wav");
        File.Move(original.Path, external);
        File.WriteAllText(original.Path, "replacement");
        File.WriteAllText(original.Path + Marker, "replacement marker");
        var indexed = Path.Combine(Folder, "other.wav");
        File.Copy(external, indexed);
        var missing = library.Scan(Folder, []).Single(f => f.MediaId == original.MediaId);
        Assert.Throws<IOException>(() => library.Relink(missing, indexed));
        library.Relink(missing, external);
        Assert.AreEqual(external, library.Query().Single(f => f.MediaId == original.MediaId).Path);
        Assert.AreEqual("replacement marker", File.ReadAllText(original.Path + Marker));
        Assert.IsFalse(File.Exists(external + Marker));
    }

    [TestMethod]
    public void InProgressCaptureCannotBeRelinkedOverOrMoved()
    {
        var library = new LibraryDatabase(Data);
        var file = Sample(library);
        library.BeginCapture(file.Path);
        Assert.Throws<IOException>(() => library.Recycle(file));
        AssertRetained(file, library.Query().Single(), file.Path);

        var other = new LibraryDatabase(Data);
        string active = Path.Combine(root.FullName, "active.wav");
        File.Move(file.Path, active);
        other.BeginCapture(active);
        var missing = other.Scan(Folder, []).Single();
        Assert.Throws<IOException>(() => other.Relink(missing, active));
        Assert.IsTrue(other.Query().Single().Missing);
        Assert.IsTrue(File.Exists(active));
        Assert.AreEqual("marker", File.ReadAllText(file.Path + Marker));
    }

    [TestMethod]
    public void StaleSnapshotsAndReplacedContentCannotBeMovedOrPurged()
    {
        var library = new LibraryDatabase(Data);
        var original = Sample(library);
        Assert.Throws<IOException>(() => library.Purge(original));
        library.Recycle(original);
        var trashed = library.Query(true).Single();
        File.Copy(trashed.Path, original.Path);
        Assert.Throws<IOException>(() => library.Rename(original, "old.wav"));
        File.WriteAllText(trashed.Path, "different content");
        Assert.Throws<IOException>(() => library.Purge(trashed));
        Assert.Throws<IOException>(() => library.RestoreFile(trashed, "old.wav"));
        Assert.AreEqual("different content", File.ReadAllText(trashed.Path));
        Assert.IsTrue(File.Exists(original.Path));
        Assert.AreEqual(original.MediaId, library.Query(true).Single().MediaId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LockedMediaOrMarkerAllowsRetryForMoveAndPurge(bool lockMarker)
    {
        var library = new LibraryDatabase(Data);
        var file = Sample(library);
        string suffix = lockMarker ? Marker : "";
        using (File.Open(file.Path + suffix, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => library.Recycle(file));
        AssertRetained(file, library.Query().Single(), file.Path);
        library.Recycle(file);
        var trashed = library.Query(true).Single();
        using (File.Open(trashed.Path + suffix, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => library.Purge(trashed));
        AssertRetained(file, library.Query(true).Single(), trashed.Path);
        library.Purge(trashed);
        Assert.IsEmpty(library.Query(true));
        Assert.IsFalse(File.Exists(trashed.Path));
        Assert.IsFalse(File.Exists(trashed.Path + Marker));
        Assert.Throws<IOException>(() => library.LoadHistory(file.MediaId));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CommitFailureRestoresBothFilesAndHistory(bool purge)
    {
        var library = new LibraryDatabase(Data);
        var file = Sample(library);
        if (purge) library.Recycle(file);
        var current = library.Query(purge).Single();
        using (var db = library.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = $"""
                CREATE TABLE reject(id TEXT REFERENCES recordings(id) DEFERRABLE INITIALLY DEFERRED);
                CREATE TRIGGER reject_commit AFTER {(purge ? "DELETE" : "UPDATE")} ON media
                BEGIN INSERT INTO reject VALUES('nonexistent'); END;
                """;
            command.ExecuteNonQuery();
        }
        if (purge) Assert.Throws<SqliteException>(() => library.Purge(current));
        else Assert.Throws<SqliteException>(() => library.Move(current, Other));
        AssertRetained(file, new LibraryDatabase(Data).Query(purge).Single(), current.Path);
        Assert.IsFalse(File.Exists(Path.Combine(Other, file.Name)));
    }

    [TestMethod]
    public void PurgeKeepsSharedRecordingUntilTheLastMediaIsRemoved()
    {
        var library = new LibraryDatabase(Data);
        var file = Sample(library);
        var second = Path.Combine(Folder, "another.wav");
        File.Copy(file.Path, second);
        lock (library.Gate)
            library.Import(RecordingStore.Read(new FileInfo(second)) with { RecordingId = file.RecordingId });
        library.Recycle(file);
        library.Purge(library.Query(true).Single());
        var remaining = library.Query().Single();
        Assert.AreEqual(second, remaining.Path);
        Assert.AreEqual("原文", remaining.Text);
        library.Recycle(remaining);
        library.Purge(library.Query(true).Single());
        using var db = library.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM recordings) + (SELECT COUNT(*) FROM bookmarks) + (SELECT COUNT(*) FROM segments)";
        Assert.AreEqual(0L, (long)command.ExecuteScalar()!);
    }
}
