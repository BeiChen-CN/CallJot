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
    internal CallAudioSession? Capture => audio as CallAudioSession;
    internal Task<Windows.Graphics.Imaging.SoftwareBitmap?> PreviewAsync(bool fullSize = false) => frames.PreviewAsync(fullSize);
    internal Settings.VideoQuality Preset { get; set; } = Settings.VideoQuality.Balanced;
    internal Action<CallAudioSession>? ConfigureAudio { get; set; }
    private LiveMovie? movie;
    private Task? writing, stopping;
    private string? wav;
    internal bool KeepAudio { get; set; }
    internal string? AudioPath => wav;
    private Exception? failure;
    private volatile bool ending;
    internal Diagnostics.CaptureQuality? Quality => (audio as CallAudioSession)?.Quality;
    internal double OutputSkewMs => movie?.OutputSkewMs ?? 0;
    internal bool IsMinimized => !frames.Closed && CallDetector.GetWindowThreadProcessId(hwnd, out int pid) != 0 && pid == windowPid && IsIconic(hwnd);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool IsIconic(nint handle);
    internal Func<long, string>? NextSegment { get; set; }
    internal TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMinutes(2);
    internal long FinalSegmentFrames => movie?.WrittenFrames ?? 0;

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
                var profile = LiveMovie.Profile(outputPath, width, height, fps, Preset);
                if (testAudio != null && (windowPid != Environment.ProcessId || rootProcessId != windowPid))
                    throw new IOException("测试窗口不属于当前进程");
                await frames.StartAsync(cancellationToken);
                string temp = outputPath + "." + Guid.NewGuid().ToString("N") + ".wav.partial";
                using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                wav = temp;
                audio = testAudio ?? new CallAudioSession(splitChannels);
                if (audio is CallAudioSession capture)
                {
                    ConfigureAudio?.Invoke(capture);
                    capture.Quality.VideoTarget(frames.Meter, profile.Video.Subtype, profile.Audio.Subtype,
                        width, height, fps, profile.Video.Bitrate);
                }
                audio.Levels += (remote, local) => Levels?.Invoke(remote, local);
                audio.Failed += Fail;
                await audio.StartAsync(rootProcessId, microphoneDeviceId, wav, cancellationToken);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                writing = WriteSegmentsAsync(outputPath, profile, ready, cancellationToken);
                await Task.WhenAny(ready.Task, writing);
                if (writing.IsCompleted) await writing;
                if (frames.Closed) throw new IOException("通话窗口已关闭");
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

    private async Task WriteSegmentsAsync(string path, Windows.Media.MediaProperties.MediaEncodingProfile profile,
        TaskCompletionSource ready, CancellationToken token)
    {
        long offset = 0;
        long limit = NextSegment == null ? long.MaxValue : (long)(CheckpointInterval.TotalSeconds * 48000);
        while (true)
        {
            var current = new LiveMovie(frames, width, height, fps, Fail, offset, limit);
            lock (gate)
            {
                movie = current;
                if (ending) current.EndAudio();
            }
            await current.EncodeAsync(wav!, path, profile, ready, token);
            if (current.WrittenFrames < limit || NextSegment == null) break;
            offset += current.WrittenFrames;
            if (ending && new FileInfo(wav!).Length < offset * 4 + 3840) break;
            path = NextSegment(current.WrittenFrames);
        }
    }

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
        try { frames.StopAcquisition(); } catch (Exception ex) { Fail(ex); }
        if (audio != null)
        {
            try { await audio.StopAsync(); } catch (Exception ex) { Fail(ex); }
            try { await audio.DisposeAsync(); } catch (Exception ex) { Fail(ex); }
        }
        lock (gate)
        {
            ending = true;
            movie?.EndAudio();
        }
        if (writing != null)
        {
            try { await writing; } catch (Exception ex) { Fail(ex); }
        }
        try { frames.Dispose(); } catch (Exception ex) { Fail(ex); }
        if (wav != null)
        {
            if (failure == null && KeepAudio && new FileInfo(wav).Length > Recording.SegmentPolicy.HeaderBytes) return;
            if (failure == null || new FileInfo(wav).Length <= Recording.SegmentPolicy.HeaderBytes) File.Delete(wav);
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
