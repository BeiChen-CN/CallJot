using System.Globalization;
using System.IO;
using System.Text;
using CallJot.Plugins;

namespace CallJot.Storage;

internal static class TranscriptExport
{
    internal static string Format(RecordingFile file, TranscriptVersion version, string extension,
        IReadOnlyDictionary<TimeSpan, string>? notes = null) => Prepare(file, version, extension, new(), notes).Text;

    internal static ExportDocument Prepare(RecordingFile file, TranscriptVersion version, string extension, ExportOptions options,
        IReadOnlyDictionary<TimeSpan, string>? notes = null, Func<TimeSpan, byte[]?>? loadImage = null)
    {
        if (file.MediaId != version.MediaId || file.RecordingId != version.RecordingId) throw new InvalidDataException("录制和转写版本不匹配。");
        if (options.FromMs < 0 || options.ToMs <= options.FromMs) throw new InvalidDataException("请检查导出起止时间。");
        if (options.Partial && version.Lines.Length == 0) throw new InvalidDataException("旧版文字缺少分句，无法筛选。");
        var mask = new ExportMask(options);
        var images = new Dictionary<string, byte[]>();
        var lines = options.Transcript ? version.Lines.Where(l => options.Allows(l, file.Contact)).Select(l => l with
        {
            DisplayName = options.SpeakerLabels ? mask.Apply(l.Speaker(file.Contact)) : "",
            Text = mask.Apply(l.Text), Annotation = options.IncludeNotes && l.Annotation != null ? mask.Apply(l.Annotation) : null,
            Favorite = options.IncludeNotes && l.Favorite
        }).ToArray() : [];
        if (options.Partial && options.Transcript && lines.Length == 0) throw new InvalidDataException("该范围内没有可导出的分句。");
        var selected = version with { Lines = lines, Text = options.Transcript && version.Lines.Length == 0 ? mask.Apply(version.Text) : "",
            Summary = options.IncludeSummary && !options.Partial && version.Summary != null ? mask.Apply(version.Summary) : null };
        string text = extension.ToLowerInvariant() switch
        {
            ".md" or ".docx" or ".pdf" => Markdown(file, selected, notes, options, mask, images, loadImage),
            ".json" or ".csv" => StructuredExport.Format(file, selected, extension),
            ".vtt" => Subtitles(file, selected, true),
            ".srt" => Subtitles(file, selected, false),
            _ => throw new ArgumentException("不支持的导出格式。", nameof(extension))
        };
        return new(text, images);
    }

    private static string Markdown(RecordingFile file, TranscriptVersion version, IReadOnlyDictionary<TimeSpan, string>? notes,
        ExportOptions options, ExportMask mask, Dictionary<string, byte[]> images, Func<TimeSpan, byte[]?>? loadImage)
    {
        var output = new StringBuilder("# 通话记录");
        if (options.Metadata)
        {
            output.Append("\n\n- 文件：");
            AppendMarkdown(output, mask.Apply(file.Name));
            output.Append("\n- 联系人：");
            AppendMarkdown(output, mask.Apply(file.Contact ?? "—"));
            output.Append("\n- 来源：");
            AppendMarkdown(output, mask.Apply(file.Source));
            output.Append("\n- 录制时间：").Append(file.Created.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            output.Append("\n- 时长：").Append(file.Duration);
            output.Append("\n- 转写时间：").Append(version.Created.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            output.Append("\n- 转写模型：");
            AppendMarkdown(output, mask.Apply(Path.IsPathFullyQualified(version.Model) ? Path.GetFileName(version.Model) : version.Model));
        }
        if (options.IncludeSummary && !options.Partial)
        {
            output.Append("\n\n## 摘要\n\n");
            AppendMarkdown(output, version.Summary ?? "暂无摘要");
        }
        if (options.IncludeBookmarks)
        {
            output.Append("\n\n## 时间书签\n\n");
            int count = 0;
            foreach (var bookmark in file.Bookmarks.Order())
            {
                long ms = bookmark.Ticks / TimeSpan.TicksPerMillisecond;
                if (!options.Contains(ms)) continue;
                count++;
                AppendTime(output.Append("- "), ms, '.');
                if (options.IncludeNotes && notes?.TryGetValue(bookmark, out string? note) == true) AppendMarkdown(output.Append(' '), mask.Apply(note));
                output.Append('\n');
                if (!options.IncludeImages) continue;
                var png = loadImage?.Invoke(bookmark);
                if (png == null) { output.Append("  （无可用截图）\n"); continue; }
                string key = $"assets/{bookmark.Ticks}.png";
                images[key] = png;
                output.Append("\n![截图](").Append(key).Append(")\n\n");
            }
            if (count == 0) output.Append("暂无书签\n");
        }
        if (!options.Transcript) return output.ToString();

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

    internal static void AppendMarkdown(StringBuilder output, string text)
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
