using CallJot.Storage;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class MediaImportTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    [TestCleanup] public void Cleanup() => root.Delete(true);
    private string Wave(string name, float level)
    {
        var path = Path.Combine(root.FullName, name + ".wav");
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        writer.WriteSamples(Enumerable.Repeat(level, 16000).ToArray(), 0, 16000);
        return path;
    }
    [TestMethod]
    public void RetentionRequiresPreviewAndRechecksProtectionWhenRecordingChanges()
    {
        var db = new LibraryDatabase(root.FullName);
        var now = DateTimeOffset.UtcNow;
        string path = Wave("owned", .1f);
        db.EndCapture(path, Guid.NewGuid(), null, false, now.AddDays(-31), null);
        var file = db.Query().Single();
        Assert.IsEmpty(db.PreviewRetention(0, now));
        Assert.IsNull(db.PreviewRetention(30, now).Single().Reason);
        db.SetProtection(file, true);
        Assert.ThrowsExactly<IOException>(() => db.RetainRecycle(file, 30, now));
        Assert.ThrowsExactly<IOException>(() => db.Recycle(file));
        db.SetProtection(file, false);
        db.SetLabels(file, new("", "", true, false));
        Assert.ThrowsExactly<IOException>(() => db.RetainRecycle(file, 30, now));
        db.SetLabels(file, new("", "", false, false));
        Assert.AreEqual(file.Bytes, db.Space().Audio);
        db.RetainRecycle(file, 30, now);
        Assert.AreEqual(file.Bytes, db.Space().Trash);
        db.RestoreFile(db.Query(true).Single());
        Assert.IsTrue(File.Exists(path));
    }

    [TestMethod]
    public async Task ReferenceKeepsExternalFileAndRelinkChecksFullContents()
    {
        var db = new LibraryDatabase(root.FullName);
        string original = Wave("original", .1f);
        var imported = await db.ImportMediaAsync(original, null, _ => Task.FromResult(false), default);
        Assert.IsNotNull(imported);
        var file = db.Query().Single();
        Assert.IsTrue(file.Referenced);
        Assert.ThrowsExactly<IOException>(() => db.Recycle(file));
        string moved = Path.Combine(root.FullName, "moved.wav");
        File.Move(original, moved);
        var missing = db.Scan(Path.Combine(root.FullName, "managed"), []).Single();
        Assert.IsTrue(missing.Missing);
        string other = Wave("same-size", .25f);
        Assert.ThrowsExactly<IOException>(() => db.Relink(missing, other));
        db.Relink(missing, moved);
        Assert.AreEqual(file.MediaId, db.Query().Single().MediaId);
        Assert.IsTrue(File.Exists(moved));
    }
    [TestMethod]
    public async Task CopyDoesNotOverwriteAndDuplicateRequiresApproval()
    {
        var db = new LibraryDatabase(root.FullName);
        string source = Wave("input", .1f), folder = Path.Combine(root.FullName, "managed");
        var copy = await db.ImportMediaAsync(source, folder, _ => Task.FromResult(false), default);
        Assert.IsNotNull(copy);
        Assert.IsFalse(copy.Referenced);
        CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(copy.Path));
        Assert.IsNull(await db.ImportMediaAsync(source, null, _ => Task.FromResult(false), default));
        Assert.HasCount(1, db.Query());
        var duplicate = await db.ImportMediaAsync(source, null, _ => Task.FromResult(true), default);
        Assert.IsNotNull(duplicate);
        Assert.AreNotEqual(copy.MediaId, duplicate.MediaId);
        Assert.AreEqual(await db.FingerprintAsync(copy, default), await db.FingerprintAsync(duplicate, default));
        File.AppendAllText(source, "modified");
        await Assert.ThrowsExactlyAsync<IOException>(() => db.FingerprintAsync(duplicate, default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => db.ImportMediaAsync(source, folder, _ => Task.FromResult(true), new(true)));
        Assert.HasCount(2, db.Query());
    }
}
