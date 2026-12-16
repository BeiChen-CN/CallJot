using CallJot.Plugins;
using CallJot.Settings;
using System.Text;

namespace CallJot.Storage;

internal static class ReportWriter
{
    internal static void Write(string target, ExportDocument document)
    {
        NetworkPolicy.RequireLocal(target);
        string folder = Path.GetDirectoryName(target)!;
        string temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                switch (Path.GetExtension(target).ToLowerInvariant())
                {
                    case ".docx": WordReport.Write(stream, document); break;
                    case ".pdf": PdfReport.Write(stream, document); break;
                    case ".md" when document.Images.Count != 0: throw new InvalidOperationException("有附件的笔记请导出到独立目录。");
                    case ".md": case ".srt": case ".vtt": case ".json": case ".csv":
                        bool bom = Path.GetExtension(target).Equals(".csv", StringComparison.OrdinalIgnoreCase);
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(bom), leaveOpen: true)) writer.Write(document.Text);
                        break;
                    default: throw new InvalidDataException("未知导出类型。");
                }
            }
            File.Move(temp, target, true);
        }
        finally { File.Delete(temp); }
    }

    internal static string Archive(VaultSettings vault, RecordingFile file, TranscriptVersion version, ExportDocument document)
    {
        if (!vault.Enabled || !vault.Valid || !Directory.Exists(vault.Folder)) throw new IOException("请重新选择可用的本机笔记库。");
        string stem = vault.Template.Replace("{日期}", file.Created.ToString("yyyy-MM-dd"))
            .Replace("{时间}", file.Created.ToString("HHmmss")).Replace("{来源}", file.Source);
        if (stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException("模板展开后的名称不可用。");
        stem = stem.Trim().TrimEnd('.') + "-" + version.Id.ToString("N")[..10];
        string target = Path.Combine(vault.Folder, stem);
        string stage = Path.Combine(vault.Folder, ".calljot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            if (document.Images.Count > 0) Directory.CreateDirectory(Path.Combine(stage, "assets"));
            foreach (var (key, bytes) in document.Images)
            {
                if (!key.StartsWith("assets/", StringComparison.Ordinal) || !key.EndsWith(".png", StringComparison.Ordinal) ||
                    !long.TryParse(key.AsSpan(7, key.Length - 11), out long ticks) || ticks < 0)
                    throw new InvalidDataException("无效的截图名称。");
                File.WriteAllBytes(Path.Combine(stage, key), bytes);
            }
            File.WriteAllText(Path.Combine(stage, stem + ".md"), document.Text);
            for (int i = 0; ; i++)
            {
                string destination = i == 0 ? target : $"{target}-{i}";
                try { Directory.Move(stage, destination); return Path.Combine(destination, stem + ".md"); }
                catch (IOException) when (Path.Exists(destination)) { }
            }
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }
}
