using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CallJot.Plugins;

namespace CallJot.Tests;

internal sealed class SignedFixture : IDisposable
{
    private readonly ECDsa signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal string Trust(string name) => name == "test" ? signingKey.ExportSubjectPublicKeyInfoPem() : throw new InvalidDataException();
    internal byte[] Envelope(ReleaseIndex release)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(release);
        var signature = signingKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.SerializeToUtf8Bytes(new SignedIndex("test", Convert.ToBase64String(payload), Convert.ToBase64String(signature)));
    }
    internal static byte[] Package(ExtensionId id, int min = 1)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            using (var dll = archive.CreateEntry($"CallJot.{id}.dll", CompressionLevel.NoCompression).Open()) dll.Write(new byte[165000]);
            using var manifest = archive.CreateEntry("plugin.json").Open();
            JsonSerializer.Serialize(manifest, new { Name = PluginCatalog.Package(id), PluginVersion = "1.0.0", ApiMin = min, ApiMax = min,
                Architecture = "x64", MinimumHost = "1.4.0", Capability = id == ExtensionId.AudioPlayer ? PluginApi.AudioPlayback : PluginApi.VideoPlayback });
        }
        return output.ToArray();
    }
    internal ReleaseIndex Index(byte[] bytes)
    {
        var index = new ReleaseIndex(Updates.Current, "test", [new("CallJot.VideoPlayer.zip", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)), "x64", new(1,0,0),1,1,new(1,4,0),PluginApi.VideoPlayback)]);
        return ReleaseFeed.Verify(Envelope(index), Trust);
    }
    public void Dispose() => signingKey.Dispose();
}

[TestClass]
public class ReleaseSignatureTests
{
    [TestMethod]
    public void RulesRequireSignatureAndExactClientBuild()
    {
        using var signer = new SignedFixture();
        var client = new Version(4, 2, 1, 52);
        var rules = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Detection", "weixin.rules.json")));
        var release = new ReleaseIndex(Updates.Current, "", []) { WeixinClient = client, WeixinRules = rules };
        var proof = signer.Envelope(release);
        var accepted = Detection.DetectionRules.FromSigned(proof, client, signer.Trust);
        StringAssert.Contains(accepted.Status, "4.2.1.52");
        Assert.ThrowsExactly<InvalidDataException>(() => Detection.DetectionRules.FromSigned(proof, new(4,2,1,53), signer.Trust));
        Assert.ThrowsExactly<InvalidDataException>(() => Detection.DetectionRules.FromSigned(proof, null, signer.Trust));
        Assert.ThrowsExactly<InvalidDataException>(() => Detection.DetectionRules.FromSigned(proof, client));
    }

    [TestMethod]
    public void RejectsWrongSignerUnknownIdentityChangedPayloadAndUnsupportedArchitecture()
    {
        using var signer = new SignedFixture();
        using var other = new SignedFixture();
        var release = signer.Index([1, 2, 3]);
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseFeed.Verify(release.Proof, other.Trust));
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseFeed.Verify(release.Proof));
        var envelope = JsonSerializer.Deserialize<SignedIndex>(release.Proof)!;
        var modified = envelope with { Payload = Convert.ToBase64String("changed"u8) };
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseFeed.Verify(JsonSerializer.SerializeToUtf8Bytes(modified), signer.Trust));
        var wrong = release with { Assets = [release.Assets[0] with { Architecture = "x86" }] };
        Assert.ThrowsExactly<InvalidDataException>(() => ReleaseFeed.Verify(signer.Envelope(wrong), signer.Trust));
        var incompatible = release with { Assets = [release.Assets[0] with { ApiMin = 2, ApiMax = 2 }] };
        Assert.ThrowsExactly<InvalidDataException>(() => PluginCatalog.Compatible(incompatible, ExtensionId.VideoPlayer));
    }

    [TestMethod]
    public void CompatibleProofSurvivesHostCatalogChangesAndDisablePersistsAcrossRestarts()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            const ExtensionId id = ExtensionId.VideoPlayer;
            using var signer = new SignedFixture();
            var bytes = SignedFixture.Package(id);
            string download = Path.Combine(dir.FullName, "download.zip"), folder = Path.Combine(dir.FullName,"installed");
            File.WriteAllBytes(download, bytes);
            File.WriteAllBytes(Path.Combine(dir.FullName, ReleaseFeed.IndexName), signer.Index(bytes).Proof);
            var old = new PluginCatalog(folder, trustedKey: signer.Trust);
            old.Install(id, download);
            old.SetEnabled(id, false);
            var newer = new PluginCatalog(folder, Path.Combine(dir.FullName, "absent"), signer.Trust);
            Assert.IsFalse(newer.Enabled(id));
            Assert.ThrowsExactly<InvalidOperationException>(() => newer.Load<IPlayerPlugin>(id));
            newer.SetEnabled(id, true);
            Assert.AreEqual(new Version(1,0,0), newer.Inspect(id).PluginVersion);
            File.AppendAllText(Path.Combine(folder, PluginCatalog.Package(id)), "modified");
            Assert.ThrowsExactly<InvalidDataException>(() => newer.Inspect(id));
        }
        finally { dir.Delete(true); }
    }
}
