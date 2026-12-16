using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CallJot.Plugins;
using CallJot.Settings;

namespace CallJot.Tests;

[TestClass, DoNotParallelize]
public class CloudNoteTests
{
    private sealed class Notes(bool notion) : HttpMessageHandler
    {
        internal int Reads, Writes;
        internal bool Reject;
        internal const string Marker = "test-marker";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual(notion ? "api.notion.com" : "open.feishu.cn", request.RequestUri!.Host);
            Assert.AreEqual("Bearer sample-token", request.Headers.Authorization!.ToString());
            if (request.Method == HttpMethod.Get)
            {
                Reads++;
                if (Reject) return new(HttpStatusCode.Forbidden);
                object response = notion ? new { has_more = false, results = Writes == 0 ? [] : new[] { new { type = "paragraph",
                    paragraph = new { rich_text = new[] { new { plain_text = Marker } } } } } } :
                    new { code = 0, data = new { has_more = false, items = Writes == 0 ? [] : new[] { new { text = new
                    { elements = new[] { new { text_run = new { content = Marker } } } } } } } };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
            }
            Assert.AreEqual(notion ? HttpMethod.Patch : HttpMethod.Post, request.Method);
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.AreEqual(2, json.GetProperty("children").GetArrayLength());
            Assert.Contains(Marker, json.GetRawText());
            Writes++;
            throw new HttpRequestException("reply lost");
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NoWriteWithoutAuthorizationAndNoDuplicateAfterLostReply(bool notion)
    {
        var requests = new Notes(notion);
        using var http = new HttpClient(requests);
        INoteSync sender = notion ? new NotionPlugin(http) : new FeishuNotesPlugin(http);
        string id = notion ? Guid.NewGuid().ToString("N") : "doxcn123test";
        Task<bool> Send() => sender.AppendAsync(id, "sample-token", "允许导出的文本", Notes.Marker, default);
        try
        {
            NetworkPolicy.Apply(true);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(Send);
            Assert.AreEqual(0, requests.Reads);
        }
        finally { NetworkPolicy.Apply(false); }
        requests.Reject = true;
        await Assert.ThrowsExactlyAsync<IOException>(Send);
        Assert.AreEqual(0, requests.Writes);
        requests.Reject = false;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(Send);
        Assert.IsFalse(await Send());
        Assert.AreEqual(1, requests.Writes);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => sender.AppendAsync("../other", "sample-token", "text", Notes.Marker, default));
        Assert.AreEqual(3, requests.Reads);
    }
}
