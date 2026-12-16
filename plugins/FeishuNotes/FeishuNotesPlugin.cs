using System.Text.Json;

namespace CallJot.Plugins;

public sealed class FeishuNotesPlugin : NoteSync
{
    public FeishuNotesPlugin() { }
    public FeishuNotesPlugin(HttpClient transport) : base(transport) { }
    protected override string Host => "open.feishu.cn";
    protected override HttpMethod AppendMethod => HttpMethod.Post;
    protected override string CursorName => "page_token";
    protected override string Route(string destination) => destination.Length is >= 10 and <= 128 && destination.All(char.IsAsciiLetterOrDigit)
        ? $"/open-apis/docx/v1/documents/{destination}/blocks/{destination}/children" : throw new ArgumentException("请输入飞书新版文档 ID。");
    protected override (bool, string?) Inspect(JsonElement result, string marker)
    {
        if (result.GetProperty("code").GetInt32() != 0) throw new InvalidDataException("飞书未授权读取目标文档。");
        var data = result.GetProperty("data");
        foreach (var block in data.GetProperty("items").EnumerateArray())
            if (block.TryGetProperty("text", out var text))
                foreach (var span in text.GetProperty("elements").EnumerateArray())
                    if (span.TryGetProperty("text_run", out var run) && run.GetProperty("content").GetString() == marker) return (true, null);
        return (false, data.GetProperty("has_more").GetBoolean() ? data.GetProperty("page_token").GetString() ?? "" : null);
    }
    protected override object Payload(string[] rows) => new { index = -1, children = rows.Select(content => new
    {
        block_type = 2, text = new { elements = new[] { new { text_run = new { content } } } }
    }) };
    protected override bool Accepted(JsonElement result) => result.GetProperty("code").GetInt32() == 0 && result.GetProperty("data").GetProperty("children").GetArrayLength() > 0;
}
