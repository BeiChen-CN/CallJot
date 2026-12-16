using System.Net.Http.Headers;
using System.Text.Json;

namespace CallJot.Plugins;

public sealed class NotionPlugin : NoteSync
{
    public NotionPlugin() { }
    public NotionPlugin(HttpClient transport) : base(transport) { }
    protected override string Host => "api.notion.com";
    protected override HttpMethod AppendMethod => HttpMethod.Patch;
    protected override string CursorName => "start_cursor";
    protected override string Route(string destination) => Guid.TryParse(destination, out var page) && page != Guid.Empty
        ? $"/v1/blocks/{page:D}/children" : throw new ArgumentException("请输入 Notion 页面 ID。");
    protected override void SetHeaders(HttpRequestHeaders headers) => headers.Add("Notion-Version", "2022-06-28");
    protected override (bool, string?) Inspect(JsonElement result, string marker)
    {
        foreach (var item in result.GetProperty("results").EnumerateArray())
            if (item.GetProperty("type").GetString() == "paragraph")
                foreach (var span in item.GetProperty("paragraph").GetProperty("rich_text").EnumerateArray())
                    if (span.GetProperty("plain_text").GetString() == marker) return (true, null);
        return (false, result.GetProperty("has_more").GetBoolean() ? result.GetProperty("next_cursor").GetString() ?? "" : null);
    }
    protected override object Payload(string[] rows) => new { children = rows.Select(content => new
    {
        @object = "block", type = "paragraph", paragraph = new { rich_text = new[] { new { type = "text", text = new { content } } } }
    }) };
    protected override bool Accepted(JsonElement result) => result.GetProperty("results").GetArrayLength() > 0;
}
