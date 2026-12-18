using System.Runtime.InteropServices;
using CallJot.Plugins;
using Whisper.net;
using static CallJot.Transcription.TranscriptionAudio;

namespace CallJot.Transcription;

internal sealed class LocalTranscriber(ModelLibrary? models = null, IInferenceBackendFactory? backends = null)
{
    internal async Task<string> RecognizeIntervalAsync(string path, TranscriptLine line, CancellationToken token)
    {
        await using var session = new InferenceSession(models, backends, null, null);
        using var reader = Open(path);
        return await ReadIntervalAsync(reader, session, line, token);
    }

    internal async Task<TranscriptLine[]> TranslateIntervalsAsync(string path, TranscriptLine[] lines, CancellationToken token)
    {
        await using var session = new InferenceSession(models, backends, null, null);
        using var reader = Open(path);
        for (int i = 0; i < lines.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string text = await ReadIntervalAsync(reader, session, lines[i], token, translate: true);
            lines[i] = lines[i] with { Text = lines[i].Text + "\n" + (text.Length == 0 ? "（未识别译文）" : text) };
        }
        return lines;
    }

    private static async Task<string> ReadIntervalAsync(NAudio.Wave.WaveStream reader, InferenceSession session, TranscriptLine line, CancellationToken token, bool translate = false)
    {
        if (line.Precision != TimingPrecision.Segment || line.StartMs < 0 || line.EndMs <= line.StartMs || line.EndMs - line.StartMs > 90000)
            throw new InvalidDataException("需要不超过 90 秒且有准确时间范围的分句。");
        reader.CurrentTime = TimeSpan.FromMilliseconds(line.StartMs);
        var input = SpeechSamples(reader, line.Channel);
        var samples = new float[(line.EndMs - line.StartMs) * 16];
        int read = 0;
        while (read < samples.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(samples.AsSpan(read));
            if (count == 0) break;
            read += count;
        }
        if (!samples.AsSpan().ContainsAnyExcept(0f)) return "";
        async Task<string> Recognize()
        {
            var processor = await session.GetProcessorAsync(token);
            var output = new System.Text.StringBuilder();
            await foreach (var segment in processor.ProcessAsync(samples.AsMemory(0, read), token, translate)) output.Append(segment.Text);
            return Simplify(output.ToString().Trim());
        }
        try { return await Recognize(); }
        catch (Exception e) when (session.CanRetryOnCpu(e)) { await session.SwitchToCpuAsync(); return await Recognize(); }
    }

    internal async Task CaptionAsync(IAsyncEnumerable<float[]> audio, IProgress<string> display, CancellationToken token,
        bool bilingual = false)
    {
        await using var session = new InferenceSession(models, backends, null, null);
        // The caller has already enabled live captions. Load while the first block is being captured.
        try { await session.GetProcessorAsync(token); }
        catch (Exception error) when (session.CanRetryOnCpu(error))
        {
            await session.SwitchToCpuAsync();
            await session.GetProcessorAsync(token);
        }
        async Task<(string Text, bool English)> Decode(float[] samples, bool translate)
        {
            async Task<(string, bool)> Read()
            {
                var processor = await session.GetProcessorAsync(token);
                var text = new System.Text.StringBuilder();
                bool english = true;
                await foreach (var part in processor.ProcessAsync(samples, token, translate))
                {
                    text.Append(part.Text);
                    english &= part.Language == "en";
                }
                return (Simplify(text.ToString().Trim()), english);
            }
            try { return await Read(); }
            catch (Exception error) when (session.CanRetryOnCpu(error)) { await session.SwitchToCpuAsync(); return await Read(); }
        }
        await foreach (var samples in audio.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            var original = await Decode(samples, false);
            token.ThrowIfCancellationRequested();
            if (original.Text.Length == 0) continue;
            display.Report(original.Text);
            token.ThrowIfCancellationRequested();
            if (!bilingual || original.English) continue;
            var translated = await Decode(samples, true);
            token.ThrowIfCancellationRequested();
            display.Report(original.Text + "\n" + (translated.Text.Length == 0 ? "（暂无译文）" : translated.Text));
        }
    }

    internal async Task<string> TranscribeAsync(string path, IProgress<int> progress, CancellationToken cancellationToken,
        string? prompt = null, Action<string>? status = null)
    {
        var lines = await TranscribeTimelineAsync(path, false, progress, cancellationToken, prompt, status);
        return TranscriptQueue.Format(lines, null);
    }

