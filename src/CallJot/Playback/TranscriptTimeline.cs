using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Playback;

internal sealed class SentenceRow(TranscriptLine line, string? contact)
{
    internal TranscriptLine Line => line;
    public string Time => line.Precision == TimingPrecision.Unknown ? "—" :
        (line.Precision == TimingPrecision.Chunk ? "≈" : "") + RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(line.StartMs));
    public string Speaker { get; } = line.Speaker(contact);
    public string Body => line.Text;
    public string EditLabel => line.Favorite ? "已收藏" : line.Annotation != null ? "有批注" : "编辑";
    public override string ToString() => $"{Time} {Speaker} {Body}";
}

internal sealed class TranscriptTimeline
{
    internal readonly record struct Match(int Index, int Offset);
    internal SentenceRow[] Rows { get; }
    private readonly long[] latestEnd;
    internal TranscriptTimeline(TranscriptVersion version, string? contact)
    {
        Rows = version.Lines.OrderBy(l => l.StartMs).Select(l => new SentenceRow(l, contact)).ToArray();
        if (Rows.Length == 0 && version.Text.Length > 0)
            Rows = version.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(text =>
                new SentenceRow(new(0, 0, text, SpeechChannel.Mixed, TimingPrecision.Unknown), null)).ToArray();
        latestEnd = new long[Rows.Length];
        for (int i = 0; i < Rows.Length; i++) latestEnd[i] = Math.Max(i == 0 ? 0 : latestEnd[i - 1], Rows[i].Line.EndMs);
    }

    internal void ActiveAt(long ms, List<int> active)
    {
        active.Clear();
        int lo = 0, hi = Rows.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Rows[mid].Line.StartMs <= ms) lo = mid + 1; else hi = mid;
        }
        for (int i = lo - 1; i >= 0 && latestEnd[i] > ms; i--)
            if (Rows[i].Line is { Precision: not TimingPrecision.Unknown } line && line.EndMs > ms) active.Add(i);
    }

    internal int Locate(List<Match> matches, Guid? lineId, long? startMs)
    {
        if (lineId.HasValue) return matches.FindIndex(hit => Rows[hit.Index].Line.Id == lineId);
        if (startMs.HasValue)
        {
            int index = matches.FindIndex(hit => Rows[hit.Index].Line.StartMs == startMs);
            if (index >= 0) return index;
        }
        return matches.Count == 0 ? -1 : 0;
    }

    internal List<Match> Find(string query)
    {
        var matches = new List<Match>();
        if (query.Length == 0) return matches;
        for (int i = 0; i < Rows.Length; i++)
        {
            int start = 0;
            while (start < Rows[i].Body.Length)
            {
                int offset = Rows[i].Body.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
                if (offset < 0) break;
                matches.Add(new(i, offset));
                start = offset + query.Length;
            }
        }
        return matches;
    }
}
