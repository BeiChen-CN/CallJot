using System.Diagnostics;
using System.Text;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Whisper.net.LibraryLoader;

namespace CallJot.Transcription;

internal static class ModelBenchmark
{
    internal const int ComparisonLimit = 4096;
    internal const int SampleMilliseconds = 100;

    internal readonly record struct Quality(int Characters, double? ErrorRate, bool TooLong);
    internal sealed record Report(WhisperModel Model, string Backend, string? Notice, TimeSpan Audio,
        TimeSpan Elapsed, long PeakBytes, bool Paused, int Chunks, Quality Text)
    {
        internal double RealTimeFactor => Elapsed / Audio;
        internal double Speed => Audio / Elapsed;
        internal double CharactersPerSecond => Text.Characters / Elapsed.TotalSeconds;
    }

    internal static async Task<Report> RunAsync(ModelLibrary models, WhisperModel model, RecordingFile file,
        string? reference, TranscriptionControl control, IProgress<long> verification, IProgress<int> progress,
        CancellationToken token)
    {
        await control.WaitAsync(token);
        if (!file.Playable || file.Length is not { } duration || duration <= TimeSpan.Zero)
            throw new InvalidDataException("请选择时长有效的录制。");
        if (NetworkPolicy.IsNetworkPath(file.Path) || NetworkPolicy.IsNetworkPath(models.DataDirectory))
            throw new IOException("性能测试只支持本机录制和本机模型。");
        var path = models.Find(model) ?? throw new FileNotFoundException("请先在模型管理中安装本地模型。");
        if (NetworkPolicy.IsNetworkPath(path)) throw new IOException("请选择本机模型。");
        using var input = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        TranscriptQueue.VerifyFile(file);
        // Keep this exact file open through inference. A library selection can change when a file disappears.
        using var lease = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (path != await models.VerifiedPathAsync(model, token, verification))
            throw new IOException("模型文件已变更，请重新测试。");
        await control.WaitAsync(token);
        string? notice = null;
        await models.PrepareBackendAsync(token, message => notice = message);
        var backend = new MeasuredBackend(new WhisperBackendFactory(path, models.CudaReserveMiB));
        int chunks = 0;
        var session = new ChunkSession(control, new Dictionary<int, TranscriptLine[]>(),
            (index, _) => chunks = index + 1, backend, false, false);
        await control.WaitAsync(token);
        TranscriptLine[] lines;
        TimeSpan elapsed;
        (long Peak, bool Paused) samples;
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SampleMilliseconds));
        var sampling = SampleAsync(timer, control);
        try
        {
            long start = Stopwatch.GetTimestamp();
            lines = await new LocalTranscriber(backends: backend).TranscribeTimelineAsync(file.Path,
                file.SplitChannels == true, progress, token, status: message => notice = message, chunks: session);
            elapsed = Stopwatch.GetElapsedTime(start);
        }
        finally
        {
            timer.Dispose();
            samples = await sampling;
        }
        token.ThrowIfCancellationRequested();
        if (backend.Name == null) throw new InvalidDataException("音轨为静音，未运行模型。请选择含语音的录制。");
        if (backend.Name == "CPU" && models.Preferred is { } preferred && notice == null)
            notice = $"未加载 {preferred.Name}，本次使用 CPU。";
        await control.WaitAsync(token);
        var text = Compare(reference, lines.Select(line => line.Text), token);
        return new(model, backend.Name, notice, duration, elapsed, Math.Max(samples.Peak, backend.PeakBytes), samples.Paused, chunks, text);
    }

    private static async Task<(long Peak, bool Paused)> SampleAsync(PeriodicTimer timer, TranscriptionControl control)
    {
        long peak = Environment.WorkingSet;
        bool paused = false;
        while (await timer.WaitForNextTickAsync())
        {
            peak = Math.Max(peak, Environment.WorkingSet);
            paused |= control.Recording || control.Manual;
        }
        return (peak, paused);
    }

    // The GPU runtime may stay loaded after a retry on CPU. Track each successful model context.
    private sealed class MeasuredBackend(WhisperBackendFactory factory) : IInferenceBackendFactory, IProgress<string>
    {
        internal string? Name { get; private set; }
        internal long PeakBytes { get; private set; }
        public bool SupportsGpu => factory.SupportsGpu;
        public string? CpuReason() => factory.CpuReason();
        public IInferenceBackend Create(bool useGpu, string? prompt)
        {
            var processor = factory.Create(useGpu, prompt);
            Name = useGpu ? RuntimeOptions.LoadedLibrary.ToString() : "CPU";
            PeakBytes = Math.Max(PeakBytes, Environment.WorkingSet);
            return processor;
        }

        public void Report(string value) => PeakBytes = Math.Max(PeakBytes, Environment.WorkingSet);
    }

    internal static Quality Compare(string? reference, IEnumerable<string> segments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = new List<Rune>();
        if (reference != null) Count(reference, expected);
        var actual = expected.Count is > 0 and <= ComparisonLimit ? new List<Rune>() : null;
        int characters = 0;
        foreach (var segment in segments)
        {
            token.ThrowIfCancellationRequested();
            characters += Count(segment, actual);
        }
        if (expected.Count == 0) return new(characters, null, false);
        if (actual == null || characters > ComparisonLimit) return new(characters, null, true);

        // Levenshtein distance in one row. Insertions can legitimately give CER above 100%.
        var row = new int[actual.Count + 1];
        for (int j = 1; j < row.Length; j++) row[j] = j;
        for (int i = 1; i <= expected.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j < row.Length; j++)
            {
                int above = row[j];
                row[j] = expected[i - 1] == actual[j - 1] ? diagonal : 1 + Math.Min(diagonal, Math.Min(above, row[j - 1]));
                diagonal = above;
            }
        }
        return new(characters, (double)row[^1] / expected.Count, false);

        static int Count(string text, List<Rune>? retained)
        {
            int count = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                if (Rune.IsWhiteSpace(rune) || Rune.IsPunctuation(rune)) continue;
                count++;
                if (retained != null && retained.Count <= ComparisonLimit) retained.Add(Rune.ToUpperInvariant(rune));
            }
            return count;
        }
    }
}
