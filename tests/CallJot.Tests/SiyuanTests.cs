using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CallJot.Tests;

[TestClass, DoNotParallelize]
public sealed class SiyuanTests
{
    private const string Book = "20210817205410-2kvfpfn";
    private static readonly RecordingFile File = new(@"C:\sensitive\call.wav", TimeSpan.FromSeconds(30), 1000, "已保存") { Contact = "未授权姓名" };
    private static readonly TranscriptVersion Draft = new(Guid.NewGuid(), File.RecordingId, File.MediaId, DateTimeOffset.UnixEpoch, "local", "",
        [new(100, 509, "请拨打 13812345678", SpeechChannel.Remote, TimingPrecision.Segment) { Annotation = "私人备注" }]);
    private static SiyuanSettings Settings => new SiyuanSettings().Edit("http://127.0.0.1:6806", Book, "test-token");
    private sealed class Notebook(Func<HttpRequestMessage, Task<object>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = 0, data = await send(request) }) };
    }
    [TestMethod]
    public async Task RetryAfterLostResponseUsesOriginalIdAndDoesNotRepeatCreate()
    {
        var client = new SiyuanClient(Settings, File, Draft, true);
        int creates = 0;
        object document = new { notebook = Book, id = client.Id, parentID = (string?)null, title = new { text = client.Title } };
        using var http = new HttpClient(new Notebook(async request =>
        {
            Assert.AreEqual("127.0.0.1", request.RequestUri!.Host);
            Assert.AreEqual("Token test-token", request.Headers.Authorization!.ToString());
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
            if (request.RequestUri.AbsolutePath.EndsWith("getDocPaths", StringComparison.Ordinal))
            {
                Assert.AreEqual(client.Id, body.GetProperty("ids")[0].GetString());
                return new { documents = creates > 0 ? new[] { document } : [], missingIDs = creates == 0 ? new[] { client.Id } : [] };
            }
            Assert.AreEqual("/api/filetree/createDocByParent", request.RequestUri.AbsolutePath);
            Assert.AreEqual(client.Id, body.GetProperty("id").GetString());
            var text = body.GetProperty("markdown").GetString()!;
            foreach (var excluded in new[] { "未授权姓名", "私人备注", "sensitive", "13812345678" }) Assert.DoesNotContain(excluded, text);
            Assert.Contains("已遮蔽", text);
            creates++;
            throw new HttpRequestException("lost response");
        }));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.SendAsync(default, http));
        var retry = new SiyuanClient(Settings, File, Draft, true);
        Assert.IsFalse(await retry.SendAsync(default, http));
        Assert.AreEqual(1, creates);
        Assert.AreNotEqual(client.Id, new SiyuanClient(Settings, File, Draft, false).Id);
    }
    [TestMethod]
    public async Task LookupFailureOfflineAndRevocationNeverWrite()
    {
        int sent = 0;
        using var http = new HttpClient(new Notebook(_ => { sent++; return Task.FromResult<object>(new { documents = Array.Empty<string>(), missingIDs = Array.Empty<string>() }); }));
        var client = new SiyuanClient(Settings, File, Draft, false);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.SendAsync(default, http));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new SiyuanClient(Settings.ForgetToken(), File, Draft, true).SendAsync(default, http));
        try
        {
            NetworkPolicy.Apply(true);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.SendAsync(default, http));
        }
        finally { NetworkPolicy.Apply(false); }
        Assert.AreEqual(1, sent);
    }
    [TestMethod]
    public void SecretsAreBoundToLiteralLoopbackAndChosenNotebook()
    {
        var settings = Settings;
        Assert.IsTrue(settings.Valid);
        foreach (var address in new[] { "http://localhost:6806", "http://127.1:6806", "http://127.0.0.1:1234", "http://127.0.0.1:6806/remote", "http://example.test:6806" })
        {
            Assert.ThrowsExactly<ArgumentException>(() => settings.Edit(address, Book, ""));
            Assert.IsFalse((settings with { Endpoint = address }).Valid);
        }
        Assert.IsTrue(settings.Edit("http://[::1]:6806", Book, "replacement").Valid);
        Assert.ThrowsExactly<ArgumentException>(() => settings.Edit(settings.Endpoint, "20210817205410-1234567", ""));
        Assert.DoesNotContain("test-token", JsonSerializer.Serialize(settings));
    }
}
