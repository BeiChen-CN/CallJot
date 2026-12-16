using CallJot.Plugins;
using System.Text;
using System.Text.Json;

namespace CallJot.Storage;

internal sealed record MapNode(string Text, Guid Line, MapNode[] Children)
{
    public override string ToString() => Text;
}

internal static class CallDrafts
{
    internal static MapNode[] Outline(TranscriptVersion version, IReadOnlyList<Chapter> chapters)
    {
        var timed = version.Lines.Where(l => l.Precision == TimingPrecision.Segment).OrderBy(l => l.StartMs).ToArray();
        var nodes = new List<MapNode>();
        int start = 0;
        for (int i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            if (start >= timed.Length || timed[start].Id != chapter.First.Id) throw new InvalidDataException("章节与当前逐字稿不一致。");
            long end = i + 1 < chapters.Count ? chapters[i + 1].First.StartMs : long.MaxValue;
            var children = new List<MapNode>();
            while (start < timed.Length && timed[start].StartMs < end)
            {
                var line = timed[start++];
                children.Add(new(line.Text, line.Id, []));
            }
            nodes.Add(new(chapter.Title, chapter.First.Id, children.ToArray()));
        }
        return nodes.ToArray();
    }

    internal static string Markdown(TranscriptVersion version, MapNode[] nodes)
    {
        var lines = version.Lines.ToDictionary(l => l.Id);
        var text = new StringBuilder("# 通话思维导图\n");
        void Append(MapNode node, string indent)
        {
            if (!lines.TryGetValue(node.Line, out var line)) throw new InvalidDataException("导图缺少原句。");
            text.Append(indent).Append("- ");
            TranscriptExport.AppendMarkdown(text, node.Text.ReplaceLineEndings(" "));
            text.Append(" · ").AppendLine(RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(line.StartMs)));
            foreach (var child in node.Children) Append(child, indent + "  ");
        }
        foreach (var root in nodes) Append(root, "");
        return text.ToString();
    }

    internal static string Reply(string recipient, string tone, IReadOnlyList<TranscriptLine> selection)
    {
        if (selection.Count == 0) throw new InvalidOperationException("请先选择需要核实的原句。");
        var body = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(recipient)) body.Append(recipient.Trim()).Append('，');
        body.AppendLine(tone switch
        {
            "正式" => "您好。为避免理解偏差，烦请核对以下通话记录：",
            "简短" => "请核对以下内容：",
            _ => "你好，想和你确认一下刚才聊到的几件事："
        });
        foreach (var line in selection) body.Append('「').Append(line.Text.Trim()).AppendLine("」");
        return body.Append(tone == "正式" ? "如有出入，烦请指正。谢谢。" : tone == "简短" ? "有误请更正。" : "有哪里需要补充或调整，麻烦告诉我，谢谢！").ToString();
    }
}

internal sealed partial class LibraryDatabase
{
    internal MapNode[] Outline(TranscriptVersion version)
    {
        lock (Gate)
        {
            using var db = Open();
            using var query = Sql(db, null, "SELECT nodes FROM mind_maps WHERE version_id=@p0", version.Id.ToString("N"));
            return query.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<MapNode[]>(data) ?? [] : CallDrafts.Outline(version, Chapters(version));
        }
    }

    internal void SaveOutline(TranscriptVersion version, MapNode[] nodes) => WriteTranscript((db, tx) =>
    {
        var source = ReadVersions(db, version.MediaId, tx).Single(v => v.Id == version.Id);
        var ids = source.Lines.Where(l => l.Precision == TimingPrecision.Segment).Select(l => l.Id).ToHashSet();
        if (nodes.Any(n => n.Children.Any(child => child.Children.Length != 0)) ||
            nodes.Concat(nodes.SelectMany(n => n.Children)).Any(n => !ids.Contains(n.Line) || string.IsNullOrWhiteSpace(n.Text)))
            throw new InvalidDataException("节点缺少原句或文字。");
        Execute(db, tx, "INSERT OR REPLACE INTO mind_maps VALUES(@p0,@p1)", version.Id.ToString("N"), JsonSerializer.SerializeToUtf8Bytes(nodes));
    });
}
