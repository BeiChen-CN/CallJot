using CallJot.Plugins;

namespace CallJot.Transcription;

internal sealed class TranscriptionControl
{
    private readonly object sync = new();
    private TaskCompletionSource? resume;
    internal bool Manual { get; private set; }
    internal bool Recording { get; private set; }
    internal void Set(bool? manual = null, bool? recording = null)
    {
        lock (sync)
        {
            Manual = manual ?? Manual;
            Recording = recording ?? Recording;
            if (Manual || Recording) resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            else { resume?.TrySetResult(); resume = null; }
        }
    }
    internal Task WaitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (sync) return resume?.Task.WaitAsync(token) ?? Task.CompletedTask;
    }
}

internal sealed record ChunkSession(TranscriptionControl Control, IReadOnlyDictionary<int, TranscriptLine[]> Completed,
    Action<int, TranscriptLine[]> Save, IProgress<string> Preview, bool Normalize, bool Denoise);
