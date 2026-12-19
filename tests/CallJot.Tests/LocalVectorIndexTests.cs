using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public class LocalVectorIndexTests
{
    private sealed class MockOllamaHandler : HttpMessageHandler
    {
        public readonly List<string[]> EmbedBatches = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/show")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { capabilities = new[] { "embedding" } }) };
            if (request.RequestUri.AbsolutePath == "/api/embed")
            {
                var doc = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                var input = doc.GetProperty("input").Deserialize<string[]>()!;
                EmbedBatches.Add(input);
                var vectors = input.Select(s => s.Contains("北京") || s.Contains("城市") ? new[] { 1f, 0f } : new[] { 0f, 1f }).ToArray();
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { embeddings = vectors }) };
            }
            return new(HttpStatusCode.NotFound);
        }
    }

    [TestMethod]
    public async Task CachesInvalidatesAndPurgesLocalVectorsOnProtection()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var db = new LibraryDatabase(dir.FullName);
            var file = new RecordingFile(Path.Combine(dir.FullName, "a.wav"), TimeSpan.FromSeconds(10), 1000, "已保存")
            {
                Created = DateTimeOffset.UtcNow, ModifiedTicks = 1, Contact = "测试", Source = "微信"
            };
            db.Import(file);
            var l1 = new TranscriptLine(0, 3000, "今天下午三点在北京开会", SpeechChannel.Remote, TimingPrecision.Segment);
            var l2 = new TranscriptLine(3000, 6000, "明天整理项目周报", SpeechChannel.Microphone, TimingPrecision.Segment);
            var version = new TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.UtcNow, "Whisper Base", "原文", [l1, l2]);
            db.SaveVersion(version);

            var calls = new[] { new ReviewCall(file, version, [], null, false) };
            using var handler = new MockOllamaHandler();
            using var http = new HttpClient(handler);

            // First query embeds query + 2 lines and stores 2 vectors in SQLite.
            var first = await LocalReviewIndex.AskAsync(calls, "哪个城市开会", "bge-m3", CancellationToken.None, http, db);
            Assert.HasCount(1, first);
            Assert.AreEqual(l1.Id, first[0].Line.Id);
            Assert.AreEqual(2, LocalReviewIndex.VectorCount(db, "bge-m3"));
            Assert.HasCount(3, handler.EmbedBatches[0]);

            // Second query reuses cached vectors and only sends the query text.
            var second = await LocalReviewIndex.AskAsync(calls, "哪个城市开会", "bge-m3", CancellationToken.None, http, db);
            Assert.HasCount(1, second);
            Assert.HasCount(1, handler.EmbedBatches[1]);

            // Protecting the recording automatically purges its cached vectors and returns empty results.
            db.SetProtection(file, true);
            var third = await LocalReviewIndex.AskAsync(calls, "哪个城市开会", "bge-m3", CancellationToken.None, http, db);
            Assert.IsEmpty(third);
            Assert.AreEqual(0, LocalReviewIndex.VectorCount(db));
        }
        finally { dir.Delete(true); }
    }
}
