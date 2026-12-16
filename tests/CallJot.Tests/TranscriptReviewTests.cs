using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class TranscriptReviewTests
{
    [TestMethod]
    public void HeuristicReportsSpecificReasonsAndLeavesClearSpeechUnmarked()
    {
        var line = new TranscriptLine(0, 4000, "明天会议改到三点。", SpeechChannel.Mixed, TimingPrecision.Segment);
        Assert.IsNull(TranscriptReview.Hint(line));
        Assert.AreEqual("连续重复词", TranscriptReview.Hint(line with { Text = "你好你好你好" }));
        Assert.AreEqual("缺少逐句时码", TranscriptReview.Hint(line with { Precision = TimingPrecision.Chunk }));
        Assert.AreEqual("疑似未识别内容", TranscriptReview.Hint(line with { Text = "听不清" }));
        Assert.AreEqual("相对时长偏长的文字", TranscriptReview.Hint(line with { Text = new string('字', 30), EndMs = 300 }));
    }

    [TestMethod]
    public void ConfirmedTitleAvoidsReservedNamesAndExistingFilesAndCanBeUndone()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "original.wav");
            using (var writer = new Audio.PcmOutput(File.Create(path))) writer.Write(new float[48000], 48000);
            var file = RecordingStore.Read(new FileInfo(path)) with { Title = "客户/会议" };
            var db = new LibraryDatabase(root.FullName);
            db.Import(file);
            Assert.AreEqual("_CON.wav", TranscriptReview.SuggestedName(file with { Title = "CON" }));
            var conflict = Path.Combine(root.FullName, "客户_会议.wav");
            File.WriteAllText(conflict, "unchanged");
            var name = TranscriptReview.SuggestedName(file);
            Assert.AreEqual("客户_会议 (1).wav", name);
            db.Rename(file, name);
            db.Rename(db.Query().Single(), file.Name);
            var restored = db.Query().Single();
            Assert.AreEqual(file.MediaId, restored.MediaId);
            Assert.AreEqual(path, restored.Path);
            Assert.AreEqual("unchanged", File.ReadAllText(conflict));
        }
        finally { root.Delete(true); }
    }
}
