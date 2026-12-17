using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public class CommitmentTests
{
    [TestMethod]
    public void QuestionOnlyReturnsExactEvidenceInTheProvidedVersion()
    {
        var source = new TranscriptLine(1000, 1500, "会议地点在北京。", SpeechChannel.Remote, TimingPrecision.Segment);
        var draft = new TranscriptVersion(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Base", "", [source], "费用不详");
        Assert.AreEqual(source, CallEvidence.Find(draft, "会议地点在哪里？").Single());
        Assert.IsEmpty(CallEvidence.Find(draft, "费用多少？"));
        Assert.IsEmpty(CallEvidence.Find(draft with { Lines = [] }, "会议地点在哪里？"));
        Assert.IsEmpty(CallEvidence.Find(draft, "？"));
    }

    [TestMethod]
    public void ConfirmedCommitmentKeepsOriginalTimingAndSurvivesSummaryChanges()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var db = new LibraryDatabase(root.FullName);
            var file = new RecordingFile(Path.Combine(root.FullName, "a.wav"), TimeSpan.FromMinutes(1), 4000, "已保存") { Source = "QQ" };
            db.Import(file);
            var profile = new ContactProfile { Name = "同名", Source = "QQ" };
            db.LinkContact(file, profile);
            var line = new TranscriptLine(1300, 4000, "我会明天确认2.5万元的预算。", SpeechChannel.Remote, TimingPrecision.Segment);
            var version = new TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.Now, "测试", line.Text, [line]);
            db.SaveVersion(version);
            var task = Commitment.Suggest(version, new DateTimeOffset(2026, 12, 31, 23, 55, 0, TimeSpan.FromHours(8))).Single();
            Assert.AreEqual("2027-01-01", task.Due);
            Assert.AreEqual("对方", task.Owner);
            var corrected = TranscriptRevision.Edit(version, line.Id, line.Text, "小林", false, false, "", null);
            Assert.AreEqual("小林", Commitment.Suggest(corrected, file.Created).Single().Owner);
            Assert.AreEqual("", Commitment.From(corrected, corrected.Lines[0] with { Text = "请确认预算。" }, file.Created).Owner);
            Assert.Contains("25000 元", task.Numbers);
            Assert.IsEmpty(db.Tasks());
            Assert.ThrowsExactly<InvalidDataException>(() => db.ConfirmTask(task with { Quote = "错误引用" }));
            Assert.ThrowsExactly<InvalidDataException>(() => db.ConfirmTask(task with { MediaId = Guid.NewGuid() }));
            db.ConfirmTask(task with { Done = true });
            db.SaveVersion(version with { Summary = "新的摘要" });
            Assert.IsEmpty(db.Tasks(contactId: Guid.NewGuid()));
            var saved = db.Tasks(contactId: profile.Id).Single();
            Assert.IsTrue(saved.Done);
            Assert.AreEqual(1300L, saved.Milliseconds);
            db.ConfirmTask(saved with { Done = false });
            Assert.IsFalse(db.Tasks(file.MediaId).Single().Done);
            var uncertain = Commitment.From(version, line with { Text = "请今天或明天处理。", Channel = SpeechChannel.Mixed }, file.Created);
            Assert.AreEqual("", uncertain.Due);
            Assert.AreEqual("", uncertain.Owner);
            Assert.AreEqual("", Commitment.From(version, line with { Text = "今天开会。请提前准备材料。" }, file.Created).Due);
        }
        finally { root.Delete(true); }
    }
}
