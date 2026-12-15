using CallJot.Audio;
using CallJot.Detection;
using CallJot.Recording;

namespace CallJot.Video;

internal sealed class VideoSession(nint hwnd, int windowPid, int width, int height, int fps, bool splitChannels = false) : IRecordingSession
{
    private readonly WindowFrames frames = new(hwnd, windowPid, width, height);
    private readonly object gate = new();
    private readonly IRecordingSession? testAudio;
    private IRecordingSession? audio;
    private LiveMovie? movie;
    private Task? writing, stopping;
    private string? wav;
    private Exception? failure;

    public event Action<Exception>? Failed;
    public event Action<float, float>? Levels;

    // An injected PCM source is restricted to windows owned by the test process.
    internal VideoSession(nint hwnd, int windowPid, int width, int height, int fps, IRecordingSession audio)
        : this(hwnd, windowPid, width, height, fps) => testAudio = audio;

    public Task StartAsync(int rootProcessId, string? microphoneDeviceId, string outputPath, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var profile = LiveMovie.Profile(outputPath, width, height, fps);
                bool verified = testAudio == null
                    ? WeixinCallDetector.WindowsByRoot().Any(pair => pair.Key.Id == rootProcessId && pair.Value.Contains(hwnd))
                    : windowPid == Environment.ProcessId && rootProcessId == windowPid;
                if (!verified) throw new IOException("无法确认微信通话窗口归属");
                await frames.StartAsync(cancellationToken);
                string temp = outputPath + "." + Guid.NewGuid().ToString("N") + ".wav.partial";
                using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                wav = temp;
                audio = testAudio ?? new CallAudioSession(splitChannels);
                if (audio is CallAudioSession capture)
                    capture.Quality.VideoTarget(frames.Meter, profile.Video.Subtype, profile.Audio.Subtype,
                        width, height, fps, profile.Video.Bitrate);
                audio.Levels += (remote, local) => Levels?.Invoke(remote, local);
                audio.Failed += Fail;
                await audio.StartAsync(rootProcessId, microphoneDeviceId, wav, cancellationToken);
                movie = new LiveMovie(frames, width, height, fps, Fail);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                writing = movie.EncodeAsync(wav, outputPath, profile, ready, cancellationToken);
                await Task.WhenAny(ready.Task, writing);
                if (writing.IsCompleted) await writing;
                if (frames.Closed) throw new IOException("微信通话窗口已关闭");
                cancellationToken.ThrowIfCancellationRequested();
                _ = ObserveEncoderAsync(writing);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                await StopAsync();
                throw;
            }
        }, cancellationToken);

    private async Task ObserveEncoderAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref failure, error, null) == null) Failed?.Invoke(error);
    }

    public Task StopAsync()
    {
        lock (gate) return stopping ??= Task.Run(FinishAsync);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task FinishAsync()
    {
        if (audio != null)
        {
            try { await audio.StopAsync(); } catch (Exception ex) { Fail(ex); }
            try { await audio.DisposeAsync(); } catch (Exception ex) { Fail(ex); }
        }
        movie?.EndAudio();
        if (writing != null)
        {
            try { await writing; } catch (Exception ex) { Fail(ex); }
        }
        try { frames.Dispose(); } catch (Exception ex) { Fail(ex); }
        if (wav != null)
        {
            if (failure == null || new FileInfo(wav).Length <= 46) File.Delete(wav);
            else
            {
                var recovery = Path.ChangeExtension(wav, null);
                File.Move(wav, recovery);
                File.WriteAllText(recovery + ".interrupted", string.Empty);
            }
        }
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
}
