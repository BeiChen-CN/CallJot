using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class WordReportTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    [TestMethod]
    public void ReportOpensFromRootRelationshipWithEditableChineseAndEscapedText()
    {
        using var output = new MemoryStream();
        WordReport.Write(output, new ExportDocument("# 通话记录\n\n## 摘要\n王&lt;甲&gt;&amp;乙：\\*原文\\*<br>  &lt;br&gt; 138****1234", new Dictionary<string, byte[]>()));
        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read);
        var root = Read(archive, "_rels/.rels").Elements(Rel + "Relationship").Single();
        Assert.AreEqual(R.NamespaceName + "/officeDocument", (string?)root.Attribute("Type"));
        var target = (string)root.Attribute("Target")!;
        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        var contentTypes = Read(archive, "[Content_Types].xml");
        Assert.AreEqual("application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml",
            (string?)contentTypes.Elements(types + "Override").Single(e => (string?)e.Attribute("PartName") == "/" + target).Attribute("ContentType"));
        var body = Read(archive, target).Element(W + "body")!;
        var paragraphs = body.Elements(W + "p").ToArray();
        Assert.AreEqual("通话记录", paragraphs[0].Value);
        Assert.AreEqual("", paragraphs[1].Value);
        Assert.AreEqual("摘要", paragraphs[2].Value);
        CollectionAssert.AreEqual(new[] { "王<甲>&乙：*原文*", "  <br> 138****1234" },
            paragraphs[3].Descendants(W + "t").Select(t => t.Value).ToArray());
        Assert.AreEqual(1, paragraphs[3].Descendants(W + "br").Count());
        Assert.AreEqual("preserve", (string?)paragraphs[3].Descendants(W + "t").Last().Attribute(XNamespace.Xml + "space"));
        var stylesRel = Read(archive, "word/_rels/document.xml.rels").Elements(Rel + "Relationship")
            .Single(e => (string?)e.Attribute("Type") == R.NamespaceName + "/styles");
        var styles = Read(archive, "word/" + stylesRel.Attribute("Target")!.Value);
        Assert.AreEqual("Microsoft YaHei", (string?)styles.Descendants(W + "rFonts").First().Attribute(W + "eastAsia"));
        var heading = (string?)paragraphs[2].Descendants(W + "pStyle").Single().Attribute(W + "val");
        var style = styles.Elements(W + "style").Single(s => (string?)s.Attribute(W + "styleId") == heading);
        Assert.AreEqual("1", (string?)style.Descendants(W + "outlineLvl").Single().Attribute(W + "val"));
    }

    [TestMethod]
    public void LongTranscriptPreservesSupplementaryCharactersAcrossParagraphs()
    {
        string text = new string('字', 16383) + "\U00020000" + new string('文', 24000) + "结束";
        using var output = new MemoryStream();
        WordReport.Write(output, new ExportDocument(text, new Dictionary<string, byte[]>()));
        using var archive = new ZipArchive(output, ZipArchiveMode.Read);
        var paragraphs = Read(archive, "word/document.xml").Descendants(W + "p").ToArray();
        Assert.IsTrue(paragraphs.All(p => p.Value.Length < 32768));
        Assert.AreEqual(text, string.Concat(paragraphs.Select(p => p.Value)));
    }

    [TestMethod]
    public void InlinePicturesFitPageReuseMediaAndExcludeUnreferencedAttachments()
    {
        byte[] wide = Png(2000, 200), tall = Png(200, 2000);
        var images = new Dictionary<string, byte[]> { ["assets/1.png"] = wide, ["assets/2.png"] = tall, ["assets/3.png"] = Png(1, 1) };
        using var output = new MemoryStream();
        WordReport.Write(output, new ExportDocument("![截图](assets/1.png)\n正文\n![截图](assets/2.png)\n![截图](assets/1.png)\n![截图](https://example.com/a.png)", images));
        using var archive = new ZipArchive(output, ZipArchiveMode.Read);
        var relationships = Read(archive, "word/_rels/document.xml.rels").Elements(Rel + "Relationship").ToArray();
        Assert.IsFalse(relationships.Any(r => (string?)r.Attribute("TargetMode") == "External"));
        Assert.AreEqual(2, archive.Entries.Count(e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal)));
        var body = Read(archive, "word/document.xml").Element(W + "body")!;
        var inline = body.Descendants(Wp + "inline").ToArray();
        Assert.HasCount(3, inline);
        Assert.AreEqual(3, inline.Select(e => e.Element(Wp + "docPr")!.Attribute("id")!.Value).Distinct().Count());
        Assert.AreEqual("正文", body.Elements(W + "p").ElementAt(1).Value);
        var section = body.Element(W + "sectPr")!;
        var page = section.Element(W + "pgSz")!;
        var margins = section.Element(W + "pgMar")!;
        long width = ((long)page.Attribute(W + "w")! - (long)margins.Attribute(W + "left")! - (long)margins.Attribute(W + "right")!) * 635;
        long height = ((long)page.Attribute(W + "h")! - (long)margins.Attribute(W + "top")! - (long)margins.Attribute(W + "bottom")!) * 635;
        for (int i = 0; i < inline.Length; i++)
        {
            var id = inline[i].Descendants(A + "blip").Single().Attribute(R + "embed")!.Value;
            var rel = relationships.Single(e => (string?)e.Attribute("Id") == id);
            Assert.AreEqual(R.NamespaceName + "/image", (string?)rel.Attribute("Type"));
            using var part = archive.GetEntry("word/" + rel.Attribute("Target")!.Value)!.Open();
            using var actual = new MemoryStream();
            part.CopyTo(actual);
            CollectionAssert.AreEqual(i == 1 ? tall : wide, actual.ToArray());
            var extent = inline[i].Element(Wp + "extent")!;
            long cx = (long)extent.Attribute("cx")!, cy = (long)extent.Attribute("cy")!;
            Assert.IsTrue(cx > 0 && cx <= width && cy > 0 && cy <= height);
            Assert.AreEqual(i == 1 ? 0.1 : 10, (double)cx / cy, 0.0001);
        }
    }

    private static XElement Read(ZipArchive archive, string part)
    {
        using var stream = archive.GetEntry(part)!.Open();
        return XElement.Load(stream);
    }

    private static byte[] Png(int width, int height)
    {
        using var image = new Bitmap(width, height);
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }
}
