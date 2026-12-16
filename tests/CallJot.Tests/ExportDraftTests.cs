using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public class ExportDraftTests
{
    private static readonly RecordingFile FileInfo = new(@"C:\Private\客户甲 13812345678.wav", TimeSpan.FromMinutes(2), 99, "已保存")
    { Contact = "客户甲", Source = "微信", Bookmarks = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20)] };
    private static readonly TranscriptVersion Draft = new(Guid.NewGuid(), FileInfo.RecordingId, FileInfo.MediaId, DateTimeOffset.Now,
        "Model", "旧版本的原文，不可回退", [
            new(100, 1300, "客户甲的电话 138-1234-5678", SpeechChannel.Remote, TimingPrecision.Segment) { Annotation = "附注 11010519491231002X" },
            new(500, 1700, "独立声道", SpeechChannel.Microphone, TimingPrecision.Segment),
            new(5000, 8300, "后半段", SpeechChannel.Remote, TimingPrecision.Segment)], "全篇摘要 6222 1234 5678 9999");

    [TestMethod]
    public void ScopeExcludesUnselectedTextAndImagesBeforeCreatingPreview()
    {
        var options = new ExportOptions { IncludeImages = true, Metadata = false, FromMs = 1000, ToMs = 5000,
            Speakers = new HashSet<string> { "客户甲" }, MaskNumbers = true, CustomWords = "客户甲" };
        var document = TranscriptExport.Prepare(FileInfo, Draft, ".docx", options, loadImage: time =>
        {
            Assert.AreEqual(TimeSpan.FromSeconds(1), time);
            return [42];
        });
        foreach (string term in new[] { "后半段", "全篇摘要", "独立声道", "客户甲", "110105", "5678", "旧版本", "微信" })
            Assert.DoesNotContain(term, document.Text);
        Assert.Contains("电话", document.Text);
        Assert.Contains("00:00:00.100", document.Text);
        Assert.AreEqual(1, document.Blocks().Count(b => b.Image != null));
        var edited = document.Edited("仅保留标题");
        Assert.IsEmpty(edited.Images);
        Assert.AreEqual("客户甲的电话 138-1234-5678", Draft.Lines[0].Text);
        Assert.ThrowsExactly<InvalidDataException>(() => TranscriptExport.Prepare(FileInfo, Draft, ".md", options with { FromMs = 90000 }));
    }

    [TestMethod]
    [DataRow("13812345678")]
    [DataRow("+86 138 1234 5678")]
    [DataRow("010-12345678")]
    [DataRow("11010519491231002X")]
    [DataRow("6222123456789999987")]
    [DataRow("6222 1234 5678 9999")]
    public void MaskWholeIdentifiersAndOrdinaryTimeRemainsReadable(string value)
    {
        var mask = new ExportMask(new() { MaskNumbers = true });
        Assert.AreEqual("号码【已遮蔽】 · 12:25", mask.Apply("号码" + value + " · 12:25"));
    }

    [TestMethod]
    public void ReexportDoesNotReplaceAnEditedNotebookOrLeaveUnlinkedAttachments()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var vault = new VaultSettings { Enabled = true, Folder = root.FullName };
            var document = TranscriptExport.Prepare(FileInfo, Draft, ".md", new() { IncludeImages = true },
                loadImage: t => t.TotalSeconds == 1 ? [1,2,3] : null);
            string target = ReportWriter.Archive(vault, FileInfo, Draft, document);
            string key = document.Images.Keys.Single();
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(target)!, key)));
            Assert.Contains("无可用截图", File.ReadAllText(target));
            File.WriteAllText(target, "手动修改");
            string another = ReportWriter.Archive(vault, FileInfo, Draft, document.Edited("第二份"));
            Assert.AreNotEqual(target, another);
            Assert.AreEqual("手动修改", File.ReadAllText(target));
            Assert.AreEqual("第二份", File.ReadAllText(another));
            Assert.IsFalse(Directory.Exists(Path.Combine(Path.GetDirectoryName(another)!, "assets")));
            Assert.ThrowsExactly<IOException>(() => ReportWriter.Archive(vault with { Template = "../outside" }, FileInfo, Draft, document));
            Assert.ThrowsExactly<IOException>(() => ReportWriter.Archive(vault with { Enabled = false }, FileInfo, Draft, document));
        }
        finally { root.Delete(true); }
    }
}
