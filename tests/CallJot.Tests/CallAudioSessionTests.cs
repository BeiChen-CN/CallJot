using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using CallJot.Audio;

namespace CallJot.Tests;

[TestClass]
public class CallAudioSessionTests
{
    private sealed class Source(WaveFormat format, Exception? startError = null) : ICapture
    {
        public WaveFormat Format => format;
        public bool Disposed, Stopped;
        public Action<ReadOnlySpan<byte>>? Packet;
        public Action<Exception?>? End;
        public void Start(Action<ReadOnlySpan<byte>> packet, Action<Exception?> stopped)
        {
            if (startError != null) throw startError;
            Packet = packet;
            End = stopped;
        }
        public void Stop() { Stopped = true; End?.Invoke(null); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task EitherStartFailureReleasesBothDevices(bool micFails)
    {
        var error = new UnauthorizedAccessException("拒绝访问");
        var voice = new Source(new WaveFormat(), micFails ? null : error);
        var mic = new Source(new WaveFormat(), micFails ? error : null);
        var path = Path.GetTempFileName();
        try
        {
            await using var session = new CallAudioSession((pid, _, _) => Task.FromResult<ICapture>(pid == null ? mic : voice));
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => session.StartAsync(1, null, path, default));
            Assert.IsTrue(voice.Disposed && mic.Disposed);
            Assert.AreEqual(!micFails, mic.Stopped);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task UnsupportedProcessFormatRetriesOnceAndDeviceLossFailsStop()
    {
        int attempts = 0;
        var mic = new Source(new WaveFormat(48000, 16, 2));
        var path = Path.GetTempFileName();
        try
        {
            var session = new CallAudioSession((pid, id, format) =>
            {
                if (pid == null) return Task.FromResult<ICapture>(mic);
                if (++attempts == 1) throw new COMException("格式", unchecked((int)0x88890008));
                Assert.AreEqual(44100, format.SampleRate);
                Assert.AreEqual(WaveFormatEncoding.IeeeFloat, format.Encoding);
                return Task.FromResult<ICapture>(new Source(format));
            });
            Exception? observed = null;
            session.Failed += e => observed = e;
            await session.StartAsync(11, null, path, default);
            mic.End!(new IOException("设备已拔出"));
            Assert.AreEqual("设备已拔出", observed?.Message);
            await Assert.ThrowsExactlyAsync<IOException>(session.StopAsync);
            Assert.IsTrue(mic.Disposed);
            Assert.AreEqual(2, attempts);
        }
        finally { File.Delete(path); }
    }

    private static COMException Unsupported() => new("格式不支持", unchecked((int)0x88890008));

    [TestMethod]
    public async Task ReplacementWaitsForPacketsAndRetainsOriginalOnFailure()
    {
        var path = Path.GetTempFileName();
        var original = new Source(new(48000, 16, 2));
        var next = new Source(original.Format);
        var voice = new Source(original.Format);
        try
        {
            await using var session = new CallAudioSession((pid, id, _) => Task.FromResult<ICapture>(pid != null ? voice : id switch
            { "first" => original, "second" => next, _ => throw new UnauthorizedAccessException() }));
            await session.StartAsync(1, "first", path, default);
            voice.Packet!(new byte[19200]);
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => session.SwitchAsync("denied"));
            Assert.IsFalse(original.Disposed);
            var changing = session.SwitchAsync("second");
            Assert.IsFalse(changing.IsCompleted);
            Assert.AreEqual("first", session.Endpoint);
            next.Packet!(new byte[3840]);
            await changing;
            Assert.IsTrue(original.Disposed);
            Assert.AreEqual("second", session.Endpoint);
            Assert.IsFalse(voice.Stopped);
            await Task.Delay(60);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task InvalidatedMicrophoneReopensOnlyOriginalEndpoint()
    {
        var path = Path.GetTempFileName();
        var first = new Source(new(48000, 16, 2));
        var next = new Source(first.Format);
        var remote = new Source(first.Format);
        var restored = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opened = 0;
        try
        {
            await using var session = new CallAudioSession((pid, id, _) =>
            {
                if (pid != null) return Task.FromResult<ICapture>(remote);
                Assert.AreEqual("original", id);
                return Task.FromResult<ICapture>(++opened == 1 ? first : next);
            });
            session.MicrophoneRestored += gap => restored.TrySetResult(gap);
            await session.StartAsync(1, "original", path, default);
            remote.Packet!(new byte[3840]);
            first.End!(new COMException("unplugged", unchecked((int)0x88890004)));
            using var timeout = new CancellationTokenSource(4000);
            while (next.Packet == null) await Task.Delay(10, timeout.Token);
            next.Packet(new byte[3840]);
            Assert.IsGreaterThan(TimeSpan.Zero, await restored.Task.WaitAsync(timeout.Token));
            Assert.IsTrue(first.Disposed);
            Assert.IsFalse(remote.Stopped);
            Assert.AreEqual(2, opened);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 4000)]
    public async Task SplitGainClipsAndMuteOnlySilencesMicrophone(bool muted, int expected)
    {
        var mic = new Source(new(48000, 16, 2));
        var remote = new Source(mic.Format);
        var path = Path.GetTempFileName();
        try
        {
            await using var session = new CallAudioSession((pid, _, _) => Task.FromResult<ICapture>(pid == null ? mic : remote), true)
                { Muted = muted, MicGain = 50, VoiceGain = 200 };
            await session.StartAsync(1, "mic", path, default);
            remote.Packet!(MemoryMarshal.AsBytes(Enumerable.Repeat((short)20000, 9600).ToArray().AsSpan()));
            mic.Packet!(MemoryMarshal.AsBytes(Enumerable.Repeat((short)8000, 9600).ToArray().AsSpan()));
            await Task.Delay(95);
            await session.StopAsync();
            using var reader = new WaveFileReader(path);
            var audio = new byte[reader.Length];
            reader.ReadExactly(audio);
            Assert.IsGreaterThan((short)32760, BitConverter.ToInt16(audio, 4800));
            Assert.AreEqual(expected, (int)BitConverter.ToInt16(audio, 4802), 1);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    [DataRow(8000)]
    [DataRow(16000)]
    [DataRow(24000)]
    [DataRow(32000)]
    public async Task HandsFreeFallbackKeepsEndpointAndResamplesToRightTrack(int rate)
    {
        Source? microphone = null;
        var path = Path.GetTempFileName();
        try
        {
            await using var session = new CallAudioSession((pid, id, format) =>
            {
                if (pid != null) return Task.FromResult<ICapture>(new Source(format));
                Assert.AreEqual("headset", id);
                if (format.SampleRate != rate || format.Channels != 1) throw Unsupported();
                return Task.FromResult<ICapture>(microphone = new Source(format));
            }, splitChannels: true);
            await session.StartAsync(42, "headset", path, default);
            var samples = Enumerable.Repeat((short)8000, rate / 5).ToArray();
            microphone!.Packet!(MemoryMarshal.AsBytes(samples.AsSpan()));
            await Task.Delay(125);
            await session.StopAsync();
            using var reader = new WaveFileReader(path);
            Assert.AreEqual(48000, reader.WaveFormat.SampleRate);
            var audio = new byte[reader.Length];
            reader.ReadExactly(audio);
            Assert.AreEqual((short)0, BitConverter.ToInt16(audio, 4800));
            Assert.IsGreaterThan((short)2000, BitConverter.ToInt16(audio, 4802));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task MicrophoneBuildAndStartFallbackPreserveDeviceAndSplitResampledAudio()
    {
        var voice = new Source(new WaveFormat(48000, 16, 2));
        Source? rejected = null, mic = null;
        int attempts = 0;
        var path = Path.GetTempFileName();
        try
        {
            await using var session = new CallAudioSession((pid, id, format) =>
            {
                if (pid != null) return Task.FromResult<ICapture>(voice);
                Assert.AreEqual("headset", id);
                if (++attempts == 1) throw Unsupported();
                if (attempts == 2) return Task.FromResult<ICapture>(rejected = new Source(format, Unsupported()));
                Assert.IsTrue(rejected!.Disposed);
                Assert.AreEqual(1, (int)format.Channels);
                Assert.AreEqual(44100, format.SampleRate);
                Assert.AreEqual(WaveFormatEncoding.Pcm, format.Encoding);
                return Task.FromResult<ICapture>(mic = new Source(format));
            }, splitChannels: true);
            await session.StartAsync(42, "headset", path, default);
            var local = Enumerable.Repeat((short)-8000, 4410).ToArray();
            var remote = new short[4800];
            for (int i = 0; i < remote.Length; i += 2)
            {
                remote[i] = 16000;
                remote[i + 1] = 4000;
            }
            mic!.Packet!(MemoryMarshal.AsBytes(local.AsSpan()));
            voice.Packet!(MemoryMarshal.AsBytes(remote.AsSpan()));
            await Task.Delay(100);
            await session.StopAsync();
            Assert.IsTrue(mic.Stopped && voice.Stopped);
            using var reader = new WaveFileReader(path);
            Assert.AreEqual(48000, reader.WaveFormat.SampleRate);
            var bytes = new byte[reader.Length];
            reader.ReadExactly(bytes);
            for (int ms = 10; ms < 90; ms += 5)
            {
                Assert.AreEqual(ms < 50 ? 10000 : 0, (int)BitConverter.ToInt16(bytes, ms * 192), 2, $"微信 {ms}ms");
                Assert.AreEqual(-8000, (int)BitConverter.ToInt16(bytes, ms * 192 + 2), 10, $"麦克风 {ms}ms");
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FailedRestartReleasesDevicesAndDoesNotRetryAccessErrors(bool retryMic)
    {
        var other = new Source(new WaveFormat(48000, 16, 2));
        var denied = new UnauthorizedAccessException("拒绝访问");
        var attempted = new List<Source>();
        var path = Path.GetTempFileName();
        try
        {
            await using var session = new CallAudioSession((pid, _, format) =>
            {
                if ((pid == null) != retryMic) return Task.FromResult<ICapture>(other);
                var source = new Source(format, attempted.Count == 0 ? Unsupported() : denied);
                attempted.Add(source);
                return Task.FromResult<ICapture>(source);
            });
            var error = await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => session.StartAsync(1, null, path, default));
            Assert.AreSame(denied, error);
            Assert.HasCount(2, attempted);
            Assert.IsTrue(attempted.All(source => source.Disposed));
            Assert.IsTrue(other.Disposed);
            Assert.AreEqual(!retryMic, other.Stopped);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task RealMixerResamplesAndPreservesGapAndMicTimeline()
    {
        var mic = new Source(new WaveFormat(44100, 16, 1));
        var voice = new Source(new WaveFormat(48000, 16, 2));
        var path = Path.GetTempFileName();
        try
        {
            await using var session = new CallAudioSession((pid, _, _) => Task.FromResult<ICapture>(pid == null ? mic : voice));
            await session.StartAsync(42, null, path, default);
            var local = Enumerable.Repeat((short)8000, 441 * 42).ToArray();
            var remote = Enumerable.Repeat((short)16000, 960 * 10).ToArray();
            var clock = Stopwatch.StartNew();
            mic.Packet!(MemoryMarshal.AsBytes(local.AsSpan()));
            voice.Packet!(MemoryMarshal.AsBytes(remote.AsSpan()));
            await Task.Delay(280);
            voice.Packet!(MemoryMarshal.AsBytes(remote.AsSpan()));
            await Task.Delay(120);
            var duration = clock.Elapsed;
            await session.StopAsync();
            await session.StopAsync();
            using var reader = new WaveFileReader(path);
            Assert.AreEqual(48000, reader.WaveFormat.SampleRate);
            Assert.AreEqual(16, (int)reader.WaveFormat.BitsPerSample);
            Assert.AreEqual(2, (int)reader.WaveFormat.Channels);
            Assert.AreEqual(duration.TotalMilliseconds, reader.TotalTime.TotalMilliseconds, 150);
            var bytes = new byte[reader.Length];
            reader.ReadExactly(bytes);
            for (int ms = 10; ms < 380; ms += 5)
            {
                var sample = BitConverter.ToInt16(bytes, ms * 192);
                Assert.IsGreaterThan(3500, (int)sample, $"mic {ms}");
                if (ms is > 120 and < 230) Assert.IsLessThan(4500, (int)sample, $"gap {ms}");
                if (ms is < 80 or > 310 and < 345) Assert.IsGreaterThan(11000, (int)sample, $"voice {ms}");
            }
        }
        finally { File.Delete(path); }
    }
}
