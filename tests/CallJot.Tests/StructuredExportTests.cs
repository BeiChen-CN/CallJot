using System.Text.Json;
using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class StructuredExportTests
{
    private static readonly RecordingFile Recording = new(@"C:\private-path\recording.wav", null, 0, "已保存")
    {
        Contact = "private-contact", Text = "private-original", Summary = "private-recording-summary",
        PersonalTemplate = "private-template", OriginalPath = @"D:\private-source\recording.wav"
    };

    private static TranscriptVersion Version(params TranscriptLine[] lines) => new(Guid.Empty, Recording.RecordingId,
        Recording.MediaId, DateTimeOffset.UnixEpoch, "https://example.com/?key=private-credential", "private-body", lines, "private-summary");

    [TestMethod]
    public void JsonKeepsFilteredRowsInOrderWithExplicitTimingAndUnmodifiedUnicode()
    {
        const string text = "=中文，\"引号\"\r\n下一行\n结尾";
        var version = Version(
            new(360000001, 360000002, text, SpeechChannel.Remote, TimingPrecision.Chunk)
                { DisplayName = "【已遮蔽】", Annotation = "@批注", Favorite = true },
            new(0, 41, "逐句", SpeechChannel.Remote, TimingPrecision.Segment) { DisplayName = "" },
            new(50, 100, "无时间", SpeechChannel.Remote, TimingPrecision.Unknown));

        string json = StructuredExport.Format(Recording, version, ".JSON");
        Assert.DoesNotContain("private-", json);
        Assert.Contains("中文", json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.AreEqual(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("UTF-8", root.GetProperty("encoding").GetString());
        var rows = root.GetProperty("rows");
        Assert.AreEqual(3, rows.GetArrayLength());
        Assert.AreEqual(360000001L, rows[0].GetProperty("startMs").GetInt64());
        Assert.AreEqual(360000002L, rows[0].GetProperty("endMs").GetInt64());
        Assert.AreEqual("estimated", rows[0].GetProperty("timing").GetString());
        Assert.AreEqual("【已遮蔽】", rows[0].GetProperty("speaker").GetString());
        Assert.AreEqual(text, rows[0].GetProperty("text").GetString());
        Assert.AreEqual("@批注", rows[0].GetProperty("annotation").GetString());
        Assert.IsTrue(rows[0].GetProperty("favorite").GetBoolean());
        Assert.AreEqual("segment", rows[1].GetProperty("timing").GetString());
        Assert.AreEqual(0L, rows[1].GetProperty("startMs").GetInt64());
        Assert.AreEqual("", rows[1].GetProperty("speaker").GetString());
        Assert.AreEqual("unknown", rows[2].GetProperty("timing").GetString());
        Assert.AreEqual(JsonValueKind.Null, rows[2].GetProperty("startMs").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, rows[2].GetProperty("endMs").ValueKind);
        Assert.AreEqual("", rows[2].GetProperty("speaker").GetString());
    }

    [TestMethod]
    public void CsvQuotesEveryFieldAndKeepsEmbeddedDelimitersQuotesAndLineBreaks()
    {
        var version = Version(
            new(0, 123456789, "他说,\"你好\"\r\n下一行", SpeechChannel.Remote, TimingPrecision.Chunk)
                { DisplayName = "张,三", Annotation = "批注\n\",=1+1", Favorite = true },
            new(20, 99, "未知", SpeechChannel.Remote, TimingPrecision.Unknown) { DisplayName = "" },
            new(12, 12, "无效", SpeechChannel.Microphone, TimingPrecision.Segment));

        Assert.AreEqual("\"schemaVersion\",\"encoding\",\"startMs\",\"endMs\",\"timing\",\"speaker\",\"text\",\"annotation\",\"favorite\"\r\n" +
            "\"1\",\"UTF-8\",\"0\",\"123456789\",\"estimated\",\"张,三\",\"他说,\"\"你好\"\"\r\n下一行\",\"批注\n\"\",=1+1\",\"true\"\r\n" +
            "\"1\",\"UTF-8\",\"\",\"\",\"unknown\",\"\",\"未知\",\"\",\"false\"\r\n" +
            "\"1\",\"UTF-8\",\"\",\"\",\"unknown\",\"\",\"无效\",\"\",\"false\"\r\n",
            StructuredExport.Format(Recording, version, ".CSV"));
    }

    [TestMethod]
    [DataRow("=1+1")]
    [DataRow("+123")]
    [DataRow("-1")]
    [DataRow("@SUM(1,2)")]
    [DataRow("＝1")]
    [DataRow("＋1")]
    [DataRow("－1")]
    [DataRow("＠SUM(1,2)")]
    [DataRow("\uFEFF \u200B\u3000＝1")]
    [DataRow("  =1")]
    [DataRow("\t制表")]
    [DataRow("\r回车")]
    [DataRow("\n换行")]
    public void CsvNeutralizesFormulaPrefixesInEveryUserControlledColumn(string value)
    {
        var line = new TranscriptLine(1, 2, value, SpeechChannel.Remote, TimingPrecision.Segment)
            { DisplayName = value, Annotation = value };
        var csv = StructuredExport.Format(Recording, Version(line), ".csv");
        Assert.Contains($"\"segment\",\"'{value}\",\"'{value}\",\"'{value}\",\"false\"\r\n", csv);
    }

    [TestMethod]
    [DataRow(".json")]
    [DataRow(".csv")]
    public void RejectsCrossRecordingVersionsAndNeverFallsBackToUnfilteredBody(string extension)
    {
        var version = Version(new TranscriptLine(0, 50, "内容", SpeechChannel.Mixed, TimingPrecision.Segment));
        Assert.ThrowsExactly<InvalidDataException>(() => StructuredExport.Format(Recording, version with { RecordingId = Guid.Empty }, extension));
        Assert.ThrowsExactly<InvalidDataException>(() => StructuredExport.Format(Recording, version with { MediaId = Guid.Empty }, extension));
        Assert.ThrowsExactly<InvalidDataException>(() => StructuredExport.Format(Recording, Version(), extension));
    }
}
