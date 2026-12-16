using System.Net;
using System.Text.RegularExpressions;

namespace CallJot.Storage;

internal sealed record ReportBlock(string Text, int Heading = 0, byte[]? Image = null);

internal sealed record ExportDocument(string Text, IReadOnlyDictionary<string, byte[]> Images)
{
    private static readonly Regex Escape = new(@"\\([!-/:-@\[-`{-~])", RegexOptions.NonBacktracking);
    private static readonly Regex ImageLink = new(@"^!\[[^\]]*\]\((assets/[a-zA-Z0-9_-]+\.png)\)$", RegexOptions.NonBacktracking);

    internal IEnumerable<ReportBlock> Blocks()
    {
        using var input = new StringReader(Text);
        while (input.ReadLine() is { } line)
        {
            var match = ImageLink.Match(line);
            if (match.Success)
            {
                yield return Images.TryGetValue(match.Groups[1].Value, out var png)
                    ? new ReportBlock("截图", Image: png) : new ReportBlock("（截图缺失）");
                continue;
            }
            int level = 0;
            while (level < line.Length && level < 6 && line[level] == '#') level++;
            if (level >= line.Length || line[level] != ' ') level = 0;
            string body = level > 0 ? line[(level + 1)..] : line;
            if (body.StartsWith("- ", StringComparison.Ordinal)) body = "• " + body[2..];
            body = body.Replace("<br>", "\n").Replace("**[收藏]**", "[收藏]");
            yield return new(WebUtility.HtmlDecode(Escape.Replace(body, "$1")), level);
        }
    }

    // Removing a link in the editor must also exclude its bytes from the exported directory.
    internal ExportDocument Edited(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("导出内容为空。");
        if (Images.Count == 0) return this with { Text = text };
        var retained = new Dictionary<string, byte[]>();
        using var input = new StringReader(text);
        while (input.ReadLine() is { } line)
        {
            var match = ImageLink.Match(line);
            if (!match.Success) continue;
            string path = match.Groups[1].Value;
            if (!Images.TryGetValue(path, out var png)) throw new InvalidDataException("截图链接已改变，请恢复原链接或移除该行。");
            retained[path] = png;
        }
        return new(text, retained);
    }
}
