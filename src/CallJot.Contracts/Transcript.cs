using CallJot.Storage;

namespace CallJot.Plugins;

public enum SpeechChannel { Mixed, Remote, Microphone }
public enum TimingPrecision { Segment, Chunk, Unknown }
public sealed record TranscriptLine(long StartMs, long EndMs, string Text, SpeechChannel Channel, TimingPrecision Precision)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Speaker(string? contact) => Channel switch
    {
        SpeechChannel.Remote => string.IsNullOrWhiteSpace(contact) ? "对方" : contact,
        SpeechChannel.Microphone => "我方",
        _ => ""
    };
}

public sealed record TranscriptVersion(Guid Id, Guid RecordingId, Guid MediaId, DateTimeOffset Created,
    string Model, string Text, TranscriptLine[] Lines, string? Summary = null);

public enum JobState { Queued, Running, Waiting, Failed, Cancelled, Complete }
public sealed record TranscriptJob(Guid Id, Guid RecordingId, Guid MediaId, DateTimeOffset Created,
    string Model, bool Automatic, JobState State, int Percent, string? Error, string Fingerprint);

public interface ITranscriptStore
{
    TranscriptJob[] Jobs();
    void SaveJob(TranscriptJob job);
    void SaveChunk(Guid jobId, int index, TranscriptLine[] lines);
    Dictionary<int, TranscriptLine[]> Chunks(Guid jobId);
    void SaveVersion(TranscriptVersion version);
    TranscriptVersion[] Versions(Guid mediaId);
}

public interface ITranscriptHost
{
    ITranscriptStore? Transcripts { get; }
    void RefreshLibrary();
}

public interface ITimelinePlayer
{
    void OpenAt(RecordingFile file, TimeSpan position);
    event Action<Guid, TimeSpan>? PositionChanged;
}

public interface ITranscriptViewer
{
    void OpenTranscript(RecordingFile file, Guid? versionId = null);
}

public interface ILocalCaptions
{
    Task RecognizeAsync(IAsyncEnumerable<float[]> mono16Khz, IProgress<string> display, CancellationToken token);
}

public interface IBackgroundTranscriber
{
    void SetRecording(bool active);
    event Action<RecordingFile, Guid>? Completed;
}

public interface IAutomaticTranscriber
{
    void EnqueueLocal(RecordingFile file);
}
