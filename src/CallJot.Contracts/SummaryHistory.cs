namespace CallJot.Plugins;

public sealed record SummaryRevision(Guid Id, Guid VersionId, DateTimeOffset Created, string Template, string Model, string Text);

public interface ISummaryStore
{
    void SaveSummary(SummaryRevision value);
    SummaryRevision[] Summaries(Guid versionId);
    void DeleteSummary(Guid versionId, Guid summaryId);
}

public interface ISummaryGenerator
{
    Task<SummaryRevision?> GenerateAsync(TranscriptVersion version, CancellationToken token);
}
