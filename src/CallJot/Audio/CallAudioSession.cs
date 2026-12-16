using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Extras;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using CallJot.Recording;
using CallJot.Diagnostics;

namespace CallJot.Audio;

internal interface ICapture : IAsyncDisposable
{
    WaveFormat Format { get; }
    void Start(Action<ReadOnlySpan<byte>> packet, Action<Exception?> stopped);
    void Stop();
}

internal sealed class WasapiSource(WasapiRecorder recorder, MMDevice? device) : ICapture
{
    public WaveFormat Format => recorder.WaveFormat;
    internal AudioFrameMeter Meter { get; } = new(recorder.WaveFormat);
    internal string? LocalDeviceName => recorder.DeviceFriendlyName;
    public void Start(Action<ReadOnlySpan<byte>> packet, Action<Exception?> stopped)
    {
        recorder.DataAvailable += (data, flags, position, _) =>
        {
            Meter.Packet(position, data.Length, flags);
            packet(data);
        };
        recorder.RecordingStopped += (_, e) => stopped(e.Exception);
        recorder.StartRecording();
        Meter.BufferMilliseconds = recorder.LatencyMilliseconds;
    }
    public void Stop() => recorder.StopRecording();
    public async ValueTask DisposeAsync()
    {
        try { await recorder.DisposeAsync(); }
        finally { device?.Dispose(); }
    }

    internal static async Task<ICapture> Open(int? pid, string? deviceId, WaveFormat format)
    {
        var builder = new WasapiRecorderBuilder().WithFormat(format);
        MMDevice? device = null;
        try
        {
            if (pid is int id)
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) throw new PlatformNotSupportedException();
                builder.WithProcessLoopback(checked((uint)id), ProcessLoopbackMode.IncludeTargetProcessTree).WithBufferLength(100);
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                device = deviceId == null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) : enumerator.GetDevice(deviceId);
                builder.WithDevice(device);
            }
            return new WasapiSource(await builder.BuildAsync(), device);
        }
        catch { device?.Dispose(); throw; }
    }
}

