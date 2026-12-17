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
    public void PendingAiFileChoicesStayRevokedAfterUnlock()
    {
        int? generation = 1;
        var services = new PluginServices(currentSession: () => generation);
        var export = PluginAccess.Capture(services);
        Assert.IsTrue(export.Active);
        generation = null;
        Assert.IsFalse(export.Active);
        var locked = PluginAccess.Capture(services);
        generation = 2;
        Assert.IsFalse(locked.Active);
        Assert.IsFalse(export.Active);
        Assert.IsTrue(PluginAccess.Capture(services).Active);
    }

    [TestMethod]
    public void HelloSurvivesCorruptionDeletionAndRestoringOldPreferencesUntilExplicitlyDisabled()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "settings.json");
            var locked = new AppSettings { RequireHello = true };
            locked.Save(path);
            File.WriteAllText(path, "{");
            Assert.IsTrue(AppSettings.Load(path, out var warning).RequireHello);
            Assert.IsNotNull(warning);
            File.Delete(path);
            Assert.IsTrue(AppSettings.Load(path, out _).RequireHello);
            File.WriteAllText(path, "{}");
            Assert.IsTrue(AppSettings.Load(path, out _).RequireHello);
            (locked with { RequireHello = false }).Save(path);
            Assert.IsFalse(AppSettings.Load(path, out _).RequireHello);
            File.WriteAllText(path, "{");
            Assert.IsFalse(AppSettings.Load(path, out _).RequireHello);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void FailedSettingsReplacementCannotDropAnExistingHelloRequirement()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "settings.json");
            var locked = new AppSettings { RequireHello = true };
            locked.Save(path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Throws<UnauthorizedAccessException>(() => new AppSettings().Save(path));
            File.Delete(path);
            Assert.IsTrue(AppSettings.Load(path, out _).RequireHello);
        }
        finally { dir.Delete(true); }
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
