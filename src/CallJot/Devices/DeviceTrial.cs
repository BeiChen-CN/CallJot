using CallJot.Audio;
using NAudio.Wave;

namespace CallJot.Devices;

internal sealed class DeviceTrial : IDisposable
{
    internal const int Seconds = 10;
    private readonly MemoryStream wave = new(48000 * 4 * Seconds + 65536);

    internal async Task RecordAsync(string? microphone, Action<float, float> levels, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var player = new WasapiPlayerBuilder().WithLatency(50).Build();
        player.Init(new TestTone().ToWaveProvider());
        var session = new CallAudioSession();
        session.Levels += levels;
        await CaptureAsync(session, microphone, stop => PlayAsync(player, stop), token);
    }

    internal async Task CaptureAsync(CallAudioSession session, string? microphone,
        Func<CancellationToken, Task> emit, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using (session)
        {
            session.Failed += _ => stop.Cancel();
            await session.StartAsync(Environment.ProcessId, microphone, () => wave, stop.Token);
            stop.CancelAfter(TimeSpan.FromSeconds(Seconds));
            await emit(stop.Token);
        }
    }

    internal async Task ReplayAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reader = OpenReplay();
        await using var player = new WasapiPlayerBuilder().WithLatency(50).Build();
        player.Init(reader);
        await PlayAsync(player, token);
    }

    private static async Task PlayAsync(WasapiPlayer player, CancellationToken token)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, args) =>
        {
            if (args.Exception is { } error) finished.TrySetException(error);
            else finished.TrySetResult();
        };
        if (token.IsCancellationRequested) return;
        player.Play();
        try { await finished.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { player.Stop(); }
    }

    // The WAV writer closes its stream after fixing the header. Replay borrows that same buffer.
    internal WaveFileReader OpenReplay()
    {
        wave.TryGetBuffer(out var bytes);
        return new WaveFileReader(new MemoryStream(bytes.Array!, 0, bytes.Count, writable: false));
    }

    public void Dispose()
    {
        wave.TryGetBuffer(out var bytes);
        bytes.AsSpan().Clear();
        wave.Dispose();
    }

    // A soft 250 ms pulse every two seconds leaves room to hear the microphone between pulses.
    private sealed class TestTone : ISampleProvider
    {
        private const int Rate = 48000, Pulse = Rate / 4, Fade = Rate / 100;
        private int position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);
        public int Read(Span<float> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                float gain = Math.Min(Math.Min(position, Pulse - position), Fade) * (.12f / Fade);
                buffer[i] = position >= Pulse ? 0 : gain * MathF.Sin(position * (2 * MathF.PI * 523.25f / Rate));
                if (++position == Rate * 2) position = 0;
            }
            return buffer.Length;
        }
    }
}
