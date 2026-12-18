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
    [DataRow("我下周一提交清单。", "2027-01-04")]
    [DataRow("请下下星期天提交。", "2027-01-17")]
    [DataRow("我会本周四付款。", "2026-12-31")]
    [DataRow("我明天提交材料。", "2027-01-01")]
    [DataRow("请大后天提交。", "2027-01-03")]
    [DataRow("请于2028年2月29日之前确认。", "2028-02-29")]
    [DataRow("请在2027/1/3交付。", "2027-01-03")]
    [DataRow("请在2027-02-29提交。", "")]
    [DataRow("周五之前提交。", "")]
    [DataRow("请在1月2号提交。", "")]
    [DataRow("明天开会，请提交预算。", "")]
    [DataRow("今天或下周三提交。", "")]
    [DataRow("明天不需要交付。", "")]
    public void DatesUseTheRecordedOffsetAndExcludeUncertainDeadlines(string quote, string expected)
    {
        var created = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.FromHours(-8));
        Assert.AreEqual(expected, CommitmentFacts.Deadline(quote, created));
    }

    [TestMethod]
    public void NumericDiscussionDoesNotCreateATaskWithoutAnActionOrCommitment()
    {
        var line = new TranscriptLine(0, 900, "我下周一提交编号007的报价。", SpeechChannel.Microphone, TimingPrecision.Segment);
        var version = new TranscriptVersion(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, "test", "",
            [line, line with { Id = Guid.NewGuid(), Text = "上次付款时间是周三。" }]);
        var only = Commitment.Suggest(version, new DateTimeOffset(2026, 12, 31, 20, 0, 0, TimeSpan.Zero)).Single();
        Assert.AreEqual("2027-01-04", only.Due);
        Assert.AreEqual("我方", only.Owner);
        Assert.AreEqual("编号007", only.Numbers);
    }

    [TestMethod]
    public void NumbersKeepLeadingZerosAndCurrencyAndSkipCalendarFragments()
    {
        var values = CommitmentFacts.Numbers("请在2027年1月3日提交，合同号A-00078，编号0012，预算2.5万美元，实付￥1,280.50，折扣5%。");
        Assert.AreEqual("合同号A-00078 · 编号0012 · 2.5万美元（25000 美元） · ￥1,280.50（1280.5 元） · 5%", values);
        Assert.Contains("待核对", CommitmentFacts.Numbers("$20欧元"));
        Assert.Contains("待核对", CommitmentFacts.Numbers("999999999999999999999999999999999999万元"));
        Assert.AreEqual("0.5亿元（50000000 元）", CommitmentFacts.Numbers("0.5亿元"));
        Assert.AreEqual("5万件（50000 件）", CommitmentFacts.Numbers("交付 2027-02-15，预计 5万件"));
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
            db.ConfirmTask(task with { Done = true, ReviewedNumbers = "核对为 24000 元" });
            db.SaveVersion(version with { Summary = "新的摘要" });
            Assert.IsEmpty(db.Tasks(contactId: Guid.NewGuid()));
            var saved = db.Tasks(contactId: profile.Id).Single();
            Assert.IsTrue(saved.Done);
            Assert.AreEqual("核对为 24000 元", saved.Numbers);
            Assert.AreEqual(line.Text, saved.Quote);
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
