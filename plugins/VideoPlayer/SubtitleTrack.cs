using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CallJot.Plugins;

internal sealed class SubtitleTrack
{
    private sealed record Cue(long Start, long End, string Body);
    private readonly Cue[] cues;
    private readonly long[] end;
    private SubtitleTrack(List<Cue> values)
    {
        cues = values.OrderBy(c => c.Start).ToArray();
        end = new long[cues.Length];
        for (int i = 0; i < cues.Length; i++) end[i] = Math.Max(i == 0 ? 0 : end[i - 1], cues[i].End);
    }
    internal static SubtitleTrack Parse(byte[] input)
    {
        if (input.Length > 8 * 1024 * 1024) throw new InvalidDataException("字幕文件超过 8 MB");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(input).TrimStart('\uFEFF').ReplaceLineEndings("\n"); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("请将字幕另存为 UTF-8 后重试。", e); }
        var result = new List<Cue>();
        foreach (var block in Regex.Split(text, @"\n[ \t]*\n", RegexOptions.NonBacktracking))
        {
            var rows = block.Trim().Split('\n');
            if (rows[0] is "WEBVTT" or "STYLE" or "REGION" || rows[0].StartsWith("NOTE", StringComparison.Ordinal) || rows[0].Length == 0) continue;
            int i = rows[0].Contains("-->") ? 0 : 1;
            if (i + 1 >= rows.Length) throw new InvalidDataException("字幕段缺少时间或正文。");
            var time = rows[i].Split("-->", StringSplitOptions.TrimEntries);
            if (time.Length != 2) throw new InvalidDataException("字幕时码格式无效。");
            long from = ParseTime(time[0]), until = ParseTime(time[1].Split(' ')[0]);
            if (until <= from) throw new InvalidDataException("字幕结束时间必须晚于开始时间。");
            string body = WebUtility.HtmlDecode(Regex.Replace(string.Join('\n', rows[(i+1)..]), "<[^>]*>", "", RegexOptions.NonBacktracking));
            result.Add(new(from, until, body));
        }
        if (result.Count == 0) throw new InvalidDataException("字幕为空");
        return new(result);
    }
    private static long ParseTime(string input)
    {
        var match = Regex.Match(input, @"^(?:([0-9]{1,6}):)?([0-5][0-9]):([0-5][0-9])[.,]([0-9]{3})$", RegexOptions.NonBacktracking);
        if (!match.Success) throw new InvalidDataException("无法解析字幕时码。");
        var g = match.Groups;
        return (g[1].Success ? long.Parse(g[1].Value) * 3600000 : 0) + int.Parse(g[2].Value) * 60000 + int.Parse(g[3].Value) * 1000 + int.Parse(g[4].Value);
    }
    internal string At(long ms)
    {
        int low = 0, high = cues.Length;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (end[mid] <= ms) low = mid + 1; else high = mid;
        }
        string? first = null;
        StringBuilder? combined = null;
        for (int i = low; i < cues.Length && cues[i].Start <= ms; i++)
        {
            if (cues[i].End <= ms) continue;
            if (first == null) first = cues[i].Body;
            else (combined ??= new StringBuilder(first)).Append('\n').Append(cues[i].Body);
        }
        return combined?.ToString() ?? first ?? "";
    }
}
