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
    IAsyncEnumerable<SegmentData> ProcessAsync(ReadOnlyMemory<float> audio, CancellationToken token, bool translate = false);
}

internal sealed class WhisperBackendFactory(string path, int reserveMiB) : IInferenceBackendFactory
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
        return new Backend(factory, prompt);
    }

    // Both processors use the same model context. InferenceSession drives them sequentially.
    private sealed class Backend(WhisperFactory factory, string? prompt) : IInferenceBackend
    {
        private WhisperProcessor? transcription, translation;

        public IAsyncEnumerable<SegmentData> ProcessAsync(ReadOnlyMemory<float> audio, CancellationToken token, bool translate = false)
        {
            token.ThrowIfCancellationRequested();
            ref var processor = ref (translate ? ref translation : ref transcription);
            if (processor == null)
            {
                var builder = factory.CreateBuilder().WithLanguageDetection();
                if (translate) builder.WithTranslate();
                if (!string.IsNullOrWhiteSpace(prompt)) builder.WithPrompt(prompt);
                processor = builder.Build();
            }
            return processor.ProcessAsync(audio, token);
        }

        public async ValueTask DisposeAsync()
        {
            try { if (translation != null) await translation.DisposeAsync(); }
            finally
            {
                try { if (transcription != null) await transcription.DisposeAsync(); }
                finally { factory.Dispose(); }
            }
        }
    }
}
