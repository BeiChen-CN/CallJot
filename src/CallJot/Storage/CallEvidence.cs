using CallJot.Plugins;
using System.Text.RegularExpressions;

namespace CallJot.Storage;

internal static class CallEvidence
{
    internal static TranscriptLine[] Find(TranscriptVersion version, string question)
    {
        string clean = Regex.Replace(question.Trim(), "请问|多少|什么|怎么|时候|何时|哪里|几点|哪个|是谁|[的了吗呢？?，。]", " ");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(clean, @"[\p{IsCJKUnifiedIdeographs}]+|[a-zA-Z0-9]+"))
        {
            string part = match.Value;
            if (part.Length < 2) continue;
            if (part[0] < 128 || part.Length == 2) keys.Add(part);
            else for (int i = 1; i < part.Length; i++) keys.Add(part.Substring(i - 1, 2));
        }
        if (keys.Count == 0) return [];
        return version.Lines.Select(line => (line, score: keys.Count(k => line.Text.Contains(k, StringComparison.OrdinalIgnoreCase))))
            .Where(item => item.score >= Math.Max(1, (keys.Count + 2) / 3)).OrderByDescending(item => item.score)
            .ThenBy(item => item.line.StartMs).Take(5).Select(item => item.line).ToArray();
    }
}
