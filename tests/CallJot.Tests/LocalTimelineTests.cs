using System.Runtime.CompilerServices;
using CallJot.Plugins;
using CallJot.Transcription;
using NAudio.Wave;
using Whisper.net;

namespace CallJot.Tests;

[TestClass]
public class LocalTimelineTests
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly ProgressLog progress = new();

    [TestCleanup]
    public void Cleanup() => directory.Delete(true);

    [TestMethod]
    public async Task IntervalOnlyProcessesTheRequestedChannelAndPreservesSilentRange()
    {
        var path = Stereo(16000, i => i >= 8000 && i < 16000 ? 16384 : 0, _ => -8192);
        var factory = new Factory((_, audio) =>
        {
            Assert.AreEqual(8000, audio.Length);
            Assert.AreEqual(.5f, audio.Span[0], .001f);
            Assert.AreEqual(.5f, audio.Span[^1], .001f);
            return new[] { Segment("重转", 0, 500) };
        });
        var transcriber = new LocalTranscriber(backends: factory);
        var line = new TranscriptLine(500, 1000, "旧", SpeechChannel.Remote, TimingPrecision.Segment);
        Assert.AreEqual("重转", await transcriber.RecognizeIntervalAsync(path, line, default));
        Assert.AreEqual("", await transcriber.RecognizeIntervalAsync(path, line with { StartMs = 0, EndMs = 500 }, default));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => transcriber.RecognizeIntervalAsync(path,
            line with { Precision = TimingPrecision.Chunk }, default));
    }

    [TestMethod]
    public async Task SplitKeepsIndependentLeadingSilenceAndOverlappingSpeechInTimeOrder()
    {
        var path = Stereo(16000, frame => frame >= 20000 ? 16384 : 0, frame => frame >= 8000 ? -8192 : 0);
        var factory = new Factory((_, audio) =>
        {
            // Each voice keeps 250 ms of its own leading silence for language detection.
            Assert.AreEqual(4000, audio.Span.IndexOfAnyExcept(0f));
            return audio.Span[4000] > 0
                ? new[] { Segment(" 會議 ", 273, 833) }
                : new[] { Segment("开场", 255, 1295), Segment("  ", 1350, 1450) };
        });

        var lines = await new LocalTranscriber(backends: factory).TranscribeTimelineAsync(path, true, progress, default);

        Assert.HasCount(2, lines);
        Assert.AreEqual((SpeechChannel.Microphone, 505L, 1545L, "开场"),
            (lines[0].Channel, lines[0].StartMs, lines[0].EndMs, lines[0].Text));
        Assert.AreEqual((SpeechChannel.Remote, 1273L, 1833L, "会议"),
            (lines[1].Channel, lines[1].StartMs, lines[1].EndMs, lines[1].Text));
        Assert.IsTrue(lines.All(line => line.Precision == TimingPrecision.Segment));
        Assert.HasCount(1, factory.Attempts);
        Assert.AreEqual(2, factory.Slices);
        Assert.AreEqual(100, progress.Values[^1]);
        CollectionAssert.AreEqual(progress.Values.Distinct().Order().ToArray(), progress.Values);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SilentSideStaysSilentAfterResampling(bool silentLeft)
    {
        var path = Stereo(48000, _ => silentLeft ? 0 : 16384, _ => silentLeft ? -8192 : 0);
        var factory = new Factory((_, audio) =>
        {
            Assert.IsLessThanOrEqualTo(2, Math.Abs(audio.Length - 32000));
            Assert.AreEqual(silentLeft ? -0.25f : 0.5f, audio.Span[16000], 0.001f);
            return new[] { Segment("有声音", 314, 760) };
        });

        var lines = await new LocalTranscriber(backends: factory).TranscribeTimelineAsync(path, true, progress, default);

        Assert.AreEqual(1, factory.Slices);
        Assert.HasCount(1, lines);
        Assert.AreEqual(silentLeft ? SpeechChannel.Microphone : SpeechChannel.Remote, lines[0].Channel);
        Assert.AreEqual(314L, lines[0].StartMs);
    }

    [TestMethod]
    public async Task OrdinaryStereoIsMixedOnceWithoutSpeakerLabels()
    {
        var factory = new Factory((_, audio) =>
        {
            Assert.AreEqual(0.125f, audio.Span[8000], 0.001f);
            return new[] { Segment("一起", 125, 625) };
        });
        var path = Stereo(16000, _ => 16384, _ => -8192);
        var lines = await new LocalTranscriber(backends: factory).TranscribeTimelineAsync(path, false, progress, default);

        Assert.AreEqual(1, factory.Slices);
        Assert.HasCount(1, lines);
        Assert.AreEqual((SpeechChannel.Mixed, 125L, 625L), (lines[0].Channel, lines[0].StartMs, lines[0].EndMs));
    }

    [TestMethod]
    public async Task FullySilentChunkAndTrimmedTailBothCountTowardAbsoluteTime()
    {
        var path = Path.Combine(directory.FullName, "late.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
        {
            var second = new byte[32000];
            for (int i = 0; i < 88; i++) writer.Write(second);
            Array.Fill(second, (byte)1);
            writer.Write(second);
            writer.Write(second);
        }

        var factory = new Factory((_, _) => new[] { Segment("稍后", 273, 995) });
        var lines = await new LocalTranscriber(backends: factory).TranscribeTimelineAsync(path, false, progress, default);

        Assert.AreEqual(1, factory.Slices);
        Assert.HasCount(1, lines);
        Assert.AreEqual((88023L, 88745L), (lines[0].StartMs, lines[0].EndMs));
    }

    [TestMethod]
    public async Task ExplicitSplitRejectsMonoEvenForSilence()
    {
        var path = Path.Combine(directory.FullName, "mono.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
            writer.Write(new byte[32000]);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            new LocalTranscriber().TranscribeTimelineAsync(path, true, progress, default));
        Assert.DoesNotContain(100, progress.Values);
    }

    [TestMethod]
    public async Task GpuReplayRemovesOnlyPartialMicrophoneResultsEvenWithIdenticalSpeech()
    {
        IEnumerable<SegmentData> Decode(bool gpu, ReadOnlyMemory<float> audio)
        {
            bool microphone = audio.Span[8000] < 0;
            yield return Segment("收到", 215, 750);
            if (gpu && microphone) throw new WhisperProcessingException(-8);
        }

        var factory = new Factory(Decode);
        var path = Stereo(16000, _ => 16384, _ => -8192);
        var lines = await new LocalTranscriber(backends: factory).TranscribeTimelineAsync(path, true, progress, default);

        CollectionAssert.AreEqual(new[] { true, false }, factory.Attempts);
        Assert.AreEqual(3, factory.Slices);
        CollectionAssert.AreEquivalent(new[] { SpeechChannel.Remote, SpeechChannel.Microphone },
            lines.Select(line => line.Channel).ToArray());
        Assert.IsTrue(lines.All(line => line.Text == "收到" && line.StartMs == 215 && line.EndMs == 750));
        Assert.AreNotEqual(lines[0].Id, lines[1].Id);
    }

    private string Stereo(int rate, Func<int, int> left, Func<int, int> right)
    {
        var path = Path.Combine(directory.FullName, "stereo.wav");
        using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 2));
        var pcm = new short[rate * 4];
        for (int frame = 0; frame < rate * 2; frame++)
        {
            pcm[2 * frame] = (short)left(frame);
            pcm[2 * frame + 1] = (short)right(frame);
        }
        writer.WriteSamples(pcm, 0, pcm.Length);
        return path;
    }

    private static SegmentData Segment(string text, int start, int end) => new(text, TimeSpan.FromMilliseconds(start),
        TimeSpan.FromMilliseconds(end), 0, 0, 0, 0, "zh", []);

    [TestMethod]
    public void AnonymousGroupingKeepsUncertainIntervalsUnknownAndNeverOverwritesNames()
    {
        string path = Stereo(16000, i => (int)(9000 * Math.Sin(2 * Math.PI * 300 * i / 16000)), _ => 0);
        var file = CallJot.Storage.RecordingStore.Read(new FileInfo(path));
        var main = new TranscriptLine(0, 1100, "一", SpeechChannel.Remote, TimingPrecision.Segment);
        var shortLine = new TranscriptLine(1200, 1300, "二", SpeechChannel.Remote, TimingPrecision.Segment);
        var named = shortLine with { Id = Guid.NewGuid(), DisplayName = "已确认" };
        var draft = new TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.Now, "Base", "一二", [main, shortLine, named]);
        var result = SpeakerGroups.Analyze(file, draft, default);
        Assert.AreEqual("说话人 1", result[main.Id]);
        Assert.AreEqual("未知", result[shortLine.Id]);
        Assert.IsFalse(result.ContainsKey(named.Id));
    }

    [TestMethod]
    public void ASecondIndependentIntervalCanResolveAnUncertainVoiceButOverlapsCannot()
    {
        var path = Path.Combine(directory.FullName, "mixed.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
        {
            var samples = new float[4 * 16000];
            for (int i = 0; i < samples.Length; i++)
            {
                double angle = 2 * Math.PI * i / 16000;
                // Both tones sit at the same offset within their six-bin spectral bands.
                samples[i] = (float)(.3 * Math.Sin(312.5 * angle) + (i / 16000 % 2 == 0 ? 0 : .15 * Math.Sin(1250 * angle)));
            }
            writer.WriteSamples(samples, 0, samples.Length);
        }
        var file = CallJot.Storage.RecordingStore.Read(new FileInfo(path));
        var lines = Enumerable.Range(0, 4).Select(i => new TranscriptLine(i * 1000, (i + 1) * 1000, $"句{i}", SpeechChannel.Mixed, TimingPrecision.Segment)).ToArray();
        var draft = new TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.UtcNow, "Base", "", lines);
        var once = SpeakerGroups.Analyze(file, draft with { Lines = lines[..3] }, default);
        Assert.AreEqual("未知", once[lines[1].Id]);
        var overlap = lines[3] with { Id = Guid.NewGuid(), StartMs = 3100, DisplayName = "手动标注" };
        var uncertain = SpeakerGroups.Analyze(file, draft with { Lines = [.. lines, overlap] }, default);
        Assert.AreEqual("未知", uncertain[lines[1].Id]);
        Assert.AreEqual("未知", uncertain[lines[3].Id]);
        Assert.IsFalse(uncertain.ContainsKey(overlap.Id));
        var result = SpeakerGroups.Analyze(file, draft, default);
        CollectionAssert.AreEqual(new[] { "说话人 1", "说话人 2", "说话人 1", "说话人 2" }, lines.Select(l => result[l.Id]).ToArray());
    }

    [TestMethod]
    public async Task EnglishTranslationPreservesOriginalSpeakerTimingAndSilentIntervals()
    {
        string path = Stereo(16000, i => i < 16000 ? 10000 : 0, _ => 0);
        var engine = new LocalTranscriber(backends: new Factory((_, _) => new[] { Segment("Meeting", 0, 150) }));
        var original = new TranscriptLine(0, 1000, "会议", SpeechChannel.Remote, TimingPrecision.Segment) { DisplayName = "小林" };
        var silent = original with { Id = Guid.NewGuid(), StartMs = 1000, EndMs = 2000 };
        var translated = await engine.TranslateIntervalsAsync(path, [original, silent], default);
        Assert.AreEqual(original with { Text = "会议\nMeeting" }, translated[0]);
        Assert.AreEqual(silent with { Text = "会议\n（未识别译文）" }, translated[1]);
    }

    private sealed class Captions : IProgress<string>
    {
        internal List<string> Values { get; } = [];
        public void Report(string value) => Values.Add(value);
    }

    [TestMethod]
    public async Task BilingualModeUsesSameLocalSamplesAndNoImplicitTranslation()
    {
        static async IAsyncEnumerable<float[]> Audio()
        {
            await Task.Yield();
            yield return [0.1f, 0.5f];
        }
        ReadOnlyMemory<float> original = default;
        var source = new Factory((_, data) => { original = data; return new[] { Segment("会议", 0, 1) }; }, data =>
        {
            Assert.AreEqual(original, data);
            return new[] { Segment("Meeting", 0, 1) };
        });
        var captions = new Captions();
        var engine = new LocalTranscriber(backends: source);
        await engine.CaptionAsync(Audio(), captions, default);
        Assert.AreEqual(1, source.Slices);
        await engine.CaptionAsync(Audio(), captions, default, true);
        Assert.AreEqual(3, source.Slices);
        CollectionAssert.AreEqual(new[] { "会议", "会议", "会议\nMeeting" }, captions.Values);
    }

    [TestMethod]
    public async Task EnglishCaptionsAvoidDuplicateTranslationAndGpuTranslationFailureKeepsTheSource()
    {
        static async IAsyncEnumerable<float[]> Audio()
        {
            await Task.Yield();
            yield return [1];
            yield return [2];
        }
        var english = new Factory((_, _) => new[] { new SegmentData("Hello", TimeSpan.Zero, TimeSpan.FromSeconds(1), 0, 0, 0, 0, "en", []) },
            _ => throw new AssertFailedException("English should not require an extra translation"));
        var shown = new Captions();
        await new LocalTranscriber(backends: english).CaptionAsync(Audio(), shown, default, true);
        CollectionAssert.AreEqual(new[] { "Hello", "Hello" }, shown.Values);
        int sourceRuns = 0, translated = 0;
        var source = new Factory((_, _) => new[] { Segment($"句{++sourceRuns}", 0, 100) }, data =>
            ++translated == 1 ? throw new WhisperProcessingException(-8) : new[] { Segment($"Line {data.Span[0]}", 0, 100) });
        shown.Values.Clear();
        await new LocalTranscriber(backends: source).CaptionAsync(Audio(), shown, default, true);
        CollectionAssert.AreEqual(new[] { "句1", "句1\nLine 1", "句2", "句2\nLine 2" }, shown.Values);
        CollectionAssert.AreEqual(new[] { true, false }, source.Attempts);
    }

    [TestMethod]
    public async Task CancelAfterOriginalCaptionDoesNotStartTranslationOrReadAnotherBlock()
    {
        using var stop = new CancellationTokenSource();
        var captions = new StopOnOriginal(stop);
        async IAsyncEnumerable<float[]> Audio()
        {
            await Task.Yield();
            yield return [1];
            Assert.Fail("Cancelled reader advanced to the next block.");
        }
        var engine = new LocalTranscriber(backends: new Factory((_, _) => new[] { Segment("结束", 0, 50) },
            _ => throw new AssertFailedException("Translation started after cancellation.")));
        await Assert.ThrowsAsync<OperationCanceledException>(() => engine.CaptionAsync(Audio(), captions, stop.Token, true));
        Assert.AreEqual("结束", captions.Original);
    }

    private sealed class StopOnOriginal(CancellationTokenSource stop) : IProgress<string>
    {
        internal string? Original { get; private set; }
        public void Report(string text) { Original = text; stop.Cancel(); }
    }

    private sealed class ProgressLog : IProgress<int>
    {
        internal List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

    private sealed class Factory(Func<bool, ReadOnlyMemory<float>, IEnumerable<SegmentData>> decode,
        Func<ReadOnlyMemory<float>, IEnumerable<SegmentData>>? translation = null) : IInferenceBackendFactory
    {
        internal List<bool> Attempts { get; } = [];
        internal int Slices { get; private set; }
        public bool SupportsGpu => true;
        public IInferenceBackend Create(bool useGpu, string? prompt)
        {
            Attempts.Add(useGpu);
            return new Backend((audio, translate) =>
            {
                Slices++;
                return translate && translation != null ? translation(audio) : decode(useGpu, audio);
            });
        }
    }

    private sealed class Backend(Func<ReadOnlyMemory<float>, bool, IEnumerable<SegmentData>> segments) : IInferenceBackend
    {
        public async IAsyncEnumerable<SegmentData> ProcessAsync(ReadOnlyMemory<float> audio,
            [EnumeratorCancellation] CancellationToken token, bool translate = false)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            foreach (var segment in segments(audio, translate)) yield return segment;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
