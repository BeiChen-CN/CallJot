using CallJot.Settings;
using CallJot.Storage;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class MediaWatchTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Folder => Path.Combine(root.FullName, "inbox");
    private AppSettings Settings => new()
    {
        WatchFolder = Folder,
        OutputDirectory = Path.Combine(root.FullName, "recordings"),
        Vault = new() { Enabled = true, Folder = Path.Combine(root.FullName, "notes") }
    };

    [TestInitialize] public void CreateInbox() => Directory.CreateDirectory(Folder);
    [TestCleanup] public void Cleanup() => root.Delete(true);

    private string Wave(string name, float sample)
    {
        var file = Path.Combine(Folder, name);
        using var output = new WaveFileWriter(file, new WaveFormat(16000, 16, 1));
        output.WriteSamples(Enumerable.Repeat(sample, 1600).ToArray(), 0, 1600);
        return file;
    }

    [TestMethod]
    public void GrantRejectsNetworkRelativeAndManagedFoldersEvenWithTrailingSeparators()
    {
        var settings = Settings;
        foreach (var path in new[] { "", "inbox", @"\\server\share\inbox", settings.OutputDirectory, settings.Vault.Folder,
                     Path.Combine(settings.OutputDirectory, "sub"), Path.Combine(Folder, ".calljot", "preview") })
        {
            if (Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)) Directory.CreateDirectory(path);
            Assert.ThrowsExactly<IOException>(() => MediaWatch.CheckFolder(path, settings));
        }
        Assert.AreEqual(Folder, MediaWatch.CheckFolder(Folder + Path.DirectorySeparatorChar, settings));
        var changed = settings with { OutputDirectory = Folder + Path.DirectorySeparatorChar };
        Assert.ThrowsExactly<IOException>(() => MediaWatch.CheckFolder(Folder, changed));
        var db = new LibraryDatabase(root.FullName);
        var watch = new MediaWatch(db, settings);
        var contactOutput = settings with { Contacts = [new() { Name = "测试", Folder = Folder }] };
        Assert.IsFalse(watch.Matches(db, contactOutput));
        Assert.ThrowsExactly<IOException>(() => MediaWatch.CheckFolder(Folder, contactOutput));
    }

    [TestMethod]
    public async Task OnlyReferencesTopLevelMediaOnceAcrossScansAndRestarts()
    {
        var db = new LibraryDatabase(root.FullName);
        var watch = new MediaWatch(db, Settings);
        string input = Wave("外部录制.WAV", .1f);
        byte[] original = File.ReadAllBytes(input);
        var nested = Directory.CreateDirectory(Path.Combine(Folder, "child"));
        foreach (string ignored in new[] { Path.Combine(nested.Name, "nested.wav"), "~pending.wav", ".hidden.wav", "call.part.wav",
                     "call.tmp.wav", "声笺.AI.wav", "CallJot-export.wav", "片段-20261201-010203.wav", "image.dat" })
            Wave(ignored, .2f);
        var interrupted = Wave("incomplete.wav", .3f);
        File.WriteAllText(interrupted + ".interrupted", "");
        await watch.ScanAsync(TimeSpan.Zero, default);
        await watch.ScanAsync(MediaWatch.Interval, default);
        var file = db.Query().Single();
        Assert.AreEqual(input, file.Path);
        Assert.IsTrue(file.Referenced);
        Assert.IsTrue(file.Playable);

        File.Copy(input, Path.Combine(Folder, "renamed.wav"));
        Wave("外部录制-100-200.wav", .4f);
        watch = new MediaWatch(db, Settings);
        await watch.ScanAsync(TimeSpan.Zero, default);
        await watch.ScanAsync(MediaWatch.Interval, default);
        await watch.ScanAsync(MediaWatch.Interval * 2, default);
        Assert.AreEqual(file.MediaId, db.Query().Single().MediaId);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(input));
        Assert.IsTrue(File.Exists(Path.Combine(Folder, "renamed.wav")));
        Assert.IsFalse(Directory.Exists(Settings.OutputDirectory));
    }

    [TestMethod]
    public async Task DedupDoesNotOpenAnUnhashedLibraryFileOutsideTheGrant()
    {
        var db = new LibraryDatabase(root.FullName);
        Directory.CreateDirectory(Settings.OutputDirectory);
        string other = Path.Combine(Settings.OutputDirectory, "existing.wav");
        File.Move(Wave("outside.wav", .1f), other);
        db.Scan(Settings.OutputDirectory, []);
        string input = Wave("incoming.wav", .2f);
        using var locked = File.Open(other, FileMode.Open, FileAccess.Read, FileShare.None);
        var watch = new MediaWatch(db, Settings);
        await watch.ScanAsync(TimeSpan.Zero, default);
        await watch.ScanAsync(MediaWatch.Interval, default);
        Assert.AreEqual(input, db.Query().Single(f => f.Referenced).Path);
    }

    [TestMethod]
    public async Task WaitsForQuietLengthTimestampAndExclusiveAccess()
    {
        var db = new LibraryDatabase(root.FullName);
        var watch = new MediaWatch(db, Settings);
        string file = Wave("growing.wav", .1f);
        var interval = MediaWatch.Interval;
        await watch.ScanAsync(TimeSpan.Zero, default);
        using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            await watch.ScanAsync(interval, default);
            Assert.IsEmpty(db.Query());
        }
        DateTime written = File.GetLastWriteTimeUtc(file);
        File.SetLastWriteTimeUtc(file, written.AddMinutes(-1));
        await watch.ScanAsync(interval * 2, default);
        await watch.ScanAsync(interval * 2 + TimeSpan.FromMilliseconds(1), default);
        Assert.IsEmpty(db.Query());
        using (var writer = new WaveFileWriter(file, new WaveFormat(16000, 16, 1)))
            writer.WriteSamples(new float[3200], 0, 3200);
        File.SetLastWriteTimeUtc(file, written.AddMinutes(-1));
        await watch.ScanAsync(interval * 3, default);
        Assert.IsEmpty(db.Query());
        await watch.ScanAsync(interval * 4, default);
        Assert.AreEqual(TimeSpan.FromMilliseconds(200), db.Query().Single().Length);
    }

    [TestMethod]
    public async Task RejectsTruncatedAndCorruptFilesButReconsidersRepairedContent()
    {
        var db = new LibraryDatabase(root.FullName);
        var watch = new MediaWatch(db, Settings);
        string path = Wave("unfinished.wav", .1f);
        using (var stream = File.OpenWrite(path)) stream.SetLength(stream.Length - 100);
        File.WriteAllText(Path.Combine(Folder, "bad.wav"), "invalid audio");
        await watch.ScanAsync(TimeSpan.Zero, default);
        var result = await watch.ScanAsync(MediaWatch.Interval, default);
        Assert.AreEqual(2, result.Invalid);
        Assert.IsEmpty(db.Query());
        Wave("unfinished.wav", .2f);
        await watch.ScanAsync(MediaWatch.Interval * 2, default);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => watch.ScanAsync(MediaWatch.Interval * 3, stopped.Token));
        Assert.IsEmpty(db.Query());
        await watch.ScanAsync(MediaWatch.Interval * 3, default);
        Assert.AreEqual(path, db.Query().Single().Path);
    }
}
