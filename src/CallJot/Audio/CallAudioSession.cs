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
    internal CaptureQuality Quality { get; } = new();
    private readonly RealtimeCaptureMixer mixer = new(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), TimeSpan.FromMilliseconds(20));
    private readonly Capture weixin = new(ProcessFormats), microphone = new(MicrophoneFormats);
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
            await weixin.OpenAsync(open, rootProcessId, null, cancellationToken);
            await microphone.OpenAsync(open, null, microphoneDeviceId, cancellationToken);
            var stream = createOutput();
            try { output = new(stream, splitChannels); }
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
            SingleChannel? channel = null;
            var input = mixer.AddInput(source.Format, splitChannels ? provider => channel = new(provider, remote) : null);
            try
            {
                StartSource(source, input, remote);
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
    private sealed class SingleChannel(ISampleProvider source, bool left) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(Span<float> buffer)
        {
            int count = source.Read(buffer);
            for (int i = 0; i < count; i += 2)
            {
                float mono = (buffer[i] + buffer[i + 1]) * .5f;
                buffer[i] = left ? mono : 0;
                buffer[i + 1] = left ? 0 : mono;
            }
            return count;
        }
    }

    private void StartSource(ICapture source, CaptureMixerInput input, bool remote)
    {
        bool floating = source.Format.BitsPerSample == 32;
        source.Start(data =>
        {
            if (data.IsEmpty) return;
            if (Volatile.Read(ref firstPacket) == 0) Interlocked.CompareExchange(ref firstPacket, Stopwatch.GetTimestamp(), 0);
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
            if (!closing || error != null) Fail(error ?? new IOException(remote ? "通话音频意外停止" : "麦克风意外停止"));
        });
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
                else output!.Write(buffer, read);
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
        var first = Volatile.Read(ref firstPacket);
        Volatile.Write(ref stopFrames, first == 0 ? 0 : (long)(Stopwatch.GetElapsedTime(first).TotalSeconds * 48000));
        try { if (microphone.Started) microphone.Source!.Stop(); } catch (Exception e) { Fail(e); }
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
