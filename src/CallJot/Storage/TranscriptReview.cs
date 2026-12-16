using CallJot.Plugins;
using System.Text.RegularExpressions;

namespace CallJot.Storage;

internal static class TranscriptReview
{
    internal static string? Hint(TranscriptLine line)
    {
        if (line.Precision != TimingPrecision.Segment) return "缺少逐句时码";
        if (line.Text.Contains('�') || line.Text.Contains("听不清", StringComparison.Ordinal)) return "疑似未识别内容";
        if (line.Text.Length > 10 && line.Text.Length * 1000L > (line.EndMs - line.StartMs) * 15L) return "相对时长偏长的文字";
        if (Regex.IsMatch(line.Text, @"([\p{L}]{2,8})\1{2,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250))) return "连续重复词";
        return null;
    }

    internal static string SuggestedName(RecordingFile file)
    {
        if (string.IsNullOrWhiteSpace(file.Title)) throw new InvalidOperationException("请先确认录制标题。");
        string name = new Settings.RecordingOptions { Template = "{联系人}" }.FileStem(file.Created.LocalDateTime, file.Title, file.IsVideo);
        if (Regex.IsMatch(name, @"^(CONIN\$|CONOUT\$|COM[¹²³]|LPT[¹²³])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) name = "_" + name;
        string parent = Path.GetDirectoryName(file.Path)!;
        string suffix = Path.GetExtension(file.Path);
        for (int i = 0; ; i++)
        {
            string candidate = name + (i == 0 ? "" : $" ({i})") + suffix;
            if (candidate.Equals(file.Name, StringComparison.OrdinalIgnoreCase) || !Path.Exists(Path.Combine(parent, candidate))) return candidate;
        }
    }
}
