using System.Runtime.InteropServices;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;
using static CallJot.Transcription.TranscriptionAudio;

namespace CallJot.Transcription;

internal sealed class LocalTranscriber(ModelLibrary? models = null)
{
    internal async Task<string> TranscribeAsync(string path, IProgress<int> progress, CancellationToken cancellationToken,
        string? prompt = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(0);
        using var reader = Open(path);
        var source = SpeechSamples(reader);
        await using var factory = new LazyFactory(models, prompt);

        var transcript = new StringBuilder();
        var estimatedSamples = EstimatedSamples(reader);
        var samples = new float[Math.Clamp(estimatedSamples + SampleRate, 20 * SampleRate, 90 * SampleRate)];
        long offset = 0;
        int buffered = 0, lastPercent = 0;

        void ReportPosition(long position)
        {
            var percent = (int)Math.Min(99, position * 100 / Math.Max(1, estimatedSamples));
            if (percent <= lastPercent) return;
            lastPercent = percent;
            progress.Report(percent);
        }

        while (true)
        {
            while (buffered < samples.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = source.Read(samples.AsSpan(buffered, Math.Min(4096, samples.Length - buffered)));
                if (read == 0) break;
                buffered += read;
            }

            var length = buffered == samples.Length ? FindPause(samples) : buffered;
            // Keep a little context around speech and skip digital silence before language detection.
            var first = samples.AsSpan(0, length).IndexOfAnyExcept(0f);
            if (first >= 0)
            {
                var start = Math.Max(0, first - SampleRate / 4);
                var last = samples.AsSpan(0, length).LastIndexOfAnyExcept(0f);
                var end = Math.Min(length, last + 1 + SampleRate / 4);
                var audio = samples.AsMemory(start, end - start);
                var origin = TimeSpan.FromTicks((offset + start) * (TimeSpan.TicksPerSecond / SampleRate));
                var processor = await factory.GetProcessorAsync(cancellationToken);
                await foreach (var segment in processor.ProcessAsync(audio, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var text = segment.Text.AsSpan().Trim();
                    if (!text.IsEmpty)
                    {
                        var time = origin + segment.Start;
                        if (transcript.Length > 0) transcript.AppendLine();
                        transcript.Append($"[{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}] ").Append(text);
                    }
                    ReportPosition(offset + Math.Min(length, start + (long)(segment.End.TotalSeconds * SampleRate)));
                }
            }

            offset += length;
            if (length == buffered) break;
            ReportPosition(offset);
            buffered -= length;
            samples.AsSpan(length, buffered).CopyTo(samples);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (offset == 0) throw new InvalidDataException("文件中没有可读取的音频。");
        progress.Report(100);
        if (transcript.Length == 0) return string.Empty;
        return Simplify(transcript.ToString());
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int length,
        [Out] char[] destination, int capacity, nint version, nint reserved, nint sortHandle);

    internal static string Simplify(string text)
    {
        const uint simplifiedChinese = 0x02000000;
        var chars = new char[text.Length];
        int count = LCMapStringEx("zh-CN", simplifiedChinese, text, text.Length, chars, chars.Length, 0, 0, 0);
        // Keep the original transcript on Windows installations without this script mapping.
        return count > 0 ? new string(chars, 0, count) : text;
    }

    private sealed class LazyFactory(ModelLibrary? library, string? prompt) : IAsyncDisposable
    {
        private WhisperFactory? factory;
        private WhisperProcessor? processor;
        internal async ValueTask<WhisperProcessor> GetProcessorAsync(CancellationToken token)
        {
            if (processor != null) return processor;
            if (library == null) throw new InvalidOperationException("请先选择本地转写模型。");
            var path = await library.VerifiedPathAsync(library.Selected, token);
            token.ThrowIfCancellationRequested();
            // Prefer the native runtime extracted from the same verified plugin archive.
            RuntimeOptions.LibraryPath ??= typeof(WhisperFactory).Assembly.Location;
            factory = WhisperFactory.FromPath(path);
            var builder = factory.CreateBuilder().WithLanguageDetection();
            if (!string.IsNullOrWhiteSpace(prompt)) builder.WithPrompt(prompt);
            return processor = builder.Build();
        }
        public async ValueTask DisposeAsync()
        {
            try { if (processor != null) await processor.DisposeAsync(); }
            finally { factory?.Dispose(); }
        }
    }

    // Cut at the middle of the quietest 200 ms, leaving at least five seconds for the next pass.
    private static int FindPause(ReadOnlySpan<float> samples)
    {
        const int radius = SampleRate / 10;
        var cut = samples.Length - 5 * SampleRate;
        var minimum = double.PositiveInfinity;
        for (int center = cut; center >= samples.Length - 15 * SampleRate; center -= radius)
        {
            double energy = 0;
            foreach (var sample in samples.Slice(center - radius, 2 * radius)) energy += sample * sample;
            if (energy >= minimum) continue;
            cut = center;
            minimum = energy;
            if (energy == 0) break;
        }
        return cut;
    }
}
