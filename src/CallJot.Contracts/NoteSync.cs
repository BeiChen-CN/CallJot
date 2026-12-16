using CallJot.Settings;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace CallJot.Plugins;

public interface INoteSync
{
    Task<bool> AppendAsync(string destination, string token, string text, string marker, CancellationToken cancellation);
}

public abstract class NoteSync : INoteSync
{
    private static readonly HttpClient Service = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    private readonly HttpClient http;
    protected NoteSync(HttpClient? transport = null) => http = transport ?? Service;
    protected abstract string Host { get; }
    protected abstract string Route(string destination);
    protected abstract (bool Exists, string? Cursor) Inspect(JsonElement result, string marker);
    protected abstract object Payload(string[] rows);
    protected abstract HttpMethod AppendMethod { get; }
    protected abstract bool Accepted(JsonElement result);
    protected abstract string CursorName { get; }
    protected virtual void SetHeaders(HttpRequestHeaders headers) { }

    public async Task<bool> AppendAsync(string destination, string token, string text, string marker, CancellationToken cancellation)
    {
        using var access = NetworkPolicy.Begin(cancellation);
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(marker) || token.Length is 0 or > 4096 || token.Any(c => c < '!' || c > '~'))
            throw new ArgumentException("请检查目标文档、正文和访问令牌。");
        string path = Route(destination);
        var rows = new List<string>();
        for (int start = 0; start < text.Length;)
        {
            int length = Math.Min(text.Length - start, 1200);
            if (char.IsHighSurrogate(text[start + length - 1])) length--;
            if (length == 0) throw new InvalidDataException("文本编码错误。");
            rows.Add(text.Substring(start, length));
            start += length;
        }
        rows.Add(marker);
        if (rows.Count > 50) throw new InvalidDataException("内容超过单次写入上限，请缩小所选范围。");
        async Task<JsonElement> Request(HttpMethod method, string query, object? body)
        {
            access.Token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, $"https://{Host}{path}{query}");
            request.Headers.Authorization = new("Bearer", token);
            SetHeaders(request.Headers);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request, access.Token);
            if (!response.IsSuccessStatusCode) throw new IOException($"同步未确认 · HTTP {(int)response.StatusCode}。请核对目标文档授权。");
            return await response.Content.ReadFromJsonAsync<JsonElement>(access.Token);
        }
        var cursors = new HashSet<string>();
        string? next = null;
        try
        {
            do
            {
                string query = "?page_size=100" + (next == null ? "" : "&" + CursorName + "=" + Uri.EscapeDataString(next));
                var check = Inspect(await Request(HttpMethod.Get, query, null), marker);
                if (check.Exists) return false;
                next = check.Cursor;
                if (next != null && (string.IsNullOrWhiteSpace(next) || !cursors.Add(next) || cursors.Count > 200))
                    throw new InvalidDataException("无法确认已有笔记，已停止写入。");
            } while (next != null);
            if (!Accepted(await Request(AppendMethod, "", Payload(rows.ToArray())))) throw new InvalidDataException("服务未确认写入，请核实文档后重试。");
            return true;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("笔记服务返回的格式不完整，未确认写入。", e); }
    }
}
