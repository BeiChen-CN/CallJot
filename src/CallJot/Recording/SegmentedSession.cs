using CallJot.Audio;
using CallJot.Diagnostics;
using CallJot.Recovery;
using CallJot.Settings;
using CallJot.Video;
using NAudio.Wave;

namespace CallJot.Recording;

// The coordinator serializes all lifecycle commands. Each live segment owns its devices.
internal sealed class SegmentedSession(Func<IRecordingSession> create, RecordingOptions options, bool video) : IRecordingSession
{
    internal const string WorkFolder = ".calljot";
    private readonly List<string> paths = [];
    private readonly List<string> rawTracks = [];
    internal string? SavedAudio { get; private set; }
    internal string? AudioWarning { get; private set; }
    private readonly List<TimeSpan> durations = [];
    private readonly object journalLock = new();
    private string folder = "", destination = "";
    private int pid;
    private string? device;
    private FileStream? lease;
    private RecoveryLog? journal;
    private IRecordingSession? active;
    private bool muted;
    internal VideoSession? ActiveVideo => active as VideoSession;
    internal CallAudioSession? Audio => active as CallAudioSession ?? (active as VideoSession)?.Capture;
    internal void Mute(bool value)
    {
        muted = value;
        if (Audio is { } audio) audio.Muted = value;
    }
    internal event Action<TimeSpan>? MicrophoneRestored;
    internal async Task SwitchAsync(string id)
    {
        if (Audio is not { } audio) throw new InvalidOperationException("录制未就绪");
        await audio.SwitchAsync(id);
        device = id;
    }
    private void ConfigureInput(CallAudioSession audio)
    {
        audio.Muted = muted;
        audio.VoiceGain = options.VoiceGain;
        audio.MicGain = options.MicGain;
        audio.MicrophoneRestored += gap => MicrophoneRestored?.Invoke(gap);
    }
    private RecordingHealth health = new();
    private float localPeak, remotePeak;

    internal CaptureAlert Evaluate(RecordingStatus status, bool processAlive)
    {
        var capture = active as VideoSession;
        var quality = (active as CallAudioSession)?.Quality ?? capture?.Quality;
        if (quality == null) return CaptureAlert.None;
        var sample = quality.Read((long)(status.Elapsed - status.Offset).TotalMilliseconds,
            Interlocked.Exchange(ref localPeak, 0), Interlocked.Exchange(ref remotePeak, 0),
            capture?.IsMinimized == true, capture?.OutputSkewMs ?? 0, processAlive);
        var alert = health.Evaluate(sample, options.SkewThresholdMs);
        quality.Report(health, alert, status.Offset);
        return alert;
    }
    private Task? stopping;
    private Exception? failed;
    internal IReadOnlyList<TimeSpan> Durations => durations;
    internal TimeSpan Recorded { get; private set; }
    public event Action<Exception>? Failed;
    public event Action<float, float>? Levels;

