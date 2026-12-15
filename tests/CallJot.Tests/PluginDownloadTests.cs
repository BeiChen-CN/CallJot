using System.Net;
using System.Security.Cryptography;
using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public class PluginDownloadTests
{
    private sealed class Response(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }
    private sealed class Callback(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory();
    private readonly SignedFixture signer = new();
    private readonly byte[] bytes = SignedFixture.Package(Id);
    private ReleaseIndex index = null!;
    private const ExtensionId Id = ExtensionId.VideoPlayer;
    private PluginCatalog CreateCatalog()
    {
        string manifest = Path.Combine(home.FullName, "plugins.sha256");
        File.WriteAllText(manifest, $"{Convert.ToHexString(SHA256.HashData(bytes))}  CallJot.VideoPlayer.zip");
        index = signer.Index(bytes);
        return new PluginCatalog(home.FullName, manifest, signer.Trust);
    }
    [TestCleanup] public void Clean() { signer.Dispose(); home.Delete(true); }

    [TestMethod]
    public async Task VersionSpecificDownloadIsOnlyVisibleWhenComplete()
    {
        var catalog = CreateCatalog();
        var events = new List<int>();
        using var http = new HttpClient(new Response(request =>
        {
            Assert.AreEqual($"https://github.com/BeiChen-CN/CallJot/releases/download/v{Updates.Current}/CallJot.VideoPlayer.zip", request.RequestUri!.AbsoluteUri);
            Assert.IsNull(request.Headers.Authorization);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        await catalog.DownloadAsync(Id, new Callback(p =>
        {
            Assert.AreEqual(p == 100, catalog.Installed(Id));
            events.Add(p);
        }), default, http, index);
        Assert.AreEqual(100, events.Last());
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Path.Combine(home.FullName, PluginCatalog.Package(Id))));
        Assert.IsEmpty(home.GetFiles("*.tmp"));
    }

    [TestMethod]
    public async Task CancellationAndBadHashesDoNotReplaceExistingPlugin()
    {
        var catalog = CreateCatalog();
        using var cancellation = new CancellationTokenSource();
        string installed = Path.Combine(home.FullName, PluginCatalog.Package(Id));
        File.WriteAllText(installed, "previous");
        using var http = new HttpClient(new Response(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
        await Assert.ThrowsAsync<OperationCanceledException>(() => catalog.DownloadAsync(Id,
            new Callback(_ => cancellation.Cancel()), cancellation.Token, http, index));
        Assert.AreEqual("previous", File.ReadAllText(installed));
        bytes[0]++;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => catalog.DownloadAsync(Id, new Progress<int>(), default, http, index));
        Assert.AreEqual("previous", File.ReadAllText(installed));
        Assert.IsEmpty(home.GetFiles("*.tmp"));
    }

    [TestMethod]
    public async Task MissingReleaseProvidesOfflineOptionWithoutInstallingErrorPage()
    {
        var catalog = CreateCatalog();
        using var http = new HttpClient(new Response(_ => new(HttpStatusCode.NotFound)));
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => catalog.DownloadAsync(Id, new Progress<int>(), default, http, index));
        Assert.Contains("离线安装", error.Message);
        Assert.IsFalse(catalog.Installed(Id));
    }
}
