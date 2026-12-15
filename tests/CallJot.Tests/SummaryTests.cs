using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CallJot.Playback;
using CallJot.Settings;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class SummaryTests
{
    private static ModelSettings Chat => new ModelSettings().Edit(ModelMode.Chat, "https://example.test/v1", "chat", "", false);

    private sealed class Handler(HttpContent response) : HttpMessageHandler
    {
        internal string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Body = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage { Content = response };
        }
    }

    private sealed class Updates(Action<string> receive) : IProgress<string>
    {
        public void Report(string value) => receive(value);
    }

    private static HttpClient Events(string body) => new(new Handler(new StringContent(body, Encoding.UTF8, "text/event-stream")));

    [TestMethod]
    public async Task StreamsOnlyAssistantTextAndPreservesSpacingAcrossEvents()
    {
        using var http = Events(": ping\r\n\r\n" +
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\r\n\r\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"任务\"}}]}\r\n\r\n" +
            "data: {\"choices\":[\ndata: {\"delta\":{\"content\":\" A\\n明天\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{}}\n\ndata: [DONE]\n\n");
        var updates = new StringBuilder();
        string result = await new ModelClient(Chat, http).SummarizeAsync("原文", default,
            progress: new Updates(text => updates.Append(text)));
        Assert.AreEqual("任务 A\n明天", result);
        Assert.AreEqual(result, updates.ToString());
    }

    private sealed class OpenResponse() : MemoryStream(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"首段\"}}]}\n\n"))
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, token);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    [TestMethod]
    public async Task ShowsFirstDeltaBeforeServerFinishesAndCancelsPendingBodyRead()
    {
        using var stream = new OpenResponse();
        var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        using var http = new HttpClient(new Handler(content));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? shown = null;
        var pending = new ModelClient(Chat, http).SummarizeAsync("原文", stop.Token, progress: new Updates(text => shown = text));
        await stream.Waiting.Task.WaitAsync(stop.Token);
        Assert.AreEqual("首段", shown);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        Assert.IsFalse(stream.CanRead);
    }

    [TestMethod]
    [DataRow("event: error\ndata: private-data\n\n")]
    [DataRow("data: {\"error\":{\"message\":\"private-data\"}}\n\n")]
    [DataRow("data: private-data\n\n")]
    [DataRow("data: {\"choices\":[{\"delta\":{\"content\":\"private-data\"}}]}\n\n")]
    [DataRow("data: {\"choices\":[{\"delta\":{\"content\":\"private-data\"},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n")]
    public async Task NeverPresentsFailedOrTruncatedEventsAsCompleteOrEchoesErrors(string body)
    {
        using var http = Events(body);
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new ModelClient(Chat, http).SummarizeAsync("原文", default));
        Assert.DoesNotContain("private-data", error.Message);
    }

    [TestMethod]
    public async Task RestoredTemplateUsesNearestSegmentsForSavedAndAddedBookmarksWithJsonFallback()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "settings.json");
            var settings = Chat with
            {
                SummaryPreset = "会议纪要",
                SummaryTemplates = new() { ["会议纪要"] = "列出分歧", ["自定义"] = "按主题归纳" }
            };
            new AppSettings { Ai = settings }.Save(path);
            var restored = AppSettings.Load(path, out var warning).Ai;
            Assert.IsNull(warning);
            Assert.AreEqual("按主题归纳", restored.TemplateFor("自定义"));
            string audio = Path.Combine(directory.FullName, "private-name.wav");
            File.WriteAllBytes(audio, [1]);
            PlaybackHistory ReadHistory() => PlaybackHistory.Load(audio, TimeSpan.FromMinutes(1), directory.FullName);
            var live = ReadHistory();
            live.Add(TimeSpan.FromSeconds(9.5));
            live.Save();
            var playback = ReadHistory();
            playback.Add(TimeSpan.FromSeconds(15));
            playback.Add(TimeSpan.FromSeconds(59));
            playback.Save();

            var handler = new Handler(new StringContent("""{"choices":[{"message":{"content":"会议结果"}}]}""", Encoding.UTF8, "application/json"));
            using var http = new HttpClient(handler);
            const string transcript = "[00:00:00] 开场\r\n[00:00:10] 方案\r\n[00:00:20] 结论";
            string result = await new ModelClient(restored, http).SummarizeAsync(transcript, default, "保留日期", bookmarks: ReadHistory().Bookmarks);
            Assert.AreEqual("会议结果", result);
            using var body = JsonDocument.Parse(handler.Body);
            Assert.IsTrue(body.RootElement.GetProperty("stream").GetBoolean());
            var messages = body.RootElement.GetProperty("messages");
            var instruction = messages[0].GetProperty("content").GetString()!;
            Assert.Contains("列出分歧", instruction);
            Assert.Contains("保留日期", instruction);
            Assert.DoesNotContain("按主题归纳", instruction);
            Assert.DoesNotContain("private-name", handler.Body);
            Assert.AreEqual("[00:00:00] 开场\r\n【重点】00:00:09.500 00:00:15.000 [00:00:10] 方案\r\n【重点】00:00:59.000 [00:00:20] 结论",
                messages[1].GetProperty("content").GetString());
        }
        finally { directory.Delete(true); }
    }
}
