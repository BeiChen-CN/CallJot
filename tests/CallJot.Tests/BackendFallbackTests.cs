using System.Runtime.CompilerServices;
using CallJot.Transcription;
using NAudio.Wave;
using Whisper.net;

namespace CallJot.Tests;

[TestClass]
public class BackendFallbackTests
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();

    [TestCleanup]
    public void Cleanup() => directory.Delete(true);

    private string Audio(int seconds = 3)
    {
        var path = Path.Combine(directory.FullName, "audio.wav");
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        var second = new byte[32000];
        Array.Fill(second, (byte)1);
        for (var i = 0; i < seconds; i++) writer.Write(second);
        return path;
    }

    [TestMethod]
    public async Task InsufficientCudaBudgetStartsOnlyCpuAndUsesSamePrompt()
    {
        const long mib = 1L << 20;
        Assert.IsNull(CudaMemory.Check(640 * mib, 128 * mib, 512));
        Assert.IsNull(CudaMemory.Check(null, 128 * mib, 0));
        Assert.IsNotNull(CudaMemory.Check(null, 128 * mib, 512));
        var factory = new Factory(gpu => new Backend(_ => new[] { Segment(gpu ? "不应启动 GPU" : "本机转写", 1) }))
            { Reason = CudaMemory.Check(640 * mib - 1, 128 * mib, 512) };
        var messages = new List<string>();
        var text = await new LocalTranscriber(backends: factory).TranscribeAsync(Audio(), new ProgressLog(), default, "声笺", messages.Add);
        Assert.AreEqual("[00:00:01] 本机转写", text);
        Assert.AreEqual((false, "声笺"), factory.Attempts.Single());
        Assert.Contains("预留 512 MiB", messages.Single());
    }

    [TestMethod]
    public async Task GpuInitializationFailurePreservesPromptAndNotifiesOnce()
    {
        var factory = new Factory(gpu => gpu ? throw new WhisperModelLoadException("GPU") :
            new Backend(_ => new[] { Segment(" 会议 ", 1) }));
        var messages = new List<string>();
        var text = await new LocalTranscriber(backends: factory).TranscribeAsync(
            Audio(), new ProgressLog(), default, "识别热词", messages.Add);

        Assert.AreEqual("[00:00:01] 会议", text);
        CollectionAssert.AreEqual(new[] { (true, "识别热词"), (false, "识别热词") }, factory.Attempts);
        Assert.HasCount(1, messages);
        StringAssert.Contains(messages[0], "CPU");
    }

    [TestMethod]
    public async Task PartialFailureReplaysOnlyCurrentChunkThenKeepsCpuWithOriginalTimeline()
    {
        ReadOnlyMemory<float> failedChunk = default;
        int gpuChunks = 0, cpuChunks = 0;
        IEnumerable<SegmentData> Gpu(ReadOnlyMemory<float> audio)
        {
            if (++gpuChunks == 1)
            {
                yield return Segment("first", 1);
                yield break;
            }
            failedChunk = audio;
            yield return Segment("discard", 50);
            throw new WhisperProcessingException(-8);
        }

        var gpu = new Backend(Gpu);
        var cpu = new Backend(audio =>
        {
            if (++cpuChunks == 1)
            {
                Assert.AreEqual(failedChunk, audio);
                return new[] { Segment("second", 2) };
            }
            return new[] { Segment("third", 1) };
        });
        var factory = new Factory(accelerated =>
        {
            if (accelerated) return gpu;
            Assert.IsTrue(gpu.Disposed);
            return cpu;
        });
        var progress = new ProgressLog();
        // Each cut requires a full 90-second buffer. Two 85-second cuts leave a 10-second tail.
        var text = await new LocalTranscriber(backends: factory).TranscribeAsync(Audio(180), progress, default);

        Assert.AreEqual(string.Join(Environment.NewLine,
            "[00:00:01] first", "[00:01:27] second", "[00:02:51] third"), text);
        Assert.IsTrue(cpu.Disposed);
        Assert.HasCount(2, factory.Attempts);
        Assert.AreEqual(100, progress.Values[^1]);
        CollectionAssert.AreEqual(progress.Values.Distinct().Order().ToArray(), progress.Values);
    }

    [TestMethod]
    public async Task CancellationDuringGpuFailureDoesNotStartCpu()
    {
        using var source = new CancellationTokenSource();
        var backend = new Backend(_ =>
        {
            source.Cancel();
            throw new WhisperProcessingException(-6);
        });
        var factory = new Factory(_ => backend);
        var messages = new List<string>();
        await Assert.ThrowsAsync<OperationCanceledException>(() => new LocalTranscriber(backends: factory)
            .TranscribeAsync(Audio(), new ProgressLog(), source.Token, status: messages.Add));

        Assert.HasCount(1, factory.Attempts);
        Assert.IsTrue(backend.Disposed);
        Assert.IsEmpty(messages);
    }

    [TestMethod]
    public async Task InvalidInputAndBackendCancellationAreNeverRetried()
    {
        var path = Audio();
        async Task RejectAsync<T>(T failure) where T : Exception
        {
            var factory = new Factory(_ => new Backend(_ => throw failure));
            var error = await Assert.ThrowsExactlyAsync<T>(() => new LocalTranscriber(backends: factory)
                .TranscribeAsync(path, new ProgressLog(), default));
            Assert.AreSame(failure, error);
            Assert.HasCount(1, factory.Attempts);
        }

        await RejectAsync(new InvalidDataException());
        await RejectAsync(new OperationCanceledException());
        await RejectAsync(new WhisperProcessingException(-5));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CpuFailureIsFinalRegardlessOfGpuAvailability(bool supportsGpu)
    {
        var factory = new Factory(gpu => new Backend(_ => throw new WhisperProcessingException(gpu ? -7 : -9)), supportsGpu);
        var progress = new ProgressLog();
        var failure = await Assert.ThrowsExactlyAsync<WhisperProcessingException>(() =>
            new LocalTranscriber(backends: factory).TranscribeAsync(Audio(), progress, default));

        Assert.AreEqual(-9, failure.ErrorCode);
        Assert.HasCount(supportsGpu ? 2 : 1, factory.Attempts);
        Assert.DoesNotContain(100, progress.Values);
    }

    private static SegmentData Segment(string text, int start) => new(text, TimeSpan.FromSeconds(start),
        TimeSpan.FromSeconds(start + 1), 0, 0, 0, 0, "zh", []);

    private sealed class ProgressLog : IProgress<int>
    {
        internal List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

    private sealed class Factory(Func<bool, IInferenceBackend> create, bool supportsGpu = true) : IInferenceBackendFactory
    {
        internal List<(bool, string?)> Attempts { get; } = [];
        public bool SupportsGpu => supportsGpu;
        public string? Reason { get; init; }
        public string? CpuReason() => Reason;
        public IInferenceBackend Create(bool useGpu, string? prompt)
        {
            Attempts.Add((useGpu, prompt));
            return create(useGpu);
        }
    }

    private sealed class Backend(Func<ReadOnlyMemory<float>, IEnumerable<SegmentData>> segments) : IInferenceBackend
    {
        internal bool Disposed { get; private set; }
        public async IAsyncEnumerable<SegmentData> ProcessAsync(ReadOnlyMemory<float> audio,
            [EnumeratorCancellation] CancellationToken token, bool translate = false)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            foreach (var segment in segments(audio)) yield return segment;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
