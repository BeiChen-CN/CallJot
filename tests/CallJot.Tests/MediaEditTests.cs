using CallJot.Settings;
using CallJot.Storage;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class MediaEditTests
{
    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory();
    [TestCleanup] public void Cleanup() => home.Delete(true);
    private RecordingFile Create(string name, short level)
    {
        string path = Path.Combine(home.FullName, name + ".wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(48000, 16, 2)))
            writer.WriteSamples(Enumerable.Repeat(level, 96000).ToArray(), 0, 96000);
        return RecordingStore.Read(new FileInfo(path));
    }

    [TestMethod]
    public async Task TrimsAndJoinsOrderedSourcesWithoutChangingInputs()
    {
        var a = Create("a", 5000);
        var b = Create("b", -7000);
        MediaSlice[] slices = [new(b, TimeSpan.Zero, TimeSpan.FromSeconds(.5)), new(a, TimeSpan.FromSeconds(.25), TimeSpan.FromSeconds(1))];
        string destination = Path.Combine(home.FullName, "out.wav");
        await MediaEdit.RenderAsync(slices, new(), destination, default);
        using var output = new WaveFileReader(destination);
        Assert.AreEqual(1250d, output.TotalTime.TotalMilliseconds, .1d);
        byte[] frame = new byte[4];
        output.ReadExactly(frame);
        Assert.AreEqual(-7000d, BitConverter.ToInt16(frame), 1);
        output.Position = 24000 * 4;
        output.ReadExactly(frame);
        Assert.AreEqual(5000d, BitConverter.ToInt16(frame), 1);
        await Assert.ThrowsExactlyAsync<IOException>(() => MediaEdit.RenderAsync(slices, new(), a.Path, default));
        Assert.AreEqual(a.Bytes, new FileInfo(a.Path).Length);
        string converted = Path.ChangeExtension(destination, ".opus");
        await MediaEdit.RenderAsync(slices, new() { Audio = AudioFormat.Opus }, converted, default);
        Assert.AreEqual(1250d, RecordingStore.Read(new FileInfo(converted)).Length!.Value.TotalMilliseconds, .1d);
        await Assert.ThrowsAsync<OperationCanceledException>(() => MediaEdit.RenderAsync(slices, new(), converted, new(true)));
    }

    [TestMethod]
    public void CompressionKeepsIdentityHistoryAndOriginalAndRechecksProtection()
    {
        var db = new LibraryDatabase(home.FullName);
        var original = Create("original", 1800);
        byte[] pcm = File.ReadAllBytes(original.Path);
        var date = DateTimeOffset.UtcNow;
        db.EndCapture(original.Path, original.RecordingId, "测试", true, date.AddDays(-100), new[] { TimeSpan.FromMilliseconds(450) });
        var file = db.Query().Single();
        Assert.IsFalse(db.Compress(file, 0, date, default));
        Assert.IsFalse(db.Compress(file, 180, date, default));
        Assert.IsFalse(LibraryDatabase.CanCompress(file with { Favorite = true }, 30, date));
        Assert.IsFalse(LibraryDatabase.CanCompress(file with { Pinned = true }, 30, date));
        db.SetProtection(file, true);
        Assert.IsFalse(db.Compress(file, 90, date, default));
        db.SetProtection(file, false);
        Assert.IsTrue(db.Compress(file, 90, date, default));
        var compressed = db.Query().Single();
        Assert.AreEqual(file.MediaId, compressed.MediaId);
        Assert.AreEqual(file.RecordingId, compressed.RecordingId);
        Assert.AreEqual("FLAC", compressed.Format);
        Assert.IsLessThan(file.Bytes, compressed.Bytes);
        Assert.AreEqual(TimeSpan.FromMilliseconds(450), compressed.Bookmarks.Single());
        var kept = db.Query(true).Single();
        CollectionAssert.AreEqual(pcm, File.ReadAllBytes(kept.Path));
        db.RestoreFile(kept);
        CollectionAssert.AreEqual(pcm, File.ReadAllBytes(original.Path));
        Assert.HasCount(2, db.Query());
    }
}
