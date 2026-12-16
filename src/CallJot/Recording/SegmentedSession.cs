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
    private long recordedFrames;
    internal string? RetainedFolder { get; private set; }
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
        if (session is VideoSession movie)
        {
            movie.CheckpointInterval = SegmentPolicy.VideoInterval(options, movie.CheckpointInterval);
            movie.NextSegment = NextSegment;
            movie.Preset = options.Quality;
            movie.KeepAudio = options.KeepVideoAudio;
            movie.ConfigureAudio = ConfigureInput;
        }
        if (session is CallAudioSession audio)
        {
            ConfigureInput(audio);
            long frames = SegmentPolicy.AudioFrames(options);
            if (frames > 0) audio.Segments = new(frames, NextSegment);
            audio.Quality.AudioTarget(options.Audio, options.OutputSampleRate, options.Bitrate);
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

    // The writer closes the old file before calling back. Bookmarks can arrive concurrently.
    private string NextSegment(long frames)
    {
        lock (journalLock)
        {
            RecordFrames(frames);
            Checkpoint(false);
            return ReserveSegment();
        }
    }

    private void RecordFrames(long frames)
    {
        recordedFrames += frames;
        var end = TimeSpan.FromTicks(recordedFrames * TimeSpan.TicksPerSecond / SegmentPolicy.Rate);
        durations.Add(end - Recorded);
        Recorded = end;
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
        if (session is VideoSession movie) RecordFrames(movie.FinalSegmentFrames);
        else if (video)
        {
            var duration = Storage.RecordingStore.Read(new FileInfo(path)).Length ?? throw new InvalidDataException("视频分段无法读取");
            durations.Add(duration);
            Recorded += duration;
        }
        else
        {
            using var file = File.OpenRead(path);
            using var input = OpenCapture(file);
            RecordFrames(CaptureFrames(input));
        }
    }

    internal static TimeSpan ValidateAudio(string file) => ValidateAudio(file, default);

    internal static TimeSpan ValidateAudio(string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using WaveStream reader = Path.GetExtension(file).Equals(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(file) : OpusStream.IsOpus(file) ? new OpusStream(file) : new MediaFoundationReader(file);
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
            while ((block = reader.Read(sample, 0, sample.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                bytes += block;
            }
            var seconds = bytes / (double)reader.WaveFormat.AverageBytesPerSecond;
            if (Math.Abs(seconds - reader.TotalTime.TotalSeconds) > .55) throw new InvalidDataException("压缩音轨解码时长不符");
        }
        return reader.TotalTime;
    }

    private static WaveFileReader OpenCapture(FileStream file)
    {
        // A reader can clamp a truncated data chunk to EOF, including at a valid frame boundary.
        Span<byte> header = stackalloc byte[8];
        file.ReadExactly(header);
        if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != file.Length - 8)
            throw new InvalidDataException("音频段长度与文件头不符，已保留原始分段");
        file.Position = 0;
        return new WaveFileReader(file);
    }

    private static long CaptureFrames(WaveFileReader input)
    {
        if (input.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, SampleRate: SegmentPolicy.Rate,
                Channels: 2, BitsPerSample: 16, BlockAlign: SegmentPolicy.FrameBytes, AverageBytesPerSecond: SegmentPolicy.Rate * SegmentPolicy.FrameBytes })
            throw new InvalidDataException("音频段格式不兼容，已保留原始分段");
        if (input.Length == 0 || input.Length % SegmentPolicy.FrameBytes != 0)
            throw new InvalidDataException("音频段为空或末帧损坏，已保留原始分段");
        return input.Length / SegmentPolicy.FrameBytes;
    }

    internal static void JoinWaves(IReadOnlyList<string> files, string destination, long? expectedFrames = null)
    {
        if (files.Count == 0) throw new InvalidDataException("没有可用的录制段");
        const long maxFrames = (uint.MaxValue - SegmentPolicy.HeaderBytes) / SegmentPolicy.FrameBytes;
        if (expectedFrames > maxFrames) throw new IOException("合并内容超过 WAV 的 4 GB 限制，已保留原始分段");
        var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var writer = new WaveFileWriter(output, new WaveFormat(SegmentPolicy.Rate, 16, 2)))
            {
                byte[] buffer = new byte[65536];
                long frames = 0;
                foreach (var path in files)
                {
                    using var file = File.OpenRead(path);
                    using var input = OpenCapture(file);
                    frames += CaptureFrames(input);
                    if (frames > maxFrames)
                        throw new IOException("合并内容超过 WAV 的 4 GB 限制，已保留原始分段");
                    long remaining = input.Length;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(buffer.Length, remaining);
                        input.ReadExactly(buffer.AsSpan(0, count));
                        writer.Write(buffer, 0, count);
                        remaining -= count;
                    }
                }
                if (expectedFrames.HasValue && expectedFrames != frames)
                    throw new InvalidDataException("分段帧数已变化，已保留原始分段");
            }
        }
        catch
        {
            File.Delete(destination);
            throw;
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
            await Task.Run(CompileAsync);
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
            if (!discard && (paths.Count > 1 || paths.Count == 1 && Path.GetExtension(paths[0]) != Path.GetExtension(destination)))
                RetainedFolder = folder;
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
        bool direct = video || (options.Audio == AudioFormat.Wav && options.SampleRate == SegmentPolicy.Rate);
        if (new FileInfo(destination) is { Exists: true, Length: > 0 }) throw new IOException("录制目标已被占用，已保留原始分段");
        if (direct && paths.Count == 1)
        {
            File.Copy(paths[0], destination, true);
            return;
        }
        if (video) { await MovieTools.JoinAsync(paths, destination, options, CancellationToken.None); return; }
        var wav = paths[0];
        if (paths.Count > 1)
        {
            wav = Path.Combine(folder, "merged.wav");
            JoinWaves(paths, wav, recordedFrames);
        }
        if (direct) File.Move(wav, destination, true);
        else AudioExportSession.Encode(wav, destination, options);
    }
}
