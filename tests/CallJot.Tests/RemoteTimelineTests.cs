using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Transcription;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass, DoNotParallelize]
public class RemoteTimelineTests
{
    private const int Budget = 67_000;
    private static readonly ModelSettings Settings = new() { Mode = ModelMode.Audio, Url = "http://localhost:8200/v1", Model = "voice" };
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();

    [TestCleanup]
    public void Cleanup() => directory.Delete(true);

    private string Audio(int durationMs, Func<int, short> left, Func<int, short>? right = null)
    {
        string path = Path.Combine(directory.FullName, Path.GetRandomFileName() + ".wav");
        int channels = right == null ? 1 : 2;
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, channels));
        var samples = new short[durationMs * 16 * channels];
        for (int i = 0; i < durationMs * 16; i++)
        {
            samples[i * channels] = left(i / 16);
            if (right != null) samples[i * channels + 1] = right(i / 16);
        }
        writer.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        return path;
    }

    private sealed class Handler(Func<HttpRequestMessage, short[], HttpResponseMessage> respond,
        string? prompt = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var parts = (MultipartFormDataContent)request.Content!;
            if (prompt != null)
            {
                var body = await parts.ReadAsByteArrayAsync(token);
                Assert.IsLessThan(Budget, body.Length);
                var part = parts.Single(p => p.Headers.ContentDisposition!.Name!.Trim('"') == "prompt");
                Assert.AreEqual(prompt, await part.ReadAsStringAsync(token));
            }
            var file = parts.Single(p => p.Headers.ContentDisposition!.Name!.Trim('"') == "file");
            using var wav = new WaveFileReader(new MemoryStream(await file.ReadAsByteArrayAsync(token)));
            Assert.AreEqual(16000, wav.WaveFormat.SampleRate);
            Assert.AreEqual(16, (int)wav.WaveFormat.BitsPerSample);
            Assert.AreEqual(1, (int)wav.WaveFormat.Channels);
            var pcm = new short[wav.Length / 2];
            wav.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
            return respond(request, pcm);
        }
    }

    private static HttpResponseMessage Reply(object body) => new() { Content = JsonContent.Create(body) };

    [TestMethod]
    public async Task SplitKeepsBothSpeakersAndTheirSharedOriginEvenWithLeadingSilence()
    {
        var path = Audio(2000, _ => 4000, ms => (short)(ms < 1000 ? 0 : -6000));
        int calls = 0;
        using var http = new HttpClient(new Handler((_, pcm) =>
        {
            Assert.HasCount(32000, pcm);
            if (++calls == 1)
            {
                Assert.IsTrue(pcm.All(sample => sample > 3900));
                return Reply(new { text = "重复 重复", segments = new[]
                {
                    new { start = 1.45, end = 1.8, text = "重复" },
                    new { start = 1.10, end = 1.4, text = "重复" }
                } });
            }
            Assert.IsFalse(pcm.AsSpan(0, 16000).ContainsAnyExcept((short)0));
            Assert.IsLessThan((short)-5900, pcm[16000]);
            return Reply(new { segments = new[] { new { start = 1.15, end = 1.65, text = "重复" } } });
        }));
        var lines = await new ModelClient(Settings, http).TranscribeTimelineAsync(path, true, "", null, null, null, default);
        Assert.AreEqual(2, calls);
        CollectionAssert.AreEqual(new long[] { 1100, 1150, 1450 }, lines.Select(l => l.StartMs).ToArray());
        CollectionAssert.AreEqual(new long[] { 1400, 1650, 1800 }, lines.Select(l => l.EndMs).ToArray());
        CollectionAssert.AreEqual(new[] { SpeechChannel.Remote, SpeechChannel.Microphone, SpeechChannel.Remote },
            lines.Select(l => l.Channel).ToArray());
        Assert.IsTrue(lines.All(l => l.Precision == TimingPrecision.Segment && l.Text == "重复"));
    }

    [TestMethod]
    public async Task SplitRequiresStereoSkipsEitherSilentSideAndDoesNotInferSplitForLegacyStereo()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler((_, pcm) =>
        {
            calls++;
            Assert.IsGreaterThan((short)0, pcm[0]);
            return Reply(new { text = "  有声  " });
        }));
        var client = new ModelClient(Settings, http);
        Task<TranscriptLine[]> Run(string path, bool split = true) =>
            client.TranscribeTimelineAsync(path, split, "", null, null, null, default);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Run(Audio(200, _ => 1000)));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Run(Audio(0, _ => 0), false));
        Assert.IsEmpty(await Run(Audio(500, _ => 0, _ => 0)));
        Assert.AreEqual(0, calls);
        Assert.AreEqual(SpeechChannel.Remote, (await Run(Audio(500, _ => 7000, _ => 0))).Single().Channel);
        Assert.AreEqual(SpeechChannel.Microphone, (await Run(Audio(500, _ => 0, _ => 7000))).Single().Channel);
        var mixed = (await Run(Audio(500, _ => 7000, _ => -1000), false)).Single();
        Assert.AreEqual((SpeechChannel.Mixed, TimingPrecision.Chunk, 0L, 500L, "有声"),
            (mixed.Channel, mixed.Precision, mixed.StartMs, mixed.EndMs, mixed.Text));
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    public async Task PlainTextCutsAtSilenceWithinMultipartLimitWithoutLosingOrRepeatingSamples()
    {
        var path = Audio(3333, ms => (short)(ms is >= 1690 and < 1960 ? 0 : 5000));
        var lengths = new List<int>();
        const string prompt = "合成热词";
        using var http = new HttpClient(new Handler((_, pcm) =>
        {
            lengths.Add(pcm.Length);
            return Reply(new { text = "再说一次" });
        }, prompt));
        var lines = await new ModelClient(Settings, http, Budget).TranscribeTimelineAsync(path, false, prompt, null, null, null, default);
        Assert.HasCount(2, lines);
        Assert.AreEqual(3333 * 16, lengths.Sum());
        Assert.IsTrue(lines[0].EndMs is >= 1690 and <= 1960);
        Assert.AreEqual(lines[0].EndMs, lines[1].StartMs);
        Assert.AreEqual(3333L, lines[1].EndMs);
        Assert.IsTrue(lines.All(l => l.Precision == TimingPrecision.Chunk && l.Text == "再说一次"));
    }

    [TestMethod]
    public async Task ManualRetryResumesAtFailedOverlapAndOnlyCollapsesMatchingTimeAndChannel()
    {
        var path = Audio(3500, ms => (short)(1000 + ms * 4));
        int calls = 0, firstEnd = 0, failedStart = 0;
        using var http = new HttpClient(new Handler((request, pcm) =>
        {
            Assert.IsLessThan((long)Budget, request.Content!.Headers.ContentLength!.Value);
            if (++calls == 1)
            {
                firstEnd = pcm.Length / 16;
                return Reply(new { segments = new[]
                {
                    new { start = 0.0, end = 0.3, text = "确认" },
                    new { start = (firstEnd - 100) / 1000d, end = (firstEnd - 50) / 1000d, text = "确认" }
                } });
            }
            int start = (int)Math.Round((pcm[0] - 1000) / 4d);
            Assert.IsTrue(start > 0 && start <= firstEnd - 100);
            if (calls == 2)
            {
                failedStart = start;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            Assert.AreEqual(failedStart, start);
            return Reply(new { segments = new[]
            {
                new { start = (firstEnd - start - 99) / 1000d, end = 0.3, text = "确认" },
                new { start = 0.5, end = 0.7, text = "确认" }
            } });
        }));
        var saved = new Dictionary<int, TranscriptLine[]>();
        var client = new ModelClient(Settings, http, Budget);
        Task<TranscriptLine[]> Run() => client.TranscribeTimelineAsync(path, false, "", saved, saved.Add, null, default);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(Run);
        Assert.AreEqual(2, calls);
        Assert.HasCount(1, saved);
        var lines = await Run();
        Assert.AreEqual(3, calls);
        Assert.HasCount(2, saved);
        CollectionAssert.AreEqual(new long[] { 0, firstEnd - 100, failedStart + 500 }, lines.Select(l => l.StartMs).ToArray());
        Assert.AreEqual(saved[0][0].Id, lines[0].Id);
        Assert.AreEqual(failedStart + 300L, lines[1].EndMs);
        Assert.AreEqual(firstEnd - 50L, saved[0][1].EndMs);
        CollectionAssert.AreEqual(lines, await Run());
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationOrOfflineSwitchAfterSavingPreventsFurtherUploads(bool offline)
    {
        bool previous = NetworkPolicy.Offline;
        using var stop = new CancellationTokenSource();
        int calls = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Reply(new { text = "已保存" });
        }));
        try
        {
            NetworkPolicy.Apply(false);
            var client = new ModelClient(Settings with { Url = "https://example.test/v1" }, http, Budget);
            var path = Audio(3500, _ => 7000);
            Task Run() => client.TranscribeTimelineAsync(path, false, "", null, (_, _) =>
            {
                if (offline) NetworkPolicy.Apply(true);
                else stop.Cancel();
            }, null, stop.Token);
            if (offline) await Assert.ThrowsExactlyAsync<InvalidOperationException>(Run);
            else await Assert.ThrowsAsync<OperationCanceledException>(Run);
            Assert.AreEqual(1, calls);
        }
        finally { NetworkPolicy.Apply(previous); }
    }
}
