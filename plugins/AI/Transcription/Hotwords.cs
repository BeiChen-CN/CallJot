using System.Text;

namespace CallJot.Transcription;

internal static class Hotwords
{
    internal const int MaxTermLength = 64;
    internal const int MaxPromptLength = 512;
    internal const int MaxFileBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Normalize(string text)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new StringBuilder();
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var trimmed = line.Trim();
            if (trimmed.IsEmpty) continue;
            var term = trimmed.ToString().Normalize(NormalizationForm.FormKC).Trim();
            if (term.Length > MaxTermLength)
                throw new ArgumentException($"每个热词最多 {MaxTermLength} 个字符，请分行填写。");
            if (term.Any(char.IsControl))
                throw new ArgumentException("热词中含有控制字符，请检查文本格式。");
            if (!seen.Add(term)) continue;
            if (result.Length > 0) result.Append('\n');
            if (result.Length + term.Length > MaxPromptLength)
                throw new ArgumentException($"去重后的热词含换行最多 {MaxPromptLength} 个字符，请精简词表。");
            result.Append(term);
        }
        return result.ToString();
    }

    internal static string Prompt(string normalized, string extra)
    {
        if (normalized.Length == 0) return extra;
        int separator = extra.Length == 0 ? 0 : 1;
        if (extra.Length > MaxPromptLength - normalized.Length - separator)
            throw new ArgumentException($"热词与转写提示词合计最多 {MaxPromptLength} 个字符，请精简后重试。");
        var words = normalized.Replace('\n', '、');
        return extra.Length == 0 ? words : words + "\n" + extra;
    }

    internal static async Task<string> ImportAsync(string path)
    {
        await using var file = File.OpenRead(path);
        long size = file.Length;
        if (size > MaxFileBytes) throw new ArgumentException($"热词文件不能超过 {MaxFileBytes / 1024} KB。");
        var bytes = new byte[size];
        await file.ReadExactlyAsync(bytes);
        int start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        string text;
        try { text = Utf8.GetString(bytes, start, bytes.Length - start); }
        catch (DecoderFallbackException) { throw new ArgumentException("请使用 UTF-8 编码的 TXT 文件。"); }
        var words = Normalize(text);
        if (words.Length == 0) throw new ArgumentException("文件中没有热词。");
        return words;
    }
}
