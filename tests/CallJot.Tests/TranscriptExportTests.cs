using System.Globalization;
using System.Net;
using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class TranscriptExportTests
{
    private static readonly RecordingFile Recording = new(@"C:\私人目录\电话.wav", TimeSpan.FromHours(101), 10, "已保存")
    {
        Created = new DateTimeOffset(2026, 1, 2, 12, 34, 56, TimeSpan.FromHours(8)),
        Contact = "王<甲>&乙",
        Bookmarks = [TimeSpan.FromHours(25) + TimeSpan.FromMilliseconds(9), TimeSpan.FromSeconds(1)],
        Summary = "另一版本的摘要"
    };

    private static TranscriptVersion Version(params TranscriptLine[] lines) => new(Guid.NewGuid(), Recording.RecordingId,
        Recording.MediaId, Recording.Created.AddDays(1), @"C:\私人目录\模型", "无时间正文", lines, "[链接](https://example.com)\r\n# 标题");

    [TestMethod]
    public void MarkdownKeepsSelectedVersionAndEscapesUntrustedFields()
    {
        var version = Version(new TranscriptLine(123, 1500, "<b>*测试*</b>\n- `代码` | \\", SpeechChannel.Remote, TimingPrecision.Segment),
            new TranscriptLine(0, 0, "没有时码", SpeechChannel.Microphone, TimingPrecision.Unknown));
        var text = TranscriptExport.Format(Recording, version, ".md");
        StringAssert.Contains(text, @"电话\.wav");
        StringAssert.Contains(text, "2026-01-02 12:34:56 +08:00");
        StringAssert.Contains(text, "模型");
        Assert.DoesNotContain("私人目录", text);
        Assert.DoesNotContain(Recording.Summary!, text);
        var annotated = TranscriptExport.Format(Recording, version, ".md", new Dictionary<TimeSpan, string> { [TimeSpan.FromSeconds(1)] = "<时间>" });
        Assert.Contains("00:00:01.000 &lt;时间&gt;", annotated);
        StringAssert.Contains(text, @"\[链接\]\(https\:\/\/example\.com\)<br>\# 标题");
        StringAssert.Contains(text, "- 00:00:01.000\n- 25:00:00.009");
        StringAssert.Contains(text, "- 我方：没有时码");
        StringAssert.Contains(text, @"00:00:00.123 – 00:00:01.500 王&lt;甲&gt;&amp;乙：&lt;b&gt;\*测试\*&lt;\/b&gt;<br>\- \`代码\` \| \\");
        StringAssert.Contains(TranscriptExport.Format(Recording, Version(), ".MD"), "无时间正文");
    }

    [TestMethod]
    [DataRow(".srt", ',')]
    [DataRow(".vtt", '.')]
    public void CuesRoundTripWithOverlapDuplicatesAndLongHours(string extension, char separator)
    {
        var repeated = new TranscriptLine(359999999, 360000015, "重复", SpeechChannel.Microphone, TimingPrecision.Segment);
        var version = Version(repeated,
            new TranscriptLine(60007, 360000000, "<i>&amp; -->\r\n \r\n{文本}", SpeechChannel.Remote, TimingPrecision.Segment),
            repeated, new TranscriptLine(359999999, 360000016, "混合", SpeechChannel.Mixed, TimingPrecision.Segment));
        var text = TranscriptExport.Format(Recording, version, extension);
        using var reader = new StringReader(text);
        if (extension == ".vtt")
        {
            Assert.AreEqual("WEBVTT", reader.ReadLine());
            Assert.AreEqual("", reader.ReadLine());
        }
        var cues = new List<(long Start, long End, string Payload)>();
        while (reader.ReadLine() is { } id)
        {
            Assert.AreEqual((cues.Count + 1).ToString(CultureInfo.InvariantCulture), id);
            var range = reader.ReadLine()!.Split(" --> ");
            Assert.HasCount(2, range);
            var payload = new List<string>();
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                Assert.IsFalse(line.Contains("-->") || line.Contains('<'));
                payload.Add(WebUtility.HtmlDecode(line));
            }
            cues.Add((ParseTime(range[0]), ParseTime(range[1]), string.Join('\n', payload)));
        }
        Assert.HasCount(4, cues);
        Assert.AreEqual((60007L, 360000000L, "王<甲>&乙：<i>&amp; -->\n{文本}"), cues[0]);
        Assert.AreEqual((359999999L, 360000015L, "我方：重复"), cues[1]);
        Assert.AreEqual(cues[1], cues[2]);
        Assert.AreEqual((359999999L, 360000016L, "混合"), cues[3]);

        long ParseTime(string value)
        {
            StringAssert.Matches(value, new System.Text.RegularExpressions.Regex($@"^[0-9]{{2,}}:[0-5][0-9]:[0-5][0-9][{separator}][0-9]{{3}}$"));
            var fields = value.Split(':', separator);
            return long.Parse(fields[0]) * 3600000 + int.Parse(fields[1]) * 60000 + int.Parse(fields[2]) * 1000 + int.Parse(fields[3]);
        }
    }

    [TestMethod]
    [DataRow(".srt")]
    [DataRow(".vtt")]
    public void SubtitlesRejectPartialOrMissingTiming(string extension)
    {
        var valid = new TranscriptLine(1, 20, "有时码", SpeechChannel.Remote, TimingPrecision.Segment);
        foreach (var version in new[]
        {
            Version(), Version(valid with { Text = " \r\n" }), Version(valid, valid with { Precision = TimingPrecision.Unknown }),
            Version(valid, valid with { Precision = TimingPrecision.Chunk }), Version(valid with { StartMs = -1 }),
            Version(valid with { EndMs = 1 }), Version(valid with { EndMs = 0 })
        })
        {
            var error = Assert.ThrowsExactly<InvalidDataException>(() => TranscriptExport.Format(Recording, version, extension));
            StringAssert.Contains(error.Message, "起止时间");
        }
    }
}
