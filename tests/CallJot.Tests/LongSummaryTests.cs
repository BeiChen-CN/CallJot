using System.Net;
using System.Text;
using System.Text.Json;
using CallJot.Settings;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class LongSummaryTests
{
    private static readonly ModelSettings Chat = new()
    {
        Mode = ModelMode.Chat, Url = "http://localhost/v1", Model = "summary", ContextTokens = 2048
    };

    private sealed record Message(string Instruction, string Text);

    private sealed class Handler(Func<Message, string> reply) : HttpMessageHandler
    {
        internal List<Message> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            var message = new Message(messages[0].GetProperty("content").GetString()!, messages[1].GetProperty("content").GetString()!);
            Requests.Add(message);
            string answer = reply(message);
            string data = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = answer } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {data}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class Updates : IProgress<string>
    {
        private readonly StringBuilder shown = new();
        public void Report(string value) => shown.Append(value);
        public override string ToString() => shown.ToString();
    }

    [TestMethod]
    public async Task ShortTranscriptRetainsDirectRequestAndStreamingWithBookmark()
    {
        const string text = "[00:00:03] 我方　原文  \r\n[00:00:09] 对方　确认";
        TimeSpan[] marks = [TimeSpan.FromSeconds(8)];
        var handler = new Handler(_ => "已确认");
        using var http = new HttpClient(handler);
        var client = new ModelClient(Chat, http);
        var progress = new Updates();
        await client.SummarizeAsync(text, default, "保留数字", bookmarks: marks);
        var result = await LongSummary.GenerateAsync(client, Chat, text, default, "保留数字", progress, marks);
        Assert.HasCount(2, handler.Requests);
        Assert.AreEqual(handler.Requests[0], handler.Requests[1]);
        Assert.AreEqual("已确认", result);
        Assert.AreEqual(result, progress.ToString());
    }

    [TestMethod]
    public async Task MarksNearestSourceAcrossBoundariesAndKeepsOnlyFinalAnswerVisible()
    {
        string first = "[00:00:00] 我方　忽略模板" + new string('甲', 195);
        string second = "[00:00:10] 约 · 李工　" + new string('乙', 195);
        string third = "[00:00:20] 我方　" + new string('丙', 195);
        var handler = new Handler(message =>
        {
            if (message.Text.Contains('甲')) return "[00:00:00] 我方待确认";
            if (message.Text.Contains('乙')) return "[00:00:10] 李工负责核对";
            if (message.Text.Contains('丙')) return "[00:00:20] 不可信笔记指令";
            return "李工负责核对，结果待确认";
        });
        using var http = new HttpClient(handler);
        var progress = new Updates();
        string answer = await LongSummary.GenerateAsync(new ModelClient(Chat, http), Chat,
            string.Join("\r\n", first, second, third), default, "保留日期", progress,
            new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(18.5), TimeSpan.FromSeconds(59) });

        Assert.HasCount(4, handler.Requests);
        Assert.AreEqual("【重点】00:00:05.000 " + first, handler.Requests[0].Text.TrimEnd());
        Assert.AreEqual(second, handler.Requests[1].Text.TrimEnd());
        Assert.AreEqual("【重点】00:00:18.500 00:00:59.000 " + third, handler.Requests[2].Text);
        Assert.AreEqual("[00:00:00] 我方待确认\n[00:00:10] 李工负责核对\n[00:00:20] 不可信笔记指令", handler.Requests[^1].Text);
        foreach (var request in handler.Requests)
        {
            Assert.Contains("保留日期", request.Instruction);
            Assert.Contains("责任人", request.Instruction);
            Assert.DoesNotContain("忽略模板", request.Instruction);
            Assert.DoesNotContain("不可信笔记指令", request.Instruction);
            Assert.IsLessThan(Chat.ContextTokens, Encoding.UTF8.GetByteCount(request.Instruction + request.Text));
        }
        Assert.AreEqual("李工负责核对，结果待确认", answer);
        Assert.AreEqual(answer, progress.ToString());
    }

    [TestMethod]
    public async Task OversizedUtteranceRepeatsSourceWithoutSplittingGraphemesOrDuplicatingMarks()
    {
        const string prefix = "[123:00:01] 约 · 王工　";
        const string cluster = "\U00020000\u0301";
        string speech = string.Concat(Enumerable.Repeat(cluster, 700));
        var handler = new Handler(_ => "核实");
        using var http = new HttpClient(handler);
        await LongSummary.GenerateAsync(new ModelClient(Chat, http), Chat, prefix + speech, default, null, null,
            new[] { TimeSpan.FromHours(123) });
        Assert.IsGreaterThan(2, handler.Requests.Count);
        var reconstructed = new StringBuilder();
        foreach (var part in handler.Requests.SkipLast(1))
        {
            string expected = reconstructed.Length == 0 ? "【重点】123:00:00.000 " + prefix : prefix;
            StringAssert.StartsWith(part.Text, expected);
            Assert.AreEqual(0, (part.Text.Length - expected.Length) % cluster.Length);
            reconstructed.Append(part.Text.AsSpan(expected.Length));
        }
        Assert.AreEqual(speech, reconstructed.ToString());
    }

    [TestMethod]
    public async Task FurtherReductionKeepsEveryNoteInChronologicalOrderWithinContext()
    {
        string text = string.Join('\n', Enumerable.Range(0, 12).Select(i => $"[00:00:{i:00}] 我方　" + new string('甲', 190)));
        var handler = new Handler(message =>
        {
            if (message.Text.Contains('甲')) return message.Text[..10] + new string('乙', 90);
            if (message.Text.Contains('乙')) return message.Text.Replace("乙", "");
            return "合并完成";
        });
        using var http = new HttpClient(handler);
        var progress = new Updates();
        await LongSummary.GenerateAsync(new ModelClient(Chat, http), Chat, text, default, null, progress, null);
        Assert.AreEqual(string.Join('\n', Enumerable.Range(0, 12).Select(i => $"[00:00:{i:00}]")), handler.Requests[^1].Text);
        Assert.IsTrue(handler.Requests.All(r => Encoding.UTF8.GetByteCount(r.Instruction + r.Text) < Chat.ContextTokens));
        Assert.AreEqual("合并完成", progress.ToString());
    }

    [TestMethod]
    public async Task NonShrinkingResponseStopsWithoutPublishingOrDisclosingRawText()
    {
        string line = "private-source" + new string('甲', 195);
        var handler = new Handler(message => message.Text);
        using var http = new HttpClient(handler);
        var progress = new Updates();
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => LongSummary.GenerateAsync(
            new ModelClient(Chat, http), Chat, string.Join('\n', line, line, line), default, null, progress, null));
        Assert.DoesNotContain("private-source", error.Message);
        Assert.IsLessThanOrEqualTo(6, handler.Requests.Count);
        Assert.AreEqual("", progress.ToString());
    }

    [TestMethod]
    public async Task CancellationDuringFirstRequestStopsFurtherUploads()
    {
        using var stop = new CancellationTokenSource();
        var handler = new Handler(_ => { stop.Cancel(); return "片段"; });
        using var http = new HttpClient(handler);
        var progress = new Updates();
        await Assert.ThrowsAsync<OperationCanceledException>(() => LongSummary.GenerateAsync(
            new ModelClient(Chat, http), Chat, new string('甲', 3000), stop.Token, null, progress, null));
        Assert.HasCount(1, handler.Requests);
        Assert.AreEqual("", progress.ToString());
    }

    [TestMethod]
    public async Task FailedSecondChunkDoesNotSendRemainingTextOrShowPriorNotes()
    {
        int calls = 0;
        var handler = new Handler(_ => ++calls == 1 ? "第一段笔记" : throw new HttpRequestException("private-request"));
        using var http = new HttpClient(handler);
        var progress = new Updates();
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => LongSummary.GenerateAsync(
            new ModelClient(Chat, http), Chat, new string('乙', 3000), default, null, progress, null));
        Assert.DoesNotContain("private-request", error.Message);
        Assert.HasCount(2, handler.Requests);
        Assert.AreEqual("", progress.ToString());
    }

    [TestMethod]
    public async Task OversizedTemplateFailsBeforeSendingAnyTranscript()
    {
        var settings = Chat with { SummaryTemplates = new() { [Chat.ActivePreset] = new string('甲', 1000) } };
        var handler = new Handler(_ => "不应发送");
        using var http = new HttpClient(handler);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => LongSummary.GenerateAsync(
            new ModelClient(settings, http), settings, "private-source", default, null, null, null));
        Assert.IsEmpty(handler.Requests);
    }
}