    internal async Task<TranscriptLine[]> TranscribeTimelineAsync(string path, bool split, IProgress<int> progress,
        CancellationToken cancellationToken, string? prompt = null, Action<string>? status = null, ChunkSession? chunks = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(0);
        using var reader = Open(path);
        await using var session = new InferenceSession(models, backends, prompt, status);
        var lines = new List<TranscriptLine>();
        var estimatedSamples = EstimatedSamples(reader);
        var totalWork = Math.Max(1, estimatedSamples * (split ? 2 : 1));
        var samples = new float[Math.Clamp(estimatedSamples + SampleRate, 20 * SampleRate, 90 * SampleRate)];
        int lastPercent = 0;
        int ordinal = 0;

        void ReportPosition(long position)
        {
            var percent = (int)Math.Min(99, position * 100 / totalWork);
            if (percent <= lastPercent) return;
            lastPercent = percent;
            progress.Report(percent);
        }

        await TranscribeChannelAsync(split ? SpeechChannel.Remote : SpeechChannel.Mixed, 0);
        if (split)
        {
            ReportPosition(estimatedSamples);
            cancellationToken.ThrowIfCancellationRequested();
            reader.Position = 0;
            await TranscribeChannelAsync(SpeechChannel.Microphone, estimatedSamples);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var timeline = lines.OrderBy(line => line.StartMs).ToArray();
        progress.Report(100);
        return timeline;

        async Task TranscribeChannelAsync(SpeechChannel channel, long completed)
        {
            var source = SpeechSamples(reader, channel, chunks?.Normalize == true, chunks?.Denoise == true);
            long offset = 0;
            int buffered = 0;

            async ValueTask AppendChunkAsync(ReadOnlyMemory<float> audio, int start, int length)
            {
                const long ticksPerSample = TimeSpan.TicksPerSecond / SampleRate;
                var origin = (offset + start) * ticksPerSample;
                var processor = await session.GetProcessorAsync(cancellationToken);
                await foreach (var segment in processor.ProcessAsync(audio, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (chunks != null) await chunks.Control.WaitAsync(cancellationToken);
                    var text = segment.Text.Trim();
                    if (text.Length != 0)
                    {
                        lines.Add(new TranscriptLine((origin + segment.Start.Ticks) / TimeSpan.TicksPerMillisecond,
                            (origin + segment.End.Ticks) / TimeSpan.TicksPerMillisecond, Simplify(text),
                            channel, TimingPrecision.Segment));
                    }
                    if (text.Length > 0) chunks?.Preview.Report(text);
                    ReportPosition(completed + offset + Math.Min(length, start + segment.End.Ticks / ticksPerSample));
                }
            }

            while (true)
            {
                if (chunks != null) await chunks.Control.WaitAsync(cancellationToken);
                while (buffered < samples.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = source.Read(samples.AsSpan(buffered, Math.Min(4096, samples.Length - buffered)));
                    if (read == 0) break;
                    buffered += read;
                }

                var length = buffered == samples.Length ? FindPause(samples) : buffered;
                // Keep context for detection, retaining the skipped silence in the recording time.
                var first = samples.AsSpan(0, length).IndexOfAnyExcept(0f);
                int before = lines.Count;
                bool cached = false;
                if (length > 0 && chunks != null && chunks.Completed.TryGetValue(ordinal, out var previous))
                {
                    lines.AddRange(previous);
                    cached = true;
                }
                else if (first >= 0)
                {
                    var start = Math.Max(0, first - SampleRate / 4);
                    var last = samples.AsSpan(0, length).LastIndexOfAnyExcept(0f);
                    var end = Math.Min(length, last + 1 + SampleRate / 4);
                    var audio = samples.AsMemory(start, end - start);
                    var checkpoint = lines.Count;
                    try { await AppendChunkAsync(audio, start, length); }
                    catch (Exception error) when (session.CanRetryOnCpu(error))
                    {
                        // Roll back only the failed slice, keeping earlier channels and progress.
                        lines.RemoveRange(checkpoint, lines.Count - checkpoint);
                        await session.SwitchToCpuAsync();
                        cancellationToken.ThrowIfCancellationRequested();
                        status?.Invoke("GPU 加速失败，切换至 CPU 转写");
                        await AppendChunkAsync(audio, start, length);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (length > 0 && chunks != null && !cached) chunks.Save(ordinal, lines.GetRange(before, lines.Count - before).ToArray());
                ordinal++;
                offset += length;
                if (length == buffered) break;
                ReportPosition(completed + offset);
                buffered -= length;
                samples.AsSpan(length, buffered).CopyTo(samples);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (offset == 0) throw new InvalidDataException("文件中没有可读取的音频。");
        }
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

    private sealed class InferenceSession(ModelLibrary? library, IInferenceBackendFactory? backends, string? prompt, Action<string>? status) : IAsyncDisposable
    {
        private IInferenceBackend? processor;
        private bool? useGpu;

        internal async ValueTask<IInferenceBackend> GetProcessorAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (processor != null) return processor;
            if (backends == null)
            {
                if (library == null) throw new InvalidOperationException("请先选择本地转写模型。");
                var path = await library.VerifiedPathAsync(library.Selected, token);
                token.ThrowIfCancellationRequested();
                await library.PrepareBackendAsync(token, status);
                backends = new WhisperBackendFactory(path, library.CudaReserveMiB);
            }
            if (useGpu == null)
            {
                useGpu = backends.SupportsGpu;
                if (!useGpu.Value && library?.Preferred is { } requested)
                    status?.Invoke($"{requested.Name} 未能加载，请检查驱动和依赖。当前使用 CPU。");
                else if (useGpu.Value && backends.CpuReason() is { } reason)
                {
                    useGpu = false;
                    status?.Invoke(reason);
                }
            }
            token.ThrowIfCancellationRequested();
            return processor = backends.Create(useGpu.Value, prompt);
        }

        // Only model initialization after verification and native encode/cache/decode failures qualify.
        internal bool CanRetryOnCpu(Exception error) => useGpu == true && error is
            WhisperModelLoadException or WhisperProcessingException { ErrorCode: >= -9 and <= -6 };

        internal async ValueTask SwitchToCpuAsync()
        {
            useGpu = false;
            var failed = processor;
            processor = null;
            if (failed != null) await failed.DisposeAsync();
        }

        public ValueTask DisposeAsync() => processor?.DisposeAsync() ?? ValueTask.CompletedTask;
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
