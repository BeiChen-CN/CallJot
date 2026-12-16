using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class PluginContractTests
{
    [TestMethod]
    public void InstallerSelectionSkipsUnrequestedPluginsAndRejectsInvalidFlags()
    {
        CollectionAssert.AreEqual(new[] { ExtensionId.AudioPlayer, ExtensionId.AI }, MainWindow.SetupChoices("101"));
        Assert.AreEqual(ExtensionId.VideoPlayer, MainWindow.SetupChoices("010").Single());
        foreach (var flags in new[] { null, "000", "1", "1111", "11x" }) Assert.IsEmpty(MainWindow.SetupChoices(flags));
    }

    [TestMethod]
    public void ContractRangeAndCapabilityMustBothMatch()
    {
        int api = PluginApi.Version;
        Assert.IsTrue(PluginApi.Supports(api, api, PluginApi.AudioPlayback));
        Assert.IsTrue(PluginApi.Supports(api, api + 1, PluginApi.VideoPlayback));
        Assert.IsTrue(PluginApi.Supports(1, api, PluginApi.Transcription));
        Assert.IsFalse(PluginApi.Supports(api + 1, api + 2, PluginApi.Transcription));
        Assert.IsFalse(PluginApi.Supports(1, api - 1, PluginApi.AudioPlayback));
        Assert.IsFalse(PluginApi.Supports(0, api, PluginApi.VideoPlayback));
        Assert.IsFalse(PluginApi.Supports(1, api, "ai.unknown"));
    }

    [TestMethod]
    public async Task TakesKeepSeparateBookmarksAndShareTheRecordingTranscript()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var duration = TimeSpan.FromSeconds(10);
            var first = new RecordingFile(Path.Combine(root.FullName, "first.wav"), duration, 4096, "已保存");
            var second = first with { Path = Path.Combine(root.FullName, "second.wav"), MediaId = Guid.NewGuid() };
            var database = new LibraryDatabase(root.FullName);
            database.ImportMany([first, second]);
            var take = database.Query().Single(item => item.MediaId == second.MediaId);
            IPluginServices services = PluginServices.Instance;
            var history = services.LoadHistory(take, duration);
            history.Resume = TimeSpan.FromSeconds(3);
            history.Add(TimeSpan.FromSeconds(2));
            history.Save();
            await services.SaveTextAsync(take, "原文", "摘要");

            var saved = new LibraryDatabase(root.FullName).Query();
            var original = saved.Single(item => item.MediaId == first.MediaId);
            Assert.AreEqual("原文", original.Text);
            Assert.AreEqual("摘要", original.Summary);
            Assert.AreEqual(TimeSpan.Zero, original.Resume);
            Assert.IsEmpty(original.Bookmarks);
            var resumed = services.LoadHistory(take, duration);
            Assert.AreEqual(TimeSpan.FromSeconds(3), resumed.Resume);
            Assert.AreEqual(TimeSpan.FromSeconds(2), resumed.Bookmarks.Single());
        }
        finally { root.Delete(true); }
    }
}
