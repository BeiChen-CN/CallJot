using System.Globalization;
using System.IO;
using System.Text;
using CallJot.Plugins;

namespace CallJot.Storage;

internal static class TranscriptExport
{
    internal static string Format(RecordingFile file, TranscriptVersion version, string extension,
        IReadOnlyDictionary<TimeSpan, string>? notes = null) =>
        extension.ToLowerInvariant() switch
        {
            ".md" => Markdown(file, version, notes),
            ".vtt" => Subtitles(file, version, true),
            ".srt" => Subtitles(file, version, false),
            _ => throw new ArgumentException("仅支持 Markdown、VTT 和 SRT 格式。", nameof(extension))
        };

    private static string Markdown(RecordingFile file, TranscriptVersion version, IReadOnlyDictionary<TimeSpan, string>? notes)
    {
        var output = new StringBuilder("# 通话记录\n\n- 文件：");
        AppendMarkdown(output, file.Name);
        output.Append("\n- 联系人：");
        AppendMarkdown(output, file.Contact ?? "—");
        output.Append("\n- 来源：");
        AppendMarkdown(output, file.Source);
        output.Append("\n- 录制时间：").Append(file.Created.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        output.Append("\n- 时长：").Append(file.Duration);
        output.Append("\n- 转写时间：").Append(version.Created.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        output.Append("\n- 转写模型：");
        AppendMarkdown(output, Path.IsPathFullyQualified(version.Model) ? Path.GetFileName(version.Model) : version.Model);
        output.Append("\n\n## 摘要\n\n");
        AppendMarkdown(output, version.Summary ?? "暂无摘要");
        output.Append("\n\n## 时间书签\n\n");
        if (file.Bookmarks.Length == 0)
            output.Append("暂无书签\n");
        foreach (var bookmark in file.Bookmarks.Order())
        {
            AppendTime(output.Append("- "), bookmark.Ticks / TimeSpan.TicksPerMillisecond, '.');
            if (notes?.TryGetValue(bookmark, out string? note) == true) AppendMarkdown(output.Append(' '), note);
            output.Append('\n');
        }

        output.Append("\n## 逐字稿\n\n");
        if (version.Lines.Length == 0)
        {
            AppendMarkdown(output, version.Text);
            output.Append('\n');
        }
        foreach (var line in version.Lines.OrderBy(line => line.StartMs))
        {
            output.Append("- ");
            if (line.Precision is TimingPrecision.Segment or TimingPrecision.Chunk && line.StartMs >= 0 && line.EndMs > line.StartMs)
            {
                if (line.Precision == TimingPrecision.Chunk)
                    output.Append("分块时间 ");
                AppendTime(output, line.StartMs, '.').Append(" – ");
                AppendTime(output, line.EndMs, '.').Append(' ');
            }
            var speaker = line.Speaker(file.Contact);
            if (speaker.Length > 0)
            {
                AppendMarkdown(output, speaker);
                output.Append('：');
            }
            AppendMarkdown(output, line.Text);
            if (line.Favorite) output.Append(" **[收藏]**");
            if (line.Annotation is { Length: > 0 } annotation) AppendMarkdown(output.Append(" · 批注："), annotation);
            output.Append('\n');
        }
        return output.ToString();
    }

    private static void AppendMarkdown(StringBuilder output, string text)
    {
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            switch (c)
            {
                case '\n': output.Append("<br>"); break;
                case '&': output.Append("&amp;"); break;
                case '<': output.Append("&lt;"); break;
                case '>': output.Append("&gt;"); break;
                default:
                    if (char.IsAscii(c) && !char.IsAsciiLetterOrDigit(c) && !char.IsWhiteSpace(c))
                        output.Append('\\');
                    output.Append(c);
                    break;
            }
        }
    }

    private static string Subtitles(RecordingFile file, TranscriptVersion version, bool vtt)
    {
        var output = new StringBuilder(vtt ? "WEBVTT\n\n" : "");
        var separator = vtt ? '.' : ',';
        var index = 0;
        foreach (var line in version.Lines.OrderBy(line => line.StartMs))
        {
            if (string.IsNullOrWhiteSpace(line.Text))
                continue;
            if (line.Precision != TimingPrecision.Segment || line.StartMs < 0 || line.EndMs <= line.StartMs)
                throw new InvalidDataException("部分语句缺少有效的逐句起止时间，仅有分块时间或时间未知时无法导出字幕。请改用 Markdown。");

            output.Append(++index).Append('\n');
            AppendTime(output, line.StartMs, separator).Append(" --> ");
            AppendTime(output, line.EndMs, separator).Append('\n');
            var speaker = line.Speaker(file.Contact);
            if (speaker.Length > 0)
            {
                AppendCueText(output, speaker, vtt);
                output.Append('：');
            }
            AppendCueText(output, line.Text, vtt);
            output.Append("\n\n");
        }
        if (index == 0)
            throw new InvalidDataException("没有带逐句起止时间的转写内容，无法导出字幕。请改用 Markdown。");
        return output.ToString();
    }

    private static void AppendCueText(StringBuilder output, string text, bool vtt)
    {
        // A blank line ends a cue. Keep nonempty lines and escape markup, including literal timing arrows.
        var first = true;
        foreach (var part in text.AsSpan().EnumerateLines())
        {
            if (part.IsWhiteSpace())
                continue;
            if (!first)
                output.Append('\n');
            first = false;
            foreach (var c in part.Trim())
            {
                switch (c)
                {
                    case '&': output.Append("&amp;"); break;
                    case '<': output.Append("&lt;"); break;
                    case '>': output.Append("&gt;"); break;
                    case '{' when !vtt: output.Append("&#123;"); break;
                    case '}' when !vtt: output.Append("&#125;"); break;
                    case '\0': output.Append('\uFFFD'); break;
                    default: output.Append(c); break;
                }
            }
        }
    }

    private static StringBuilder AppendTime(StringBuilder output, long ms, char separator) =>
        output.Append(CultureInfo.InvariantCulture, $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}{separator}{ms % 1000:000}");
}