internal sealed class CallAudioSession : IRecordingSession
{
    private const int UnsupportedFormat = unchecked((int)0x88890008);
    private static readonly WaveFormat[] ProcessFormats =
        [new(48000, 16, 2), WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)];
    private static readonly WaveFormat[] MicrophoneFormats =
        [new(48000, 16, 2), new(48000, 16, 1), new(44100, 16, 1), new(44100, 16, 2),
         WaveFormat.CreateIeeeFloatWaveFormat(48000, 1), WaveFormat.CreateIeeeFloatWaveFormat(48000, 2),
         WaveFormat.CreateIeeeFloatWaveFormat(44100, 1), WaveFormat.CreateIeeeFloatWaveFormat(44100, 2),
         new(32000, 16, 1), new(24000, 16, 1), new(16000, 16, 1), new(8000, 16, 1)];
    private readonly Func<int?, string?, WaveFormat, Task<ICapture>> open;
    private readonly bool splitChannels;
    internal volatile bool Muted;
    internal volatile CaptionBuffer? Captions;
    internal int VoiceGain { get; set; } = 100;
    internal int MicGain { get; set; } = 100;
    internal CaptureQuality Quality { get; } = new();
    private readonly RealtimeCaptureMixer mixer = new(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), TimeSpan.FromMilliseconds(20));
    private readonly Capture weixin = new(ProcessFormats);
    private volatile Capture microphone = new(MicrophoneFormats);
    private readonly SemaphoreSlim routing = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private string? endpoint;
    internal string? Endpoint => endpoint;
    internal event Action<TimeSpan>? MicrophoneRestored;
    internal PcmSegments? Segments { get; set; }
    private PcmOutput? output;
    private Task? pump, stopping;
    private volatile bool closing;
    private long firstPacket, stopFrames = long.MaxValue;
    private float voicePeak, micPeak;
    private Exception? failure;
    public event Action<Exception>? Failed;
    public event Action<float, float>? Levels;

    internal CallAudioSession() : this(false) { }
    internal CallAudioSession(bool splitChannels) : this(WasapiSource.Open, splitChannels) { }
    internal CallAudioSession(Func<int?, string?, WaveFormat, Task<ICapture>> open, bool splitChannels = false)
    {
        this.open = open;
        this.splitChannels = splitChannels;
    }

    private sealed class Capture(WaveFormat[] formats)
    {
        private int next;
        public ICapture? Source { get; private set; }
        public bool Started { get; set; }
        internal ISampleProvider? Track;
        internal TaskCompletionSource? Ready;
        internal volatile bool Lost;
        public bool CanRetry(Exception error) => error.HResult == UnsupportedFormat && next < formats.Length;

        public async Task OpenAsync(Func<int?, string?, WaveFormat, Task<ICapture>> open,
            int? pid, string? deviceId, CancellationToken token)
        {
            if (Source is { } previous)
            {
                Source = null;
                await previous.DisposeAsync();
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    Source = await open(pid, deviceId, formats[next++]);
                    return;
                }
                catch (Exception ex) when (CanRetry(ex)) { }
            }
        }
    }

    public Task StartAsync(int rootProcessId, string? microphoneDeviceId, string outputPath, CancellationToken cancellationToken) =>
        StartAsync(rootProcessId, microphoneDeviceId,
            () => new FileStream(outputPath, FileMode.Open, FileAccess.Write, FileShare.Read), cancellationToken);

    internal async Task StartAsync(int rootProcessId, string? microphoneDeviceId, Func<Stream> createOutput, CancellationToken cancellationToken)
    {
        try
        {
            if (microphoneDeviceId == null && open == WasapiSource.Open)
            {
                using var devices = new MMDeviceEnumerator();
                using var selected = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                microphoneDeviceId = selected.ID;
            }
            endpoint = microphoneDeviceId;
            await weixin.OpenAsync(open, rootProcessId, null, cancellationToken);
            await microphone.OpenAsync(open, null, microphoneDeviceId, cancellationToken);
            var stream = createOutput();
            try { output = new(stream, splitChannels, Segments); }
            catch { stream.Dispose(); throw; }
            mixer.Start();
            await StartCaptureAsync(microphone, null, microphoneDeviceId, cancellationToken);
            await StartCaptureAsync(weixin, rootProcessId, null, cancellationToken);
            if (weixin.Source is WasapiSource remote && microphone.Source is WasapiSource local)
                Quality.Start(remote.Meter, local.Meter, microphoneDeviceId != null, local.LocalDeviceName, splitChannels);
            pump = Task.Run(PumpAsync);
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task StartCaptureAsync(Capture capture, int? pid, string? deviceId, CancellationToken token)
    {
        bool remote = pid.HasValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var source = capture.Source!;
            Track? channel = null;
            var input = mixer.AddInput(source.Format, provider => channel = new(provider, remote, this, splitChannels));
            try
            {
                capture.Track = channel ?? input.SampleProvider;
                StartSource(source, input, remote, capture);
                capture.Started = true;
                return;
            }
            catch (Exception ex) when (capture.CanRetry(ex))
            {
                // A failed device must not keep feeding silent buffers through the resampler.
                if (mixer.Output is MixingSampleProvider sum)
                    sum.RemoveMixerInput(channel ?? input.SampleProvider);
                await capture.OpenAsync(open, pid, deviceId, token);
            }
        }
    }

    // NAudio has already adapted both inputs to stereo float at the same sample rate.
    private sealed class Track(ISampleProvider source, bool left, CallAudioSession session, bool split) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(Span<float> buffer)
        {
            int count = source.Read(buffer);
            float gain = (left ? session.VoiceGain : session.Muted ? 0 : session.MicGain) / 100f;
            if (gain == 0) { buffer[..count].Clear(); return count; }
            if (!split)
            {
                if (gain != 1) for (int i = 0; i < count; i++) buffer[i] *= gain;
                return count;
            }
            for (int i = 0; i < count; i += 2)
            {
                float mono = (buffer[i] + buffer[i + 1]) * (.5f * gain);
                buffer[i] = left ? mono : 0;
                buffer[i + 1] = left ? 0 : mono;
            }
            return count;
        }
    }

    private void StartSource(ICapture source, CaptureMixerInput input, bool remote, Capture capture)
    {
        bool floating = source.Format.BitsPerSample == 32;
        source.Start(data =>
        {
            if (data.IsEmpty) return;
            if (!remote && capture != microphone)
            {
                capture.Ready?.TrySetResult();
                return;
            }
            if (Volatile.Read(ref firstPacket) == 0) Interlocked.CompareExchange(ref firstPacket, Stopwatch.GetTimestamp(), 0);
            if (!remote && Muted) return;
            input.AddSamples(data);
            float peak = 0;
            if (floating)
                foreach (float value in MemoryMarshal.Cast<byte, float>(data)) peak = Math.Max(peak, Math.Abs(value));
            else
                foreach (short value in MemoryMarshal.Cast<byte, short>(data)) peak = Math.Max(peak, Math.Abs((int)value) / 32768f);
            ref float meter = ref (remote ? ref voicePeak : ref micPeak);
            if (peak > Volatile.Read(ref meter)) Volatile.Write(ref meter, peak);
        }, error =>
        {
            if (!remote && !closing)
            {
                capture.Lost = true;
                if (capture != microphone) { capture.Ready?.TrySetException(error ?? new IOException("新麦克风不可用")); return; }
                if (endpoint != null && error != null && (error.HResult == unchecked((int)0x88890004) || error.HResult == unchecked((int)0x88890026)))
                {
                    _ = Task.Run(() => RecoverAsync(capture, error));
                    return;
                }
            }
            if ((!closing || error != null) && (remote || capture == microphone)) Fail(error ?? new IOException(remote ? "通话音频意外停止" : "麦克风意外停止"));
        });
    }

    private async Task RetireAsync(Capture old)
    {
        if (old.Track != null && mixer.Output is MixingSampleProvider sum) sum.RemoveMixerInput(old.Track);
        try { if (old.Started && !old.Lost) old.Source!.Stop(); }
        finally { if (old.Source != null) await old.Source.DisposeAsync(); }
    }

    internal async Task SwitchAsync(string id, CancellationToken token = default) => await ReplaceAsync(id, null, token);

    private async Task ReplaceAsync(string id, Capture? lost, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        await routing.WaitAsync(linked.Token);
        try
        {
            var old = microphone;
            if (lost != null && old != lost || id == endpoint && !old.Lost) return;
            var next = new Capture(MicrophoneFormats) { Ready = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            try
            {
                await next.OpenAsync(open, null, id, linked.Token);
                await StartCaptureAsync(next, null, id, linked.Token);
                await next.Ready.Task.WaitAsync(TimeSpan.FromSeconds(2), linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                if (next.Lost) throw new IOException("目标麦克风已断开");
            }
            catch { await RetireAsync(next); throw; }
            microphone = next;
            endpoint = id;
            if (next.Source is WasapiSource local) Quality.ChangeInput(local.Meter, local.LocalDeviceName);
            await RetireAsync(old);
            if (next.Lost) Fail(new IOException("目标麦克风已断开"));
        }
        finally { routing.Release(); }
    }

    private async Task RecoverAsync(Capture lost, Exception cause)
    {
        long start = Stopwatch.GetTimestamp();
        string original = endpoint!;
        for (int attempt = 0; attempt < 4 && !closing && microphone == lost; attempt++)
        {
            try
            {
                await Task.Delay(500 * (attempt + 1), lifetime.Token);
                await ReplaceAsync(original, lost, lifetime.Token);
                if (!closing && endpoint == original) MicrophoneRestored?.Invoke(Stopwatch.GetElapsedTime(start));
                return;
            }
            catch (OperationCanceledException) when (closing) { return; }
            catch (Exception e) when (e is IOException or COMException or TimeoutException or InvalidOperationException) { cause = e; }
            catch (Exception e) { Fail(e); return; }
        }
        if (!closing && microphone == lost) Fail(cause);
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref failure, error, null) == null && !closing)
            Failed?.Invoke(error);
    }

    private async Task PumpAsync()
    {
        var buffer = new float[1920];
        long last = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                long remaining = Volatile.Read(ref stopFrames) - mixer.OutputFrames;
                if (remaining <= 0) break;
                int read = mixer.Read(buffer, 0, (int)Math.Min(960, remaining) * 2);
                if (read == 0) await Task.Delay(5);
                else
                {
                    output!.Write(buffer, read);
                    Captions?.Push(buffer.AsSpan(0, read));
                }
                if (Stopwatch.GetElapsedTime(last).TotalMilliseconds >= 100)
                {
                    last = Stopwatch.GetTimestamp();
                    Levels?.Invoke(Interlocked.Exchange(ref voicePeak, 0), Interlocked.Exchange(ref micPeak, 0));
                }
            }
        }
        catch (Exception ex) { Fail(ex); }
    }

    public Task StopAsync() => stopping ??= FinishAsync();
    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task FinishAsync()
    {
        closing = true;
        lifetime.Cancel();
        await routing.WaitAsync();
        routing.Release();
        var first = Volatile.Read(ref firstPacket);
        Volatile.Write(ref stopFrames, first == 0 ? 0 : (long)(Stopwatch.GetElapsedTime(first).TotalSeconds * 48000));
        try { if (microphone.Started && !microphone.Lost) microphone.Source!.Stop(); } catch (Exception e) { Fail(e); }
        try { if (weixin.Started) weixin.Source!.Stop(); } catch (Exception e) { Fail(e); }
        try { if (microphone.Source != null) await microphone.Source.DisposeAsync(); } catch (Exception e) { Fail(e); }
        try { if (weixin.Source != null) await weixin.Source.DisposeAsync(); } catch (Exception e) { Fail(e); }
        Quality.End();
        if (pump != null) await pump;
        output?.Dispose();
        if (failure != null) throw failure;
        if (pump != null && output?.SamplesWritten == 0) throw new IOException("未收到音频数据");
    }
}
