using CallJot.Audio;
using CallJot.Recording;
using CallJot.Recovery;
using CallJot.Settings;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class SegmentPolicyTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private string FileName(string name) => Path.Combine(folder.FullName, name + ".wav");
    [TestCleanup] public void Cleanup() => folder.Delete(true);

    [TestMethod]
    public void PcmLimitUsesFirstBoundaryEvenForCompressedOutput()
    {
        var options = new RecordingOptions { Audio = AudioFormat.Mp3, SampleRate = 44100 };
        Assert.AreEqual(0L, SegmentPolicy.AudioFrames(options));
        var limited = options with { SegmentMiB = 100 };
        var frames = SegmentPolicy.AudioFrames(limited);
        using var bytes = new MemoryStream();
        using (var writer = new PcmOutput(bytes)) writer.Write([1, -1], 2);
        long length = bytes.ToArray().Length - 4 + frames * 4;
        Assert.IsTrue(length <= 100L * 1024 * 1024 && length + 4 > 100L * 1024 * 1024);
        Assert.AreEqual(5 * 60 * 48000L, SegmentPolicy.AudioFrames(limited with { SegmentMinutes = 5 }));
        Assert.AreEqual(frames, SegmentPolicy.AudioFrames(limited with { SegmentMinutes = 15 }));
    }

    [TestMethod]
    public void VideoBudgetsBufferedDataAndRespectsShorterTimeLimit()
    {
        var options = new RecordingOptions { Height = 1080, FrameRate = 30, Quality = VideoQuality.Original };
        var recovery = TimeSpan.FromMinutes(2);
        Assert.AreEqual(recovery, SegmentPolicy.VideoInterval(options, recovery));
        var bySize = SegmentPolicy.VideoInterval(options with { SegmentMiB = 100, SegmentMinutes = 5 }, recovery);
        Assert.IsTrue(bySize > TimeSpan.Zero && bySize.TotalSeconds * options.VideoBitrate / 8 < 100 * 1024 * 1024);
        var small = options with { Height = 360, SegmentMinutes = 5, SegmentMiB = 1000 };
        Assert.AreEqual(TimeSpan.FromMinutes(5), SegmentPolicy.VideoInterval(small, recovery));
    }

    [TestMethod]
    public void MidPacketCutsPreserveEverySampleAndNeverOpenAnEmptyTail()
    {
        var files = new List<string> { FileName("first") };
        var lengths = new List<long>();
        var cuts = new PcmSegments(3, frames =>
        {
            using var closed = new WaveFileReader(files[^1]);
            Assert.AreEqual(frames * 4, closed.Length);
            lengths.Add(frames);
            string path = FileName(files.Count.ToString());
            File.Create(path).Dispose();
            files.Add(path);
            return path;
        });
        float[] packet = [.5f, -.5f, 1, 0, -1, .3f, .01f, .02f, .03f, .04f, .05f, .06f, .07f, .08f, .09f, .1f];
        using (var reference = new PcmOutput(File.Create(FileName("reference"))))
        {
            reference.Write([.8f, -.8f], 2);
            reference.Write([.. packet], packet.Length);
        }
        using (var output = new PcmOutput(File.Create(files[0]), segments: cuts))
        {
            output.Write([.8f, -.8f], 2);
            output.Write(packet, packet.Length);
        }
        CollectionAssert.AreEqual(new long[] { 3, 3 }, lengths);
        SegmentedSession.JoinWaves(files, FileName("joined"), 9);
        CollectionAssert.AreEqual(File.ReadAllBytes(FileName("reference")), File.ReadAllBytes(FileName("joined")));
    }

    [TestMethod]
    public void FailedRotationLeavesTheLastCompleteWavePlayable()
    {
        string path = FileName("first");
        using (var output = new PcmOutput(File.Create(path), segments: new(1, _ => throw new IOException("磁盘空间不足"))))
        {
            output.Write([1, -1], 2);
            var error = Assert.ThrowsExactly<IOException>(() => output.Write([0, 0], 2));
            Assert.AreEqual("磁盘空间不足", error.Message);
        }
        using var reader = new WaveFileReader(path);
        Assert.AreEqual(4L, reader.Length);
    }

    [TestMethod]
    public void IncompatibleSegmentsAndOccupiedDestinationPreserveAllOriginals()
    {
        var first = FileName("a");
        var second = FileName("b");
        using (var output = new PcmOutput(File.Create(first))) output.Write([1, -1], 2);
        using (var other = new WaveFileWriter(second, new WaveFormat(44100, 16, 2))) other.WriteSamples([1f, 1f], 0, 2);
        var a = File.ReadAllBytes(first);
        var b = File.ReadAllBytes(second);
        var error = Assert.ThrowsExactly<InvalidDataException>(() => SegmentedSession.JoinWaves(new[] { first, second }, FileName("joined")));
        Assert.Contains("格式不兼容", error.Message);
        Assert.IsFalse(File.Exists(FileName("joined")));
        Assert.ThrowsExactly<IOException>(() => SegmentedSession.JoinWaves(new[] { first, second }, first));
        CollectionAssert.AreEqual(a, File.ReadAllBytes(first));
        CollectionAssert.AreEqual(b, File.ReadAllBytes(second));
    }

    [TestMethod]
    public void FrameAlignedTruncationCannotBePublishedAsSuccess()
    {
        string source = FileName("cut");
        using (var writer = new PcmOutput(File.Create(source))) writer.Write([1, -1, .5f, -.5f], 4);
        using (var file = File.OpenWrite(source)) file.SetLength(file.Length - 4);
        var damaged = File.ReadAllBytes(source);
        Assert.ThrowsExactly<InvalidDataException>(() => SegmentedSession.JoinWaves(new[] { source }, FileName("joined")));
        Assert.IsFalse(File.Exists(FileName("joined")));
        CollectionAssert.AreEqual(damaged, File.ReadAllBytes(source));
    }

    private sealed class Input(WaveFormat format) : ICapture
    {
        public WaveFormat Format => format;
        private Action<Exception?>? stopped;
        public void Start(Action<ReadOnlySpan<byte>> packet, Action<Exception?> complete)
        {
            stopped = complete;
            packet(new byte[3840]);
        }
        public void Stop() => stopped?.Invoke(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task PauseAndResumeKeepSwitchedMutedMicrophoneAndActualMediaTime()
    {
        var options = new RecordingOptions { SegmentMinutes = 5, SegmentMiB = 100 };
        var devices = new List<string?>();
        var destination = FileName("result");
        File.Create(destination).Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var session = new SegmentedSession(() => new CallAudioSession((pid, device, format) =>
        {
            if (pid == null) devices.Add(device);
            return Task.FromResult<ICapture>(new Input(format));
        }), options, false);
        using var data = new SemaphoreSlim(0);
        session.Levels += (_, _) => data.Release();
        await session.StartAsync(42, "initial", destination, timeout.Token);
        session.Mute(true);
        await session.SwitchAsync("replacement");
        await data.WaitAsync(timeout.Token);
        await session.PauseAsync();
        var first = session.Recorded;
        Assert.IsGreaterThan(TimeSpan.Zero, first);
        while (data.Wait(0)) { }
        await session.ResumeAsync();
        Assert.IsTrue(session.Audio!.Muted);
        CollectionAssert.AreEqual(new[] { "initial", "replacement", "replacement" }, devices);
        await data.WaitAsync(timeout.Token);
        await session.StopAsync();
        Assert.HasCount(2, session.Durations);
        Assert.AreEqual(first, session.Durations[0]);
        using var reader = new WaveFileReader(destination);
        Assert.AreEqual(TimeSpan.FromTicks(reader.Length / 4 * TimeSpan.TicksPerSecond / 48000), session.Recorded);
        Assert.AreEqual(session.Recorded, first + session.Durations[1]);
        Assert.IsEmpty(RecoveryService.Scan(folder.FullName));
    }
}
