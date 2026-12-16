using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using CallJot.Plugins;

namespace CallJot.Storage;

internal static class StructuredExport
{
    private const int SchemaVersion = 1;
    private const string EncodingName = "UTF-8";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true
    };

    internal static string Format(RecordingFile file, TranscriptVersion version, string extension)
    {
        if (file.RecordingId != version.RecordingId || file.MediaId != version.MediaId)
            throw new InvalidDataException("录制和转写版本不匹配。");
        if (version.Lines.Length == 0) throw new InvalidDataException("没有可导出的转写分句。");
        return extension.ToLowerInvariant() switch
        {
            ".json" => JsonSerializer.Serialize(new
            {
                SchemaVersion,
                Encoding = EncodingName,
                Rows = version.Lines.Select(Project)
            }, JsonOptions),
            ".csv" => Csv(version.Lines),
            _ => throw new ArgumentException("不支持的导出格式。", nameof(extension))
        };
    }

    // Keep both formats limited to the fields already filtered for this export.
    private readonly record struct Row(long? StartMs, long? EndMs, string Timing, string Speaker,
        string Text, string? Annotation, bool Favorite);

    private static Row Project(TranscriptLine line)
    {
        bool timed = line.Precision is TimingPrecision.Segment or TimingPrecision.Chunk &&
            line.StartMs >= 0 && line.EndMs > line.StartMs;
        return new(timed ? line.StartMs : null, timed ? line.EndMs : null,
            !timed ? "unknown" : line.Precision == TimingPrecision.Chunk ? "estimated" : "segment",
            line.DisplayName ?? "", line.Text, line.Annotation, line.Favorite);
    }

    private static string Csv(TranscriptLine[] lines)
    {
        var output = new StringBuilder("\"schemaVersion\",\"encoding\",\"startMs\",\"endMs\",\"timing\",\"speaker\",\"text\",\"annotation\",\"favorite\"\r\n");
        foreach (var line in lines)
        {
            var row = Project(line);
            output.Append(CultureInfo.InvariantCulture, $"\"{SchemaVersion}\",\"{EncodingName}\",\"{row.StartMs}\",\"{row.EndMs}\",\"{row.Timing}\"");
            AppendCell(output, row.Speaker);
            AppendCell(output, row.Text);
            AppendCell(output, row.Annotation);
            output.Append(row.Favorite ? ",\"true\"\r\n" : ",\"false\"\r\n");
        }
        return output.ToString();
    }

    private static void AppendCell(StringBuilder output, string? value)
    {
        output.Append(",\"");
        if (value != null)
        {
            // Spreadsheets can skip invisible prefixes and evaluate even quoted cells.
            foreach (char c in value)
            {
                if (c is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠' or '\t' or '\r' or '\n')
                {
                    output.Append('\'');
                    break;
                }
                if (!char.IsWhiteSpace(c) && !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format) break;
            }
            output.Append(value.Replace("\"", "\"\""));
        }
        output.Append('"');
    }
}
