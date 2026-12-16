using System.Security.Cryptography;
using CallJot.Audio;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class MediaOptionsTests
{
    [TestMethod]
    [DataRow(".mp4")]
    [DataRow(".wmv")]
    public void FourPresetsReachTheEncoderAndAffectSpaceBudget(string extension)
    {
        uint previous = 0;
        foreach (var preset in Enum.GetValues<VideoQuality>())
        {
            var options = new RecordingOptions { Quality = preset, Height = 1080, FrameRate = 30 };
            var profile = Video.LiveMovie.Profile("sample" + extension, options.Width, options.Height, options.FrameRate, preset);
            Assert.IsGreaterThan(previous, profile.Video.Bitrate);
            Assert.AreEqual(options.VideoBitrate, profile.Video.Bitrate);
            Assert.IsGreaterThan((long)profile.Video.Bitrate / 8, Recording.DiskGuard.BytesPerSecond(options, true));
            previous = profile.Video.Bitrate;
        }
    }

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    [TestCleanup] public void Cleanup() => folder.Delete(true);

    [TestMethod]
    public void NamesHandleInvalidCharactersUnicodeCollisionAndMissingContacts()
    {
        var options = new RecordingOptions();
        var date = new DateTime(2026, 1, 2, 3, 4, 5);
        Assert.AreEqual("20260102_未知联系人", options.FileStem(date, null, false));
        Assert.AreEqual("20260102_小_林_", options.FileStem(date, "小/林?", true));
        var custom = options with { Template = "{联系人}_{时间}_{类型}" };
        Assert.AreEqual("小林_030405_视频", custom.FileStem(date, "小林", true));
        Assert.IsFalse((options with { Template = "../{联系人}" }).Valid);
        Assert.AreEqual("_NUL", (options with { Template = "{联系人}" }).FileStem(date, "NUL", true));
        var store = new RecordingStore();
        string path = store.Reserve(folder.FullName, options, "小林", true);
        File.WriteAllText(path, "existing");
        string duplicate = store.Reserve(folder.FullName, options, "小林", true);
        Assert.AreNotEqual(path, duplicate);
        Assert.AreEqual("existing", File.ReadAllText(path));
        Assert.EndsWith(" (2).mp4", duplicate);
    }

    [TestMethod]
    [DataRow("Wav", 44100)]
    [DataRow("Mp3", 44100)]
    [DataRow("Mp3", 48000)]
    [DataRow("M4a", 44100)]
    [DataRow("M4a", 48000)]
    public void ExportProducesDecodableAudioAtSelectedRate(string format, int rate)
    {
        var options = new RecordingOptions { Audio = Enum.Parse<AudioFormat>(format), SampleRate = rate };
        var path = new RecordingStore().Reserve(folder.FullName, options, "测试", false);
        string pcm = path + ".capture";
        using (var writer = new PcmOutput(File.Create(pcm)))
        {
            var tone = Enumerable.Range(0, 96000).Select(i => MathF.Sin((i / 2) * .05f)).ToArray();
            writer.Write(tone, tone.Length);
        }
        AudioExportSession.Encode(pcm, path, options);
        using var file = new MediaFoundationReader(path);
        Assert.AreEqual(rate, file.WaveFormat.SampleRate);
        Assert.AreEqual(1000, file.TotalTime.TotalMilliseconds, 150);
        var bytes = new byte[32000];
        int n = file.Read(bytes, 0, bytes.Length);
        Assert.IsTrue(bytes.Take(n).Any(b => b > 0));
        Assert.IsTrue(RecordingStore.Read(new FileInfo(path)).Playable);
    }

    [TestMethod]
    public void PluginCannotBeSubstitutedOrInstalledUnderWrongIdentity()
    {
        var data = Path.Combine(folder.FullName, "plugin.zip");
        var zip = SignedFixture.Package(ExtensionId.AudioPlayer);
        File.WriteAllBytes(data, zip);
        string catalog = Path.Combine(folder.FullName, "plugins.sha256");
        File.WriteAllText(catalog, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(data))) + "  CallJot.AudioPlayer.zip");
        var plugins = new PluginCatalog(folder.FullName, catalog);
        plugins.Install(ExtensionId.AudioPlayer, data);
        Assert.IsTrue(plugins.Installed(ExtensionId.AudioPlayer));
        Assert.ThrowsExactly<InvalidDataException>(() => plugins.Install(ExtensionId.AI, data));
        File.WriteAllText(data, "tampered");
        Assert.ThrowsExactly<InvalidDataException>(() => plugins.Install(ExtensionId.AudioPlayer, data));
        CollectionAssert.AreEqual(zip, File.ReadAllBytes(Path.Combine(folder.FullName, PluginCatalog.Package(ExtensionId.AudioPlayer))));
        plugins.Remove(ExtensionId.AudioPlayer);
        Assert.IsFalse(plugins.Installed(ExtensionId.AudioPlayer));
    }

    [TestMethod]
    public void UpdateCheckUsesNumericVersionsAndRejectsUnexpectedTags()
    {
        Assert.IsTrue(Updates.ParseVersion("v1.10.1") > Updates.ParseVersion("v1.9.9"));
        Assert.ThrowsExactly<InvalidDataException>(() => Updates.ParseVersion("unknown"));
    }
}
