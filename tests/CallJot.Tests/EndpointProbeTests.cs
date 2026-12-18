using System.Net;
using System.Text.Json;
using CallJot.Settings;
using CallJot.Transcription;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass, DoNotParallelize]
public class EndpointProbeTests
{
    private const string Local = "http://localhost:11434/v1";
    private const string Remote = "https://example.test/v1";
    private const string ChatReply = """{"choices":[{"message":{"content":"OK"}}]}""";
    private static ModelSettings Chat(string url) => new() { Mode = ModelMode.Chat, Url = url, Model = "selected" };
    private static HttpResponseMessage Reply(string json) => new() { Content = new StringContent(json) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    [TestMethod]
    public async Task ChatProbeUsesOnlyFixedMessageAndSelectedCredentials()
    {
        var settings = new ModelSettings().Edit(ModelMode.Chat, Remote, "selected", "test-key", false) with
        {
            SummaryTemplates = new() { ["通话要点"] = "private template" }
        };
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(Remote + "/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual("Bearer test-key", request.Headers.Authorization!.ToString());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = json.RootElement;
            Assert.AreEqual("selected", root.GetProperty("model").GetString());
            var messages = root.GetProperty("messages");
            Assert.AreEqual(1, messages.GetArrayLength());
            Assert.AreEqual("user", messages[0].GetProperty("role").GetString());
            Assert.AreEqual("请只回复 OK。", messages[0].GetProperty("content").GetString());
            return Reply(ChatReply);
        }));
        await new ModelClient(settings, http).TestAsync(default);
    }

    [TestMethod]
    public async Task AudioProbeSendsOnlyModelAndSilentPcmAndAcceptsEmptyTranscript()
    {
        const string endpoint = Local + "/audio/transcriptions";
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.AreEqual(endpoint, request.RequestUri!.AbsoluteUri);
            var parts = ((MultipartFormDataContent)request.Content!).ToArray();
            Assert.HasCount(2, parts);
            Assert.AreEqual("selected", await parts[0].ReadAsStringAsync(token));
            Assert.AreEqual("audio/wav", parts[1].Headers.ContentType!.MediaType);
            using var wav = new WaveFileReader(new MemoryStream(await parts[1].ReadAsByteArrayAsync(token)));
            Assert.AreEqual(16000, wav.WaveFormat.SampleRate);
            Assert.AreEqual(16, (int)wav.WaveFormat.BitsPerSample);
            Assert.AreEqual(1, (int)wav.WaveFormat.Channels);
            Assert.IsTrue(wav.Length is > 0 and <= 32000);
            var samples = new byte[wav.Length];
            wav.ReadExactly(samples);
            Assert.IsFalse(samples.AsSpan().ContainsAnyExcept((byte)0));
            return Reply("""{"text":""}""");
        }));
        await new ModelClient(Chat(endpoint) with { Mode = ModelMode.Audio }, http).TestAsync(default);
    }

    [TestMethod]
    [DataRow(ModelMode.Chat, Local + "/", Local + "/models")]
    [DataRow(ModelMode.Chat, "http://127.0.0.1:1234/v1/chat/completions/", "http://127.0.0.1:1234/v1/models")]
    [DataRow(ModelMode.Audio, "http://[::1]:8000/prefix/v1/audio/transcriptions", "http://[::1]:8000/prefix/v1/models")]
    public async Task ListsOnlySelectedLocalBaseWithoutNeedingAModel(ModelMode mode, string url, string expected)
    {
        var settings = new ModelSettings().Edit(mode, url, "selected", "local-key", false) with { Model = "" };
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(expected, request.RequestUri!.AbsoluteUri);
            Assert.AreEqual("Bearer local-key", request.Headers.Authorization!.ToString());
            Assert.IsNull(request.Content);
            return Task.FromResult(Reply("""{"data":[{"id":"org/model"},{"id":"model:tag"}]}"""));
        }));
        CollectionAssert.AreEqual(new[] { "org/model", "model:tag" }, await new ModelClient(settings, http).ListModelsAsync(default));
    }

    [TestMethod]
    public async Task LmStudioUsesOnlyTheSelectedLocalServiceAndListsRealChatInstancesBeforeUnloadedKeys()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            Assert.AreEqual("http://127.0.0.1:17343/prefix/api/v1/models", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsNull(request.Content);
            return Task.FromResult(Reply("""
                {"models":[{"type":"embedding","key":"not-chat","loaded_instances":[]},
                {"type":"llm","key":"qwen","loaded_instances":[]},
                {"type":"llm","key":"other","loaded_instances":[{"id":"loaded-2"},{"id":"loaded-1"}]},
                {"type":"decision","key":"filter","loaded_instances":[{"id":"decision"}]}]}
                """));
        }));
        var local = Chat("http://127.0.0.1:17343/prefix/v1");
        var items = await new ModelClient(local, http).ListLmStudioAsync(default);
        CollectionAssert.AreEqual(new[] { "loaded-1", "loaded-2", "qwen" }, items.Select(x => x.Id).ToArray());
        CollectionAssert.AreEqual(new[] { true, true, false }, items.Select(x => x.Loaded).ToArray());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new ModelClient(Chat(Remote), http).ListLmStudioAsync(default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new ModelClient(local with { Mode = ModelMode.Audio }, http).ListLmStudioAsync(default));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task EmbeddingsAloneCannotBeSelectedAsSummaryModelsAndMalformedInstancesAreRejected()
    {
        using var empty = new HttpClient(new Handler((_, _) => Task.FromResult(Reply("""{"models":[{"type":"embedding","key":"vector","loaded_instances":[]}]}"""))));
        Assert.IsEmpty(await new ModelClient(Chat(Local), empty).ListLmStudioAsync(default));
        foreach (string body in new[] { "{}", """{"models":[{"type":"llm","key":"a"}]}""", """{"models":[{"type":"llm","key":"a","loaded_instances":[{}]}]}""" })
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(body))));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new ModelClient(Chat(Local), client).ListLmStudioAsync(default));
        }
    }

    [TestMethod]
    public async Task EmptyListIsDistinctFromUnavailableOrIncompatibleService()
    {
        using var empty = new HttpClient(new Handler((_, _) => Task.FromResult(Reply("""{"data":[]}"""))));
        Assert.IsEmpty(await new ModelClient(Chat(Local), empty).ListModelsAsync(default));
        using var down = new HttpClient(new Handler((_, _) => throw new HttpRequestException("private")));
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => new ModelClient(Chat(Local), down).ListModelsAsync(default));
        Assert.DoesNotContain("private", error.Message);
        foreach (var json in new[] { "not json", "{}", """{"data":{}}""", """{"data":[{"id":"ok"},{"id":" "}]}""", """{"error":"private","data":[]}""" })
        {
            using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(json))));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new ModelClient(Chat(Local), http).ListModelsAsync(default));
        }
    }

    [TestMethod]
    public async Task OfflineAllowsLoopbackInferenceAndDiscoveryButRejectsRemoteBeforeSending()
    {
        bool previous = NetworkPolicy.Offline;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.AreEqual("localhost", request.RequestUri!.Host);
            return Task.FromResult(Reply(request.Method == HttpMethod.Get ? """{"data":[]}""" : ChatReply));
        }));
        try
        {
            NetworkPolicy.Apply(false);
            var remote = new ModelClient(Chat(Remote), http);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => remote.ListModelsAsync(default));
            NetworkPolicy.Apply(true);
            var local = new ModelClient(Chat(Local), http);
            await local.TestAsync(default);
            Assert.AreEqual("OK", await local.SummarizeAsync("sample", default));
            Assert.IsEmpty(await local.ListModelsAsync(default));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => remote.SummarizeAsync("sample", default));
            foreach (var url in new[] { Remote, "https://localhost.example.test/v1", "https://127.0.0.2/v1" })
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new ModelClient(Chat(url), http).TestAsync(default));
        }
        finally { NetworkPolicy.Apply(previous); }
    }

    [TestMethod]
    public async Task SwitchingOfflineCancelsInFlightRemoteProbe()
    {
        bool previous = NetworkPolicy.Offline;
        using var http = new HttpClient(new Handler((_, token) =>
        {
            NetworkPolicy.Apply(true);
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Reply(ChatReply));
        }));
        try
        {
            NetworkPolicy.Apply(false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => new ModelClient(Chat(Remote), http).TestAsync(default));
        }
        finally { NetworkPolicy.Apply(previous); }
    }

    [TestMethod]
    public async Task ProbesRejectWrongSchemasAndProtectServerErrorContent()
    {
        using var wrong = new HttpClient(new Handler((_, _) => Task.FromResult(Reply("""{"choices":[{"message":{"content":" "}}]}"""))));
        foreach (var mode in new[] { ModelMode.Chat, ModelMode.Audio })
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new ModelClient(Chat(Local) with { Mode = mode }, wrong).TestAsync(default));
        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable })
        {
            using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private") })));
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new ModelClient(Chat(Local), http).TestAsync(default));
            Assert.Contains($"HTTP {(int)status}", error.Message);
            Assert.DoesNotContain("private", error.Message);
        }
    }

    [TestMethod]
    public async Task DistinguishesCallerCancellationFromTimeout()
    {
        using var stop = new CancellationTokenSource();
        using var http = new HttpClient(new Handler((_, _) => throw new TaskCanceledException()));
        var client = new ModelClient(Chat(Local), http);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => client.TestAsync(default));
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.ListModelsAsync(stop.Token));
    }
}
