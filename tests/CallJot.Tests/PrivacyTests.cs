using CallJot.Settings;
using CallJot.Plugins;
using CallJot.Transcription;
using CallJot.Recording;

namespace CallJot.Tests;

[TestClass]
public class PrivacyTests
{
    private sealed class Denied : HttpMessageHandler
    {
        public int Attempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            throw new HttpRequestException("unexpected outbound request");
        }
    }

    [TestMethod]
    public async Task SwitchingOfflineCancelsTransfersAndForbidsNewCallsButAllowsLocalProcessing()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new ModelSettings().Edit(ModelMode.Chat, "https://example.invalid/v1", "test", "", false);
            var handler = new Denied();
            using var http = new HttpClient(handler);
            using var request = NetworkPolicy.Begin();
            string catalog = Path.Combine(dir.FullName, "plugins.sha256");
            File.WriteAllText(catalog, new string('a', 64) + "  CallJot.AI.zip");
            NetworkPolicy.Apply(true);
            Assert.IsTrue(request.IsCancellationRequested);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Updates.LatestAsync());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new PluginCatalog(dir.FullName, catalog)
                .DownloadAsync(ExtensionId.AI, new Progress<int>(), default, http));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new ModelClient(settings, http).SummarizeAsync("不上传", default));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => WhisperModel.Base.DownloadAsync(
                Path.Combine(dir.FullName, "model"), true, new Progress<long>(), default));
            Assert.AreEqual(0, handler.Attempts);
            Assert.IsGreaterThan(0L, DiskGuard.Available(dir.FullName));
            Assert.ThrowsExactly<IOException>(() => DiskGuard.Available(@"\\example.invalid\private"));
            var database = new CallJot.Storage.LibraryDatabase(dir.FullName);
            Assert.ThrowsExactly<IOException>(() => database.Backup(@"\\example.invalid\archive.zip", new AppSettings()));
            Assert.ThrowsExactly<IOException>(() => database.Restore("example.zip", @"\\example.invalid\restored"));
            NetworkPolicy.Apply(false);
            using var later = NetworkPolicy.Begin();
            Assert.IsFalse(later.IsCancellationRequested);
        }
        finally { NetworkPolicy.Apply(false); dir.Delete(true); }
    }
}
