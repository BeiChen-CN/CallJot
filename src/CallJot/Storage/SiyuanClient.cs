using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CallJot.Plugins;
using CallJot.Settings;

namespace CallJot.Storage;

internal sealed class SiyuanClient
{
    private static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 64 * 1024 };

    private readonly SiyuanSettings settings;
    internal string Markdown { get; }
    internal string Id { get; }
    internal string Title { get; }

    internal SiyuanClient(SiyuanSettings settings, RecordingFile file, TranscriptVersion draft, bool maskNumbers)
    {
        this.settings = settings;
        Markdown = TranscriptExport.Prepare(file, draft, ".md", new ExportOptions
        {
            Metadata = false, IncludeBookmarks = false, IncludeNotes = false, SpeakerLabels = false,
            IncludeSummary = !string.IsNullOrWhiteSpace(draft.Summary), MaskNumbers = maskNumbers
        }).Text;

        // Reconstruct the same SiYuan ID after a lost response, credential rotation or app restart.
        // Use a separate part of the digest for the title so an occupied ID can be distinguished.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(MemoryMarshal.AsBytes(settings.Notebook.AsSpan()));
        hash.AppendData(draft.Id.ToByteArray());
        hash.AppendData(MemoryMarshal.AsBytes(Markdown.AsSpan()));
        var digest = hash.GetHashAndReset();
        Span<char> suffix = stackalloc char[7];
        for (int i = 0; i < suffix.Length; i++) suffix[i] = "0123456789abcdefghijklmnopqrstuvwxyz"[digest[i] % 36];
        Id = FormattableString.Invariant($"{draft.Created.UtcDateTime:yyyyMMddHHmmss}-{suffix.ToString()}");
        Title = "声笺通话记录-" + Convert.ToHexStringLower(digest.AsSpan(7, 8));
    }

    internal async Task<bool> SendAsync(CancellationToken token, HttpClient? http = null)
    {
        using var access = NetworkPolicy.Begin(token);
        if (settings is not { Valid: true }) throw new InvalidOperationException("请重新配置本机思源地址与令牌。");
        var key = settings.ReadToken();
        var notebook = settings.Notebook;
        var id = Id;
        async Task<JsonElement> Post(string method, object body)
        {
            access.Token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint + "/api/filetree/" + method)
            {
                Content = JsonContent.Create(body)
            };
            request.Headers.Authorization = new("Token", key);
            using var response = await (http ?? Local).SendAsync(request, access.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException("思源拒绝访问，请核对令牌和笔记本权限。");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException($"思源返回 HTTP {(int)response.StatusCode}，请检查地址和接口版本。");
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(access.Token);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out int status))
                throw new InvalidDataException("思源返回数据的结构无效，未确认同步。");
            if (status != 0)
                throw new InvalidOperationException("思源未确认操作，请检查笔记本是否已打开、可写，索引是否就绪。");
            return result.GetProperty("data");
        }

        // An error, incomplete result or ambiguous lookup is never permission to create.
        try
        {
            var lookup = await Post("getDocPaths", new { notebook, ids = new[] { id } });
            var documents = lookup.GetProperty("documents");
            var missing = lookup.GetProperty("missingIDs");
            bool Matches(JsonElement doc) => doc.GetProperty("id").GetString() == id &&
                doc.GetProperty("notebook").GetString() == notebook && doc.GetProperty("parentID").ValueKind == JsonValueKind.Null &&
                doc.GetProperty("title").GetProperty("text").GetString() == Title;
            if (documents.GetArrayLength() == 1 && missing.GetArrayLength() == 0 && Matches(documents[0])) return false;
            if (documents.GetArrayLength() != 0 || missing.GetArrayLength() != 1 || missing[0].GetString() != id)
                throw new InvalidDataException("思源文档标识冲突或查询结果不完整，已停止写入。请在思源中核对。");

            var created = await Post("createDocByParent", new
            {
                notebook, parentID = (string?)null, id, title = new { format = "plain", text = Title }, markdown = Markdown
            });
            if (created.GetProperty("id").GetString() != id || !Matches(created.GetProperty("document")))
                throw new InvalidDataException("思源返回了其他文档，请核对笔记本后再试。");
            return true;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("思源响应不完整，请检查是否支持按 ID 查询和创建文档。");
        }
    }
}
