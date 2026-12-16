using CallJot.Storage;

namespace CallJot.Plugins;

internal static class TextProcessing
{
    internal static async Task<TranscriptVersion> ApplyAsync(TranscriptVersion original, ITextProcessor processor,
        string? contact, CancellationToken token)
    {
        if (original.Lines.Length == 0) throw new InvalidDataException("当前版本没有分句。");
        var input = original.Lines.Select(l => new TextSegment(l.Id, l.StartMs, l.EndMs, l.Text)).ToArray();
        var output = await processor.ProcessAsync(Array.AsReadOnly(input), token);
        token.ThrowIfCancellationRequested();
        if (output == null || output.Count != input.Length) throw new InvalidDataException("插件改变了分句数量。");
        var lines = original.Lines.ToArray();
        int changed = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var after = output[i];
            if (after.Id != input[i].Id || after.StartMs != input[i].StartMs || after.EndMs != input[i].EndMs ||
                string.IsNullOrWhiteSpace(after.Text) || after.Text.Length > input[i].Text.Length + 4096)
                throw new InvalidDataException("处理器返回的时码或内容不符合要求。");
            if (after.Text == input[i].Text) continue;
            lines[i] = lines[i] with { Text = after.Text };
            changed++;
        }
        return changed == 0 ? original : TranscriptRevision.Revise(original, lines, contact, "空格整理");
    }
}
