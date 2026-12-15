using CallJot.Recovery;
using CallJot.Settings;
using CallJot.Video;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class RecoveryTests
{
    private readonly DirectoryInfo output = Directory.CreateTempSubdirectory();
    private string Destination => Path.Combine(output.FullName, "副本");
    private static RecoveryLog Log => new("测试.wav", new(), false, DateTimeOffset.UnixEpoch, 0, 0, false, false, []);
    [TestCleanup] public void Cleanup() => output.Delete(true);

    private string Session(RecoveryLog log, string? id = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(output.FullName, ".calljot", id ?? Guid.NewGuid().ToString("N")));
        File.Create(Path.Combine(folder.FullName, "owner.lock")).Dispose();
        log.Save(folder.FullName);
        return folder.FullName;
    }

    private static void Interrupted(string path, byte[] samples, ushort encoding = 1, int rate = 48000, ushort align = 4)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(0);
        writer.Write("WAVEJUNK"u8);
        writer.Write(3);
        writer.Write(0); // three bytes plus alignment padding
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write(encoding);
        writer.Write((ushort)2);
        writer.Write(rate);
        writer.Write(rate * align);
        writer.Write(align);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(0);
        writer.Write(samples);
    }

    [TestMethod]
    public async Task ScannerAndStaleSelectionRespectExclusiveOwnershipAndJournalState()
    {
        string folder = Session(Log);
        Interrupted(Path.Combine(folder, "000001.wav"), [1, 2, 3, 4]);
        var item = RecoveryService.Scan(output.FullName).Single();
        Interrupted(Path.Combine(output.FullName, "000001.wav"), [1, 2, 3, 4]);
        Interrupted(Path.Combine(Session(Log, "foreign"), "000001.wav"), [1, 2, 3, 4]);
        Interrupted(Path.Combine(Session(Log with { Saved = true }), "000001.wav"), [1, 2, 3, 4]);
        Interrupted(Path.Combine(Session(Log), "000002.wav"), [1, 2, 3, 4]);
        string missing = Session(Log);
        File.Delete(Path.Combine(missing, "owner.lock"));
        Interrupted(Path.Combine(missing, "000001.wav"), [1, 2, 3, 4]);
        string corrupt = Session(Log);
        File.WriteAllText(Path.Combine(corrupt, RecoveryLog.FileName), "{");
        Interrupted(Path.Combine(corrupt, "000001.wav"), [1, 2, 3, 4]);
        using (File.Open(Path.Combine(folder, "owner.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.IsEmpty(RecoveryService.Scan(output.FullName));
            await Assert.ThrowsAsync<IOException>(() => RecoveryService.RecoverAsync(item, Destination));
        }
        (Log with { Saved = true }).Save(folder);
        Assert.IsEmpty(RecoveryService.Scan(output.FullName));
        await Assert.ThrowsAsync<IOException>(() => RecoveryService.RecoverAsync(item, Destination));
        Assert.IsFalse(File.Exists(Path.Combine(missing, "owner.lock")));
    }

    [TestMethod]
    public async Task RepairsStaleLengthsAndPartialFramesWithoutMutatingSourcesOrDuplicatingFinalCopy()
    {
        string folder = Session(Log with { Completed = 1, RecordedTicks = TimeSpan.TicksPerSecond });
        string first = Path.Combine(folder, "000001.wav"), second = Path.Combine(folder, "000002.wav");
        Interrupted(second, [9, 8, 7, 6, 5, 4, 3]);
        var firstData = new byte[48000 * 4];
        firstData[^1] = 123;
        using (var writer = new WaveFileWriter(first, new WaveFormat(48000, 16, 2))) writer.Write(firstData);
        Interrupted(Path.Combine(folder, "000003.wav"), [1, 2, 3, 4]);
        var original = File.ReadAllBytes(second);
        var item = RecoveryService.Scan(output.FullName).Single();
        var preview = await RecoveryService.PreviewAsync(item, default);
        string scratch = preview.Stream.Name;
        using (preview.Stream) Assert.IsGreaterThan((long)firstData.Length, preview.Stream.Length);
        Assert.IsFalse(File.Exists(scratch));
        Assert.HasCount(1, RecoveryService.Scan(output.FullName));
        Directory.CreateDirectory(Destination);
        string existing = Path.Combine(Destination, "恢复_测试.wav");
        File.WriteAllText(existing, "已有副本");
        string copy = await RecoveryService.RecoverAsync(item, Destination);
        Assert.AreEqual("已有副本", File.ReadAllText(existing));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(second));
        Assert.AreEqual(copy, await RecoveryService.RecoverAsync(item, Destination));
        Assert.IsEmpty(RecoveryService.Scan(output.FullName));
        Assert.HasCount(2, Directory.GetFiles(Destination, "*.wav"));
        using var wave = new WaveFileReader(copy);
        Assert.AreEqual(48000, wave.WaveFormat.SampleRate);
        Assert.AreEqual(2, wave.WaveFormat.Channels);
        Assert.AreEqual(16, wave.WaveFormat.BitsPerSample);
        Assert.AreEqual(1 + 1d / 48000, wave.TotalTime.TotalSeconds, .000001);
        Assert.AreEqual(firstData.Length + 4L, wave.Length);
        wave.Position = firstData.Length - 4;
        byte[] tail = new byte[8];
        wave.ReadExactly(tail);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 123, 9, 8, 7, 6 }, tail);
    }

    [TestMethod]
    [DataRow(3, 48000, 4)]
    [DataRow(1, 44100, 4)]
    [DataRow(1, 48000, 2)]
    public async Task IncompatibleFormatRemainsPendingAndCannotBecomePcm(int encoding, int rate, int block)
    {
        string folder = Session(Log);
        string path = Path.Combine(folder, "000001.wav");
        Interrupted(path, [1, 2, 3, 4], (ushort)encoding, rate, (ushort)block);
        var data = File.ReadAllBytes(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => RecoveryService.RecoverAsync(RecoveryService.Scan(output.FullName).Single(), Destination));
        CollectionAssert.AreEqual(data, File.ReadAllBytes(path));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Destination));
        Assert.HasCount(1, RecoveryService.Scan(output.FullName));
    }

    [TestMethod]
    public async Task MissingRangesAreReportedAndPausedSessionDoesNotIncludeAnUnloggedNextSegment()
    {
        string folder = Session(Log with { Completed = 4, Paused = true });
        Interrupted(Path.Combine(folder, "000004.wav"), [7, 8, 9, 10]);
        Interrupted(Path.Combine(folder, "000003.wav"), [1, 2, 3, 4], 3);
        Interrupted(Path.Combine(folder, "000001.wav"), [1, 2, 3, 4]);
        Interrupted(Path.Combine(folder, "000005.wav"), [5, 6, 7, 8]);
        var item = RecoveryService.Scan(output.FullName).Single();
        string copy = await RecoveryService.RecoverAsync(item, Destination);
        StringAssert.Contains(File.ReadAllText(copy + ".interrupted"), "第 2–3 段");
        using var wave = new WaveFileReader(copy);
        Assert.AreEqual(8L, wave.Length);
        byte[] actual = new byte[8];
        wave.ReadExactly(actual);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 7, 8, 9, 10 }, actual);
    }

    [TestMethod]
    public async Task CancelledOrUnwritableDestinationNeverConsumesTheRecovery()
    {
        string folder = Session(Log);
        string source = Path.Combine(folder, "000001.wav");
        Interrupted(source, [1, 2, 3, 4]);
        var item = RecoveryService.Scan(output.FullName).Single();
        await Assert.ThrowsAsync<OperationCanceledException>(() => RecoveryService.SaveAsync(item, Destination, new(true)));
        string occupied = Path.Combine(output.FullName, "占用");
        File.WriteAllText(occupied, "其他文件");
        await Assert.ThrowsAsync<IOException>(() => RecoveryService.RecoverAsync(item, occupied));
        Assert.AreEqual("其他文件", File.ReadAllText(occupied));
        var retry = RecoveryService.Scan(output.FullName).Single();
        var path = await RecoveryService.RecoverAsync(retry, Destination);
        using var copy = new WaveFileReader(path);
        Assert.AreEqual(4L, copy.Length);
        Assert.IsTrue(File.Exists(source));
    }

    [TestMethod]
    public async Task TruncatedMovieCanStillYieldItsAudioAndPreserveTheVideoForLater()
    {
        string folder = Session(Log with { Name = "测试.mp4", Video = true });
        string path = Path.Combine(folder, "000001.mp4");
        File.WriteAllBytes(path, [0, 1, 2, 3]);
        Interrupted(path + ".unrelated.wav.partial", [7, 8, 9, 10]);
        Interrupted(path + $".{Guid.NewGuid():N}.wav.partial", [1, 2, 3, 4]);
        var items = RecoveryService.Scan(output.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => RecoveryService.RecoverAsync(items.Single(i => i.Video), Destination));
        string audio = await RecoveryService.RecoverAsync(items.Single(i => i.AudioOnly), Destination);
        using var wave = new WaveFileReader(audio);
        Assert.AreEqual(4L, wave.Length);
        Assert.IsTrue(RecoveryService.Scan(output.FullName).Single().Video);
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 3 }, File.ReadAllBytes(path));
    }

    [TestMethod, TestCategory("InteractiveDesktop")]
    public async Task FinalizedVideoSurvivesCorruptTailWithoutReencoding()
    {
        string folder = Session(Log with { Name = "测试.mp4", Video = true, Completed = 1, Options = new() { Height = 360, FrameRate = 15 } });
        string first = Path.Combine(folder, "000001.mp4");
        await VideoDesktopTests.CaptureAsync(first, 15);
        File.WriteAllBytes(Path.Combine(folder, "000002.mp4"), [1, 2]);
        string copy = await RecoveryService.RecoverAsync(RecoveryService.Scan(output.FullName).Single(), Destination);
        CollectionAssert.AreEqual(File.ReadAllBytes(first), File.ReadAllBytes(copy));
        StringAssert.Contains(File.ReadAllText(copy + ".interrupted"), "第 2 段");
        Assert.IsTrue(await MovieTools.ValidateAsync(copy) > TimeSpan.Zero);
    }
}
