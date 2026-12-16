namespace CallJot.Plugins;

public readonly record struct CallSignal(string Source, bool Visible, bool Readable, bool HasTimer, bool Connected, bool Video);

public interface ICallSignalAdapter
{
    string Describe(CallSignal signal);
}

public readonly record struct TextSegment(Guid Id, long StartMs, long EndMs, string Text);

public interface ITranscriptTranslator
{
    Task<TranscriptLine[]?> TranslateAsync(Storage.RecordingFile file, TranscriptVersion original, CancellationToken token);
}

public interface ISpeakerGrouping
{
    Task<Dictionary<Guid, string>> GroupAsync(Storage.RecordingFile file, TranscriptVersion version, CancellationToken token);
}

public interface ITextProcessor
{
    Task<IReadOnlyList<TextSegment>> ProcessAsync(IReadOnlyList<TextSegment> input, CancellationToken cancellationToken);
}
