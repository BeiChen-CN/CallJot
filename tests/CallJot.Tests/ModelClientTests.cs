using System.Net;
using System.Text.Json;
using CallJot.Settings;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class ModelClientTests
{
    private const string BaseUrl = "https://example.test/v1/";
    private static ModelSettings Chat(string key) => new ModelSettings().Edit(ModelMode.Chat, BaseUrl, "chat-model", key, false);
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    [TestMethod]
    public void KeyIsProtectedAndCannotBeSilentlyMovedToAnotherService()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            string key = Guid.NewGuid().ToString("N");
            new AppSettings { Ai = Chat(key) }.Save(path);
            Assert.DoesNotContain(key, File.ReadAllText(path));
            var settings = AppSettings.Load(path, out var warning).Ai;
            Assert.IsNull(warning);
            Assert.AreEqual(key, settings.Edit(ModelMode.Chat, BaseUrl, "second", "", false).ReadKey());
            Assert.ThrowsExactly<ArgumentException>(() => settings.Edit(ModelMode.Audio, "https://other.test/v1", "voice", "", false));
            Assert.ThrowsExactly<InvalidOperationException>(() => (settings with { Url = "https://other.test" }).ReadKey());
            Assert.IsNull(settings.Edit(ModelMode.Local, "", "", "", true).EncryptedKey);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    [DataRow("http://example.test/v1")]
    [DataRow("https://example.test/v1?key=value")]
    [DataRow("https://user@example.test/v1")]
    [DataRow("https://example.test/v1/audio/transcriptions")]
    [DataRow("not-a-url")]
    public void PreventsUnsafeOrMismatchedChatTargets(string address)
    {
        Assert.ThrowsExactly<ArgumentException>(() => new ModelSettings().Edit(ModelMode.Chat, address, "model", "", false));
    }

    [TestMethod]
    public async Task ChatSendsOnlyTextAndUsesBearer()
    {
        string key = Guid.NewGuid().ToString("N");
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.AreEqual(BaseUrl + "chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual("Bearer " + key, request.Headers.Authorization!.ToString());
            Assert.AreEqual("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            Assert.AreEqual("chat-model", body.RootElement.GetProperty("model").GetString());
            Assert.AreEqual("今天开会", body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
            return new HttpResponseMessage { Content = new StringContent("""{"choices":[{"message":{"content":"今日会议"}}]}""") };
        }));
        Assert.AreEqual("今日会议", await new ModelClient(Chat(key), http).SummarizeAsync("今天开会", default));
    }

    [TestMethod]
    public async Task AudioSendsOnlySelectedFileToFullEndpoint()
    {
        const string endpoint = "http://127.0.0.1:8500/v1/audio/transcriptions";
        var settings = new ModelSettings().Edit(ModelMode.Audio, endpoint, "voice", "", false);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var output = new CallJot.Audio.PcmOutput(File.Create(path)))
                output.Write(Enumerable.Repeat(.25f, 96000).ToArray(), 96000);
            using var http = new HttpClient(new Handler(async (request, token) =>
            {
                Assert.AreEqual(endpoint, request.RequestUri!.AbsoluteUri);
                Assert.IsNull(request.Headers.Authorization);
                var parts = ((MultipartFormDataContent)request.Content!).ToArray();
                Assert.AreEqual("voice", await parts[0].ReadAsStringAsync(token));
                var bytes = await parts[1].ReadAsByteArrayAsync(token);
                using var wav = new NAudio.Wave.WaveFileReader(new MemoryStream(bytes));
                Assert.AreEqual(16000, wav.WaveFormat.SampleRate);
                Assert.AreEqual(1, (int)wav.WaveFormat.Channels);
                Assert.AreEqual(1, wav.TotalTime.TotalSeconds, .05);
                Assert.IsLessThan(new FileInfo(path).Length / 4, (long)bytes.Length);
                Assert.AreEqual("recording.wav", parts[1].Headers.ContentDisposition!.FileName!.Trim('"'));
                return new HttpResponseMessage { Content = new StringContent("""{"text":"识别成功"}""") };
            }));
            Assert.AreEqual("识别成功", await new ModelClient(settings, http).TranscribeAsync(path, default));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task ErrorsNeverEchoPrivateServerBodiesAndCanBeCancelled()
    {
        var settings = Chat("");
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Redirect, HttpStatusCode.TooManyRequests })
        {
            using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private transcript") })));
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new ModelClient(settings, http).SummarizeAsync("text", default));
            Assert.Contains($"HTTP {(int)status}", error.Message);
            Assert.DoesNotContain("private transcript", error.Message);
        }
        using var invalid = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage { Content = new StringContent("{}") })));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new ModelClient(settings, invalid).SummarizeAsync("text", default));
        using var stop = new CancellationTokenSource();
        using var pending = new HttpClient(new Handler((_, token) => { stop.Cancel(); return Task.FromCanceled<HttpResponseMessage>(token); }));
        await Assert.ThrowsAsync<OperationCanceledException>(() => new ModelClient(settings, pending).SummarizeAsync("text", stop.Token));
    }
}
