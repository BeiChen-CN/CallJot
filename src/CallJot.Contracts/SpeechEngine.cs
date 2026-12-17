namespace CallJot.Plugins;

[Flags]
public enum SpeechFeatures
{
    None = 0, SplitChannels = 1, Cancellation = 2, Captions = 4, EnglishTranslation = 8
}

public sealed record SpeechCapabilities(string Model, IReadOnlyList<string> Languages, TimingPrecision Timing, SpeechFeatures Features)
{
    public bool Supports(SpeechFeatures required) => (Features & required) == required;
}

// Optional on AI plugins. A null result means no verified or locally available model can serve the request.
public interface ILocalSpeechEngine : ILocalCaptions
{
    SpeechCapabilities? Negotiate(SpeechFeatures required);
    Task<string> RecognizeIntervalAsync(Storage.RecordingFile file, TranscriptLine line, CancellationToken token);
}