    public async Task StartAsync(int rootProcessId, string? microphoneDeviceId, string outputPath, CancellationToken cancellationToken)
    {
        pid = rootProcessId;
        device = microphoneDeviceId;
        destination = Path.GetFullPath(outputPath);
        var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(destination)!, WorkFolder));
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("临时目录不能是链接");
        folder = Directory.CreateDirectory(Path.Combine(root.FullName, Guid.NewGuid().ToString("N"))).FullName;
        lease = new FileStream(Path.Combine(folder, "owner.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        journal = new(Path.GetFileName(destination), options, video, DateTimeOffset.Now, 0, 0, false, false, []);
        await StartSegment(cancellationToken);
    }

    private void Checkpoint(bool paused, bool saved = false, long[]? marks = null)
    {
        lock (journalLock)
        {
            journal = journal! with
            {
                Completed = durations.Count, RecordedTicks = Recorded.Ticks, Paused = paused, Saved = saved,
                Marks = marks ?? journal!.Marks
            };
            journal.Save(folder);
        }
    }

    internal void Mark(IReadOnlyList<TimeSpan> marks) => Checkpoint(false, marks: marks.Select(t => t.Ticks).ToArray());

    private async Task StartSegment(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Checkpoint(false);
        var file = ReserveSegment();
        var session = active = create();
        if (session is VideoSession capture)
            capture.NextSegment = () =>
            {
                lock (journalLock)
                {
                    durations.Add(capture.CheckpointInterval);
                    Recorded += capture.CheckpointInterval;
                    Checkpoint(false);
                    return ReserveSegment();
                }
            };
        if (session is VideoSession movie)
        {
            movie.Preset = options.Quality;
            movie.KeepAudio = options.KeepVideoAudio;
            movie.ConfigureAudio = ConfigureInput;
        }
        if (session is CallAudioSession audio)
        {
            ConfigureInput(audio);
            audio.Quality.AudioTarget(options.Audio, options.SampleRate, options.Bitrate);
        }
        health = new();
        localPeak = remotePeak = 0;
        session.Levels += (remote, microphone) =>
        {
            if (active != session) return;
            if (remote > remotePeak) remotePeak = remote;
            if (microphone > localPeak) localPeak = microphone;
            Levels?.Invoke(remote, microphone);
        };
        session.Failed += error =>
        {
            if (active == session && Interlocked.CompareExchange(ref failed, error, null) == null) Failed?.Invoke(error);
        };
        await session.StartAsync(pid, device, file, token);
        device ??= Audio?.Endpoint;
    }

    private string ReserveSegment()
    {
        string file = Path.Combine(folder, $"{paths.Count + 1:D6}" + (video ? options.Extension(true) : ".wav"));
        using (File.Open(file, FileMode.CreateNew, FileAccess.Write)) { }
        paths.Add(file);
        return file;
    }

    internal async Task PauseAsync()
    {
        if (active == null) return;
        await EndSegment();
        Checkpoint(true);
    }

    internal Task ResumeAsync() => StartSegment(CancellationToken.None);

    private async Task EndSegment()
    {
        var session = active;
        if (session == null) return;
        active = null;
        try { await session.StopAsync(); }
        finally { await session.DisposeAsync(); }
        if (session is VideoSession { KeepAudio: true, AudioPath: { } wav }) rawTracks.Add(wav);
        var path = paths[^1];
        var duration = video ? Storage.RecordingStore.Read(new FileInfo(path)).Length ?? throw new InvalidDataException("视频分段无法读取")
            : ValidateAudio(path);
        durations.Add(duration);
        Recorded += duration;
    }

    internal static TimeSpan ValidateAudio(string file)
    {
        using WaveStream reader = Path.GetExtension(file).Equals(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(file) : new MediaFoundationReader(file);
        if (reader.TotalTime <= TimeSpan.Zero || reader.WaveFormat.Channels < 1) throw new InvalidDataException("成品音轨为空");
        var sample = new byte[8192];
        int first = reader.Read(sample, 0, sample.Length);
        if (first == 0) throw new InvalidDataException("音轨无法解码");
        if (reader is WaveFileReader)
        {
            if (reader.Length % reader.WaveFormat.BlockAlign != 0) throw new InvalidDataException("录音末帧损坏");
            reader.Position = reader.Length - reader.WaveFormat.BlockAlign;
            if (reader.Read(sample, 0, reader.WaveFormat.BlockAlign) != reader.WaveFormat.BlockAlign)
                throw new InvalidDataException("音轨末尾不完整");
        }
        else
        {
            long bytes = first;
            int block;
            while ((block = reader.Read(sample, 0, sample.Length)) > 0) bytes += block;
            var seconds = bytes / (double)reader.WaveFormat.AverageBytesPerSecond;
            if (Math.Abs(seconds - reader.TotalTime.TotalSeconds) > .55) throw new InvalidDataException("压缩音轨解码时长不符");
        }
        return reader.TotalTime;
    }

    internal static void JoinWaves(IReadOnlyList<string> files, string destination)
    {
        if (files.Count == 0) throw new InvalidDataException("没有可用的录制段");
        using var output = File.Create(destination);
        using var writer = new WaveFileWriter(output, new WaveFormat(48000, 16, 2));
        byte[] buffer = new byte[65536];
        foreach (var path in files)
        {
            using var input = new WaveFileReader(path);
            var format = input.WaveFormat;
            if (format.Encoding != WaveFormatEncoding.Pcm || format.SampleRate != 48000 || format.Channels != 2 ||
                format.BitsPerSample != 16 || input.Length % 4 != 0 || input.Length == 0)
                throw new InvalidDataException("音频段格式不兼容");
            long copied = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                writer.Write(buffer, 0, read);
                copied += read;
            }
            if (copied != input.Length) throw new InvalidDataException("音频段未完整写入");
        }
    }

    public Task StopAsync() => stopping ??= FinishAsync();
    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task FinishAsync()
    {
        if (lease == null) return;
        bool saved = false;
        try
        {
            await EndSegment();
            if (failed != null) throw failed;
            if (durations.Count == 0 || durations.Count != paths.Count) throw new InvalidDataException("录制段未正常封尾");
            Checkpoint(true);
            await CompileAsync();
            var length = video ? await MovieTools.ValidateAsync(destination) : ValidateAudio(destination);
            if (Math.Abs((length - Recorded).TotalSeconds) > Math.Max(.55, .15 * paths.Count))
                throw new InvalidDataException("成品与录制时长不符，已保留临时段");
            if (video && options.KeepVideoAudio) SaveRawTrack(length);
            Checkpoint(true, true);
            saved = true;
        }
        catch
        {
            // Preserve interrupted copies without mislabelling them as complete.
            if (paths.Count == 1 && new FileInfo(paths[0]) is { Exists: true, Length: > 46 } &&
                new FileInfo(destination) is { Exists: true, Length: 0 } && Path.GetExtension(paths[0]) == Path.GetExtension(destination))
                File.Copy(paths[0], destination, true);
            throw;
        }
        finally
        {
            bool discard = saved || !Directory.EnumerateFiles(folder).Any(p => p != Path.Combine(folder, RecoveryLog.FileName) && new FileInfo(p).Length > 46);
            lease.Dispose();
            lease = null;
            if (discard)
            {
                try
                {
                    foreach (var file in paths) File.Delete(file);
                    if (SavedAudio != null) foreach (var track in rawTracks) File.Delete(track);
                    File.Delete(Path.Combine(folder, "merged.wav"));
                    File.Delete(Path.Combine(folder, RecoveryLog.FileName));
                    File.Delete(Path.Combine(folder, "owner.lock"));
                    Directory.Delete(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A saved journal is ignored by recovery. */ }
            }
        }
    }

    private void SaveRawTrack(TimeSpan length)
    {
        try
        {
            if (rawTracks.Count == 0) throw new IOException("未找到原始音轨");
            var merged = Path.Combine(folder, "merged.wav");
            JoinWaves(rawTracks, merged);
            if (Math.Abs((ValidateAudio(merged) - length).TotalSeconds) > Math.Max(.55, .15 * paths.Count))
                throw new InvalidDataException("音轨与视频时长不符");
            var stem = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileNameWithoutExtension(destination));
            for (int i = 0; ; i++)
            {
                var output = stem + (i == 0 ? "" : $" ({i})") + ".wav";
                try { File.Move(merged, output); SavedAudio = output; break; }
                catch (IOException) when (File.Exists(output)) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        { AudioWarning = $"音轨另存失败 · {e.Message} · 临时文件保留于 {folder}"; }
    }

    private async Task CompileAsync()
    {
        bool direct = video || (options.Audio == AudioFormat.Wav && options.SampleRate == 48000);
        if (direct && paths.Count == 1)
        {
            File.Copy(paths[0], destination, true);
            return;
        }
        if (video) { await MovieTools.JoinAsync(paths, destination, options, CancellationToken.None); return; }
        var wav = direct ? destination : Path.Combine(folder, "merged.wav");
        if (paths.Count == 1) wav = paths[0];
        else JoinWaves(paths, wav);
        if (!direct) AudioExportSession.Encode(wav, destination, options);
    }
}
