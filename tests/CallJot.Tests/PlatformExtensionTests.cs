using CallJot.Detection;
using CallJot.Settings;
using CallJot.Storage;
using System.Drawing;
using System.Drawing.Imaging;

namespace CallJot.Tests;

[TestClass]
public class PlatformExtensionTests
{
    [TestMethod]
    [DataRow(true, "Discord.exe", "Discord Popout", "voice-call-duration", "Disconnect", "Turn Off Camera")]
    [DataRow(false, "ms-teams.exe", "Microsoft Teams Meeting", "meeting-time", "Leave", "Turn camera off")]
    public void DistinctPlatformSignalsRejectChatAndDisconnectedStates(bool discord, string image, string title, string id, string exit, string camera)
    {
        var type = discord ? CallSource.Discord : CallSource.Teams;
        Assert.IsNull(new SourceSettings().MatchImage(image));
        var enabled = new SourceSettings { Weixin = false, Teams = !discord, Discord = discord };
        Assert.AreEqual(type, enabled.MatchImage(image));
        var signals = new ConferenceWindow(type);
        Assert.IsFalse(signals.Candidate("Chrome_WidgetWin_1", "Chat"));
        Assert.IsFalse(signals.Candidate("Qt515QWindowIcon", title));
        Assert.IsTrue(signals.Candidate("Chrome_WidgetWin_1", title));
        signals.Observe("", "Mute", false);
        signals.Observe(id, "00:06", true);
        signals.Observe("", discord ? "Leave" : "Disconnect", false);
        Assert.IsFalse(signals.Read("window").Ready);
        signals.Observe("", exit, false);
        Assert.IsTrue(signals.Read("window").Ready);
        Assert.IsFalse(signals.Read("window").Video);
        signals.Observe("", camera, false);
        Assert.IsTrue(signals.Read("window").Video);
        signals.Observe("", "Call ended", true);
        Assert.IsFalse(signals.Read("window").Ready);
    }

    [TestMethod, TestCategory("Desktop")]
    public async Task WindowsOcrReadsOnlyTheProvidedSyntheticBookmarkImage()
    {
        using var image = new Bitmap(850, 140);
        using var font = new Font("Arial", 54, FontStyle.Bold);
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.White);
            graphics.DrawString("PROJECT 2026", font, Brushes.Black, 10, 12);
        }
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        string content = await BookmarkOcr.RecognizeAsync(stream.ToArray(), default);
        Assert.Contains("2026", content);
    }

    [TestMethod]
    public void RemovingAnImageOrABookmarkRevokesSearchAndBlocksStaleUpdates()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var db = new LibraryDatabase(root.FullName);
            string path = Path.Combine(root.FullName, "sample.wav");
            using (var writer = new Audio.PcmOutput(File.Create(path))) writer.Write(new float[96000], 96000);
            var mark = TimeSpan.FromMilliseconds(100);
            byte[] data = [1, 2, 3];
            db.EndCapture(path, Guid.NewGuid(), null, false, DateTimeOffset.UtcNow, new[] { mark }, pictures: new Dictionary<TimeSpan, byte[]> { [mark] = data });
            var id = db.Query().Single().MediaId;
            db.SaveOcr(id, mark, data, "花园公寓");
            Assert.AreEqual(100L, db.Search("花园公寓").Single().StartMs);
            db.HideBookmarkImage(id, mark, true);
            Assert.IsEmpty(db.Search("花园公寓"));
            Assert.IsNull(db.OcrText(id, mark));
            Assert.ThrowsExactly<IOException>(() => db.SaveOcr(id, mark, data, "花园公寓"));
            db.HideBookmarkImage(id, mark, false);
            db.SaveOcr(id, mark, data, "花园公寓");
            db.SaveHistory(id, TimeSpan.Zero, Array.Empty<TimeSpan>());
            Assert.IsEmpty(db.Search("花园公寓"));
        }
        finally { root.Delete(true); }
    }
}
