using CallJot.Audio;
using CallJot.Devices;
using NAudio.Wave;
using Windows.Devices.Enumeration;

namespace CallJot.Tests;

[TestClass]
public class DeviceTrialTests
{
    private sealed class Source(WaveFormat format) : ICapture
    {
        public WaveFormat Format => format;
        public bool Disposed { get; private set; }
        private Action<ReadOnlySpan<byte>>? packet;
        public void Start(Action<ReadOnlySpan<byte>> packet, Action<Exception?> stopped) => this.packet = packet;
        public void Send() => packet!(Enumerable.Repeat((byte)0x20, 19200).ToArray());
        public void Stop() => packet = null;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [TestMethod]
    public async Task CaptureUsesOwnProcessAndSelectedMicAndReplaysAfterWriterCloses()
    {
        Source? app = null, mic = null;
        var session = new CallAudioSession((pid, id, format) =>
        {
            if (pid.HasValue)
            {
                Assert.AreEqual(Environment.ProcessId, pid.Value);
                return Task.FromResult<ICapture>(app = new Source(format));
            }
            Assert.AreEqual("headset", id);
            return Task.FromResult<ICapture>(mic = new Source(format));
        });
        var audible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Levels += (left, right) => { if (left > 0 && right > 0) audible.TrySetResult(); };
        using var trial = new DeviceTrial();
        await trial.CaptureAsync(session, "headset", async token =>
        {
            app!.Send();
            mic!.Send();
            await audible.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
        }, default);
        Assert.IsTrue(app!.Disposed && mic!.Disposed);
        using var first = trial.OpenReplay();
        byte[] data = new byte[first.Length];
        first.ReadExactly(data);
        Assert.IsTrue(data.Any(b => b != 0));
        using var second = trial.OpenReplay();
        byte[] again = new byte[second.Length];
        second.ReadExactly(again);
        CollectionAssert.AreEqual(data, again);
        trial.Dispose();
        second.Position = 0;
        second.ReadExactly(again);
        Assert.IsFalse(again.Any(b => b != 0));
    }

    [TestMethod]
    public async Task CancellationDuringActivationReleasesLoopbackWithoutStartingMicOrTone()
    {
        using var stop = new CancellationTokenSource();
        using var trial = new DeviceTrial();
        Source? app = null;
        var session = new CallAudioSession((pid, _, format) =>
        {
            Assert.IsNotNull(pid);
            stop.Cancel();
            return Task.FromResult<ICapture>(app = new Source(format));
        });
        await Assert.ThrowsAsync<OperationCanceledException>(() => trial.CaptureAsync(session, null,
            _ => throw new AssertFailedException("已取消，不能播放提示音"), stop.Token));
        Assert.IsTrue(app!.Disposed);
    }

    [TestMethod]
    public void DeniedCaptureIsBlockedButUnavailableExportDoesNotBlockTrial()
    {
        var ok = new DeviceCheck("可用");
        var missing = new DeviceCheck("不可用", false);
        var checks = new DeviceChecks(ok, ok, ok, missing, missing, missing);
        Assert.IsTrue(checks.CanTry);
        foreach (var denied in new[] { DeviceAccessStatus.DeniedBySystem, DeviceAccessStatus.DeniedByUser })
            Assert.IsFalse((checks with { Permission = DeviceChecks.Access(denied) }).CanTry);
        Assert.IsFalse((checks with { Input = missing }).CanTry);
        Assert.IsFalse((checks with { ProcessAudio = missing }).CanTry);
    }

    [TestMethod]
    public void DirectoryCheckLeavesNoProbeOrChangesToExistingFiles()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string existing = Path.Combine(folder.FullName, "existing.wav");
            File.WriteAllText(existing, "原文件");
            Assert.IsTrue(DeviceChecks.CheckDirectory(folder.FullName).Available);
            CollectionAssert.AreEqual(new[] { existing }, Directory.GetFiles(folder.FullName));
            Assert.AreEqual("原文件", File.ReadAllText(existing));
        }
        finally { folder.Delete(true); }
    }
}
