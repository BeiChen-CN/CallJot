using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Extras;
using NAudio.Wave;
using CallJot.Recording;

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
    public void Start(Action<ReadOnlySpan<byte>> packet, Action<Exception?> stopped)
    {
        recorder.DataAvailable += (data, _, _, _) => packet(data);
        recorder.RecordingStopped += (_, e) => stopped(e.Exception);
        recorder.StartRecording();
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
            else if (deviceId == null)
            {
                builder.WithDefaultDeviceStreamRouting();
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(deviceId);
                builder.WithDevice(device);
            }
            return new WasapiSource(await builder.BuildAsync(), device);
        }
        catch { device?.Dispose(); throw; }
    }
}

internal sealed class CallAudioSession : IRecordingSession
{
    private readonly Func<int?, string?, WaveFormat, Task<ICapture>> open;
    private readonly RealtimeCaptureMixer mixer = new(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), TimeSpan.FromMilliseconds(20));
    private ICapture? weixin, microphone;
    private PcmOutput? output;
    private Task? pump, stopping;
    private bool micStarted, weixinStarted;
    private volatile bool closing;
    private long firstPacket, stopFrames = long.MaxValue;
    private float voicePeak, micPeak;
    private Exception? failure;
    public event Action<Exception>? Failed;
    public event Action<float, float>? Levels;

    internal CallAudioSession() : this(WasapiSource.Open) { }
    internal CallAudioSession(Func<int?, string?, WaveFormat, Task<ICapture>> open) => this.open = open;

    public async Task StartAsync(int rootProcessId, string? microphoneDeviceId, string outputPath, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pcm = new WaveFormat(48000, 16, 2);
            bool fallback = false;
            try { weixin = await open(rootProcessId, null, pcm); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x88890008))
            {
                fallback = true;
                weixin = await open(rootProcessId, null, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
            }
            microphone = await open(null, microphoneDeviceId, pcm);
            var stream = new FileStream(outputPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            try { output = new(stream); }
            catch { stream.Dispose(); throw; }
            cancellationToken.ThrowIfCancellationRequested();
            var mic = Bind(microphone, false);
            var remote = Bind(weixin, true);
            mixer.Start();
            mic();
            micStarted = true;
            try { remote(); }
            catch (Exception ex) when (!fallback && ex.HResult == unchecked((int)0x88890008))
            {
                await weixin.DisposeAsync();
                weixin = null;
                weixin = await open(rootProcessId, null, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
                Bind(weixin, true)();
            }
            weixinStarted = true;
            pump = Task.Run(PumpAsync);
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private Action Bind(ICapture source, bool remote)
    {
        var input = mixer.AddInput(source.Format);
        bool floating = source.Format.BitsPerSample == 32;
        return () => source.Start(data =>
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
            if (!closing || error != null) Fail(error ?? new IOException(remote ? "微信音频意外停止" : "麦克风意外停止"));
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
        try { if (micStarted) microphone!.Stop(); } catch (Exception e) { Fail(e); }
        try { if (weixinStarted) weixin!.Stop(); } catch (Exception e) { Fail(e); }
        try { if (microphone != null) await microphone.DisposeAsync(); } catch (Exception e) { Fail(e); }
        try { if (weixin != null) await weixin.DisposeAsync(); } catch (Exception e) { Fail(e); }
        if (pump != null) await pump;
        output?.Dispose();
        if (failure != null) throw failure;
        if (pump != null && output?.SamplesWritten == 0) throw new IOException("未收到音频数据");
    }
}
