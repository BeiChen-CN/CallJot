using System.Text;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class HotwordTests
{
    [TestMethod]
    public void NormalizeKeepsFirstSpellingAndOrderAcrossLineEndings()
    {
        var words = Hotwords.Normalize("  CallJot  \r\n\t\rＣＡＬＬＪＯＴ\nCafe\u0301\nCafé\r北京 大学\n");
        Assert.AreEqual("CallJot\nCafé\n北京 大学", words);
        Assert.AreEqual("CallJot、Café、北京 大学\n保留英文", Hotwords.Prompt(words, "保留英文"));
        Assert.AreEqual("CallJot、Café、北京 大学", Hotwords.Prompt(words, ""));
    }

    [TestMethod]
    public void EmptyVocabularyLeavesOriginalPromptIntact()
    {
        var extra = " \n" + new string('文', Hotwords.MaxPromptLength + 1);
        Assert.AreEqual(extra, Hotwords.Prompt(Hotwords.Normalize("\r\n \t"), extra));
    }

    [TestMethod]
    public void RejectsOversizeTermsAndVocabularyAfterDeduplicationWithoutTruncating()
    {
        var term = new string('词', Hotwords.MaxTermLength);
        Assert.AreEqual(term, Hotwords.Normalize(term + "\n" + term));
        Assert.ThrowsExactly<ArgumentException>(() => Hotwords.Normalize(term + "尾"));
        var words = string.Join("\n", Enumerable.Range(0, 8).Select(i => i + new string('字', 62))) + "尾";
        Assert.AreEqual(words, Hotwords.Normalize(words + "\n" + words));
        Assert.AreEqual(Hotwords.MaxPromptLength, Hotwords.Prompt(words, "").Length);
        Assert.ThrowsExactly<ArgumentException>(() => Hotwords.Normalize(words + "\n新"));
        Assert.ThrowsExactly<ArgumentException>(() => Hotwords.Normalize("北京\0大学"));
    }

    [TestMethod]
    public void CombinedPromptLimitIncludesSeparator()
    {
        var extra = new string('字', Hotwords.MaxPromptLength - 2);
        Assert.AreEqual("词\n" + extra, Hotwords.Prompt("词", extra));
        Assert.ThrowsExactly<ArgumentException>(() => Hotwords.Prompt("词", extra + "尾"));
    }

    [TestMethod]
    public async Task ImportAcceptsUtf8WithOrWithoutBomAndRejectsInvalidEmptyOrOversizeFiles()
    {
        var path = Path.GetTempFileName();
        try
        {
            foreach (bool bom in new[] { true, false })
            {
                await File.WriteAllTextAsync(path, "北京\r\n AI \nai", new UTF8Encoding(bom));
                Assert.AreEqual("北京\nAI", await Hotwords.ImportAsync(path));
            }
            await File.WriteAllBytesAsync(path, new byte[] { 0x41, 0xff });
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => Hotwords.ImportAsync(path));
            await File.WriteAllTextAsync(path, " \r\n");
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => Hotwords.ImportAsync(path));
            await File.WriteAllTextAsync(path, new string(' ', Hotwords.MaxFileBytes - 1) + "A");
            Assert.AreEqual("A", await Hotwords.ImportAsync(path));
            await File.AppendAllTextAsync(path, "B");
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => Hotwords.ImportAsync(path));
        }
        finally { File.Delete(path); }
    }
}
