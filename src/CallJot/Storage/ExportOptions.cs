using System.Text.RegularExpressions;
using CallJot.Plugins;

namespace CallJot.Storage;

internal sealed record ExportOptions
{
    internal bool Metadata { get; init; } = true;
    internal bool IncludeSummary { get; init; } = true;
    internal bool IncludeNotes { get; init; } = true;
    internal bool IncludeBookmarks { get; init; } = true;
    internal bool IncludeImages { get; init; }
    internal bool Transcript { get; init; } = true;
    internal bool SpeakerLabels { get; init; } = true;
    internal long FromMs { get; init; }
    internal long? ToMs { get; init; }
    internal IReadOnlySet<string>? Speakers { get; init; }
    internal bool MaskNumbers { get; init; }
    internal string CustomWords { get; init; } = "";
    internal bool Partial => FromMs != 0 || ToMs.HasValue || Speakers != null;
    internal bool Contains(long ms) => ms >= FromMs && (!ToMs.HasValue || ms < ToMs.Value);
    internal bool Allows(TranscriptLine line, string? contact) =>
        (Speakers == null || Speakers.Contains(line.Speaker(contact))) &&
        (FromMs == 0 && !ToMs.HasValue || line.Precision != TimingPrecision.Unknown && line.EndMs > FromMs && (!ToMs.HasValue || line.StartMs < ToMs.Value));
}

internal sealed class ExportMask
{
    private static readonly Regex Numbers = new(@"(?<![0-9])(?:[0-9]{17}[0-9Xx]|[0-9]{13,19}|(?:\+?86[ \-]?)?1[3-9][0-9][ \-]?[0-9]{4}[ \-]?[0-9]{4}|(?:\+?86[ \-]?)?0[0-9]{2,3}[ \-]?[0-9]{7,8}|[0-9]{4}(?:[ \-][0-9]{4}){2,3}[ \-][0-9]{1,4})(?![0-9Xx])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly bool mask;
    private readonly string[] words;
    internal ExportMask(ExportOptions options)
    {
        mask = options.MaskNumbers;
        words = options.CustomWords.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(w => w.Length).ToArray();
    }
    internal string Apply(string text)
    {
        if (mask) text = Numbers.Replace(text, "【已遮蔽】");
        foreach (string word in words) text = text.Replace(word, "【已遮蔽】", StringComparison.OrdinalIgnoreCase);
        return text;
    }
}
