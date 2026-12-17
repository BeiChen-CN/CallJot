using Whisper.net;
using Whisper.net.LibraryLoader;

namespace CallJot.Transcription;

internal interface IInferenceBackendFactory
{
    bool SupportsGpu { get; }
    string? CpuReason() => null;
    IInferenceBackend Create(bool useGpu, string? prompt);
}

internal interface IInferenceBackend : IAsyncDisposable
{
    IAsyncEnumerable<SegmentData> ProcessAsync(ReadOnlyMemory<float> audio, CancellationToken token);
}

internal sealed class WhisperBackendFactory(string path, int reserveMiB, bool translate = false) : IInferenceBackendFactory
{
    public bool SupportsGpu
    {
        get
        {
            // Whisper.net discovers runtimes beside its assembly and selects one on first use.
            if (RuntimeOptions.LoadedLibrary == null)
            {
                RuntimeOptions.LibraryPath ??= typeof(WhisperFactory).Assembly.Location;
                _ = WhisperFactory.GetRuntimeInfo();
            }
            return RuntimeOptions.LoadedLibrary is RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12 or RuntimeLibrary.Vulkan;
        }
    }

    public string? CpuReason() => RuntimeOptions.LoadedLibrary is RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12
        ? CudaMemory.Check(CudaMemory.Available(), new FileInfo(path).Length, reserveMiB) : null;

    public IInferenceBackend Create(bool useGpu, string? prompt)
    {
        // The loaded library is shared. Only change the settings of this model context.
        var factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = useGpu });
        try
        {
            var builder = factory.CreateBuilder().WithLanguageDetection();
            if (translate) builder.WithTranslate();
            if (!string.IsNullOrWhiteSpace(prompt)) builder.WithPrompt(prompt);
            return new Backend(factory, builder.Build());
        }
        catch
        {
            factory.Dispose();
            throw;
        }
    }

    private sealed class Backend(WhisperFactory factory, WhisperProcessor processor) : IInferenceBackend
    {
        public IAsyncEnumerable<SegmentData> ProcessAsync(ReadOnlyMemory<float> audio, CancellationToken token) =>
            processor.ProcessAsync(audio, token);

        public async ValueTask DisposeAsync()
        {
            try { await processor.DisposeAsync(); }
            finally { factory.Dispose(); }
        }
    }
}
