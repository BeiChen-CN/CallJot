using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public sealed class ExtensionLifecycleTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private readonly SignedFixture signer = new();
    [TestCleanup] public void Cleanup() { signer.Dispose(); folder.Delete(true); }

    private string Pack(ExtensionId id, bool preview)
    {
        string name = PluginCatalog.Package(id);
        string package = Path.Combine(folder.FullName, name);
        string capability = id == ExtensionId.StatusAdapter ? PluginApi.SignalAdapter : PluginApi.TextProcessor;
        var version = new Version(1, 0, 0);
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            string dll = $"CallJot.{id}.dll";
            zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, dll), dll);
            using var json = zip.CreateEntry("plugin.json").Open();
            JsonSerializer.Serialize(json, new { Name = name, PluginVersion = version, ApiMin = 1, ApiMax = 1,
                Architecture = "x64", MinimumHost = Updates.Current, Capability = capability });
        }
        using var input = File.OpenRead(package);
        var asset = new ReleaseAsset(name, input.Length, Convert.ToHexString(SHA256.HashData(input)), "x64", version, 1, 1, Updates.Current, capability);
        File.WriteAllBytes(Path.Combine(folder.FullName, ReleaseFeed.IndexName), signer.Envelope(new ReleaseIndex(Updates.Current, "", [asset]) { Preview = preview }));
        return package;
    }

    [TestMethod]
    public async Task RealModulesRunOnlyWhenEnabledAndInstallIntoDifferentChannels()
    {
        string home = Path.Combine(folder.FullName, "installed");
        var stable = new PluginCatalog(home, trustedKey: signer.Trust);
        var preview = new PluginCatalog(home, trustedKey: signer.Trust, preview: true);
        var status = Pack(ExtensionId.StatusAdapter, false);
        stable.Install(ExtensionId.StatusAdapter, status);
        Assert.ThrowsExactly<InvalidDataException>(() => preview.Install(ExtensionId.StatusAdapter, status));
        var adapter = stable.Load<ICallSignalAdapter>(ExtensionId.StatusAdapter);
        Assert.AreEqual("微信 · 视频已接通", adapter.Describe(new("微信", true, true, true, true, true)));
        stable.SetEnabled(ExtensionId.StatusAdapter, false);
        Assert.ThrowsExactly<InvalidOperationException>(() => stable.Load<ICallSignalAdapter>(ExtensionId.StatusAdapter));
        var package = Pack(ExtensionId.TextCleanup, true);
        preview.Install(ExtensionId.TextCleanup, package);
        Assert.ThrowsExactly<InvalidDataException>(() => stable.Install(ExtensionId.TextCleanup, package));
        var processor = preview.Load<ITextProcessor>(ExtensionId.TextCleanup);
        var line = new TranscriptLine(1234, 2934, "  你好  世界  ", SpeechChannel.Remote, TimingPrecision.Segment) { Annotation = "留在本机" };
        var source = new TranscriptVersion(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Base", line.Text, [line], "旧摘要");
        var revised = await TextProcessing.ApplyAsync(source, processor, null, default);
        Assert.AreNotEqual(source.Id, revised.Id);
        Assert.AreEqual(line with { Text = "你好 世界" }, revised.Lines.Single());
        Assert.IsNull(revised.Summary);
        Assert.AreEqual("  你好  世界  ", source.Lines.Single().Text);
        preview.Remove(ExtensionId.TextCleanup);
        Assert.IsFalse(preview.Installed(ExtensionId.TextCleanup));
        Assert.IsTrue(stable.Installed(ExtensionId.StatusAdapter));
        Assert.IsFalse(stable.Enabled(ExtensionId.StatusAdapter));
        stable.Remove(ExtensionId.StatusAdapter);
        Assert.ThrowsExactly<InvalidOperationException>(() => stable.Load<ICallSignalAdapter>(ExtensionId.StatusAdapter));
    }

    private sealed class ChangedTime : ITextProcessor
    {
        public Task<IReadOnlyList<TextSegment>> ProcessAsync(IReadOnlyList<TextSegment> input, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TextSegment>>(new[] { input[0] with { StartMs = 5 } });
    }

    [TestMethod]
    public async Task ProcessorCannotRewriteTimeOrPublishAHostUpgradeFromPreview()
    {
        var original = new TranscriptVersion(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.Now, "Base", "原稿",
            [new(100, 900, "原稿", SpeechChannel.Mixed, TimingPrecision.Segment)]);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => TextProcessing.ApplyAsync(original, new ChangedTime(), null, default));
        var release = new ReleaseIndex(new(9, 1, 0), "", [new("CallJot-win-x64.zip", 10, new string('f', 64), "x64")]) { Preview = true };
        Assert.AreEqual("v9.1.0-preview", release.Tag);
        Assert.ThrowsExactly<InvalidDataException>(() => new HostInstallation(false, true).Choose(release));
    }
}
