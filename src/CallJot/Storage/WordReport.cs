using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CallJot.Storage;

internal static class WordReport
{
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private const int PageWidth = 11906, PageHeight = 16838, Margin = 1440; // A4, twips

    internal static void Write(Stream output, ExportDocument document)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        WritePart(archive, "[Content_Types].xml", new XElement(Types + "Types",
            new XElement(Types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "png"), new XAttribute("ContentType", "image/png")),
            ContentType("document", "document.main"), ContentType("styles", "styles")));
        WritePart(archive, "_rels/.rels", new XElement(Rel + "Relationships", Relationship("main", "officeDocument", "word/document.xml")));
        WritePart(archive, "word/styles.xml", Styles());

        // Only referenced images enter the package. ZipArchive allows one open entry at a time.
        var pictures = new Dictionary<byte[], Picture>();
        using (var xml = OpenPart(archive, "word/document.xml"))
        {
            xml.WriteStartElement("w", "document", W.NamespaceName);
            xml.WriteAttributeString("xmlns", "r", null, R.NamespaceName);
            xml.WriteAttributeString("xmlns", "wp", null, Wp.NamespaceName);
            xml.WriteAttributeString("xmlns", "a", null, A.NamespaceName);
            xml.WriteAttributeString("xmlns", "pic", null, Pic.NamespaceName);
            xml.WriteStartElement("w", "body", W.NamespaceName);
            int drawingId = 0;
            foreach (var block in document.Blocks())
            {
                if (block.Image is not { } png)
                {
                    WriteParagraph(xml, block.Text, block.Heading);
                    continue;
                }
                if (!pictures.TryGetValue(png, out var picture))
                {
                    picture = Picture.FromPng(pictures.Count + 1, png);
                    pictures.Add(png, picture);
                }
                picture.Paragraph(++drawingId).WriteTo(xml);
            }
            new XElement(W + "sectPr",
                new XElement(W + "pgSz", new XAttribute(W + "w", PageWidth), new XAttribute(W + "h", PageHeight)),
                new XElement(W + "pgMar", new XAttribute(W + "top", Margin), new XAttribute(W + "bottom", Margin),
                    new XAttribute(W + "left", Margin), new XAttribute(W + "right", Margin),
                    new XAttribute(W + "header", 720), new XAttribute(W + "footer", 720), new XAttribute(W + "gutter", 0))).WriteTo(xml);
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        WritePart(archive, "word/_rels/document.xml.rels", new XElement(Rel + "Relationships",
            Relationship("styles", "styles", "styles.xml"),
            pictures.Values.Select(p => Relationship(p.Id, "image", p.Target))));
        foreach (var picture in pictures.Values)
        {
            using var part = archive.CreateEntry("word/" + picture.Target, CompressionLevel.NoCompression).Open();
            part.Write(picture.Bytes);
        }
    }

    private static XmlWriter OpenPart(ZipArchive archive, string name) =>
        XmlWriter.Create(archive.CreateEntry(name, CompressionLevel.Fastest).Open(),
            new XmlWriterSettings { Encoding = Encoding.UTF8, CloseOutput = true });

    private static void WritePart(ZipArchive archive, string name, XElement root)
    {
        using var xml = OpenPart(archive, name);
        root.WriteTo(xml);
    }

    private static XElement ContentType(string part, string kind) => new(Types + "Override",
        new XAttribute("PartName", $"/word/{part}.xml"),
        new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.wordprocessingml.{kind}+xml"));

    private static XElement Relationship(string id, string kind, string target) => new(Rel + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", R.NamespaceName + "/" + kind), new XAttribute("Target", target));

    private static XElement Value(string element, object value) => new(W + element, new XAttribute(W + "val", value));

    private static XElement Styles() => new(W + "styles", new XAttribute(XNamespace.Xmlns + "w", W),
        new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "default", 1), new XAttribute(W + "styleId", "Normal"),
            Value("name", "Normal"),
            new XElement(W + "rPr",
                new XElement(W + "rFonts", new XAttribute(W + "ascii", "Calibri"), new XAttribute(W + "hAnsi", "Calibri"), new XAttribute(W + "eastAsia", "Microsoft YaHei")),
                Value("sz", 22), new XElement(W + "lang", new XAttribute(W + "eastAsia", "zh-CN")))),
        Enumerable.Range(1, 6).Select(level =>
            new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", $"Heading{level}"),
                Value("name", $"heading {level}"), Value("basedOn", "Normal"), Value("next", "Normal"), new XElement(W + "qFormat"),
                new XElement(W + "pPr", new XElement(W + "keepNext"), Value("outlineLvl", level - 1)),
                new XElement(W + "rPr", new XElement(W + "b"), Value("sz", Math.Max(24, 40 - level * 4))))));

    private static void WriteParagraph(XmlWriter xml, string text, int heading)
    {
        // Let Word paginate normally, keeping each paragraph below its character limit.
        const int limit = 16_384;
        int start = 0;
        do
        {
            int end = start + Math.Min(limit, text.Length - start);
            if (end < text.Length && char.IsSurrogatePair(text, end - 1)) end++;
            xml.WriteStartElement("w", "p", W.NamespaceName);
            if (start == 0 && heading > 0)
                new XElement(W + "pPr", Value("pStyle", $"Heading{heading}")).WriteTo(xml);
            xml.WriteStartElement("w", "r", W.NamespaceName);
            int segment = start;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c is not ('\n' or '\t') && XmlConvert.IsXmlChar(c)) continue;
                if (char.IsSurrogatePair(text, i))
                {
                    i++;
                    continue;
                }
                WriteText(xml, text, segment, i - segment);
                if (c is '\n' or '\t') xml.WriteElementString("w", c == '\n' ? "br" : "tab", W.NamespaceName, "");
                else WriteText(xml, "\uFFFD", 0, 1);
                segment = i + 1;
            }
            WriteText(xml, text, segment, end - segment);
            xml.WriteEndElement();
            xml.WriteEndElement();
            start = end;
        } while (start < text.Length);
    }

    private static void WriteText(XmlWriter xml, string text, int start, int count)
    {
        if (count == 0) return;
        xml.WriteStartElement("w", "t", W.NamespaceName);
        xml.WriteAttributeString("xml", "space", XNamespace.Xml.NamespaceName, "preserve");
        xml.WriteString(text.Substring(start, count));
        xml.WriteEndElement();
    }

    private sealed record Picture(string Id, byte[] Bytes, long Width, long Height)
    {
        internal string Target => $"media/{Id}.png";

        internal static Picture FromPng(int number, byte[] png)
        {
            ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (png.Length < 33 || !png.AsSpan().StartsWith(signature) ||
                BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(8)) != 13 || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
                throw new InvalidDataException("截图不是有效的 PNG 图片。");
            int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
            int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
            if (width <= 0 || height <= 0) throw new InvalidDataException("截图尺寸无效。");
            // One twip is 635 EMU. Leave space for the inline picture's baseline and paragraph spacing.
            double scale = Math.Min(9525, Math.Min((PageWidth - 2 * Margin) * 635d / width, (PageHeight - 2 * Margin - 720) * 635d / height));
            return new Picture($"image{number}", png, Math.Max(1, (long)Math.Round(width * scale)), Math.Max(1, (long)Math.Round(height * scale)));
        }

        internal XElement Paragraph(int drawingId)
        {
            var image = new XElement(Pic + "pic",
                new XElement(Pic + "nvPicPr",
                    new XElement(Pic + "cNvPr", new XAttribute("id", drawingId), new XAttribute("name", "截图")), new XElement(Pic + "cNvPicPr")),
                new XElement(Pic + "blipFill", new XElement(A + "blip", new XAttribute(R + "embed", Id)),
                    new XElement(A + "stretch", new XElement(A + "fillRect"))),
                new XElement(Pic + "spPr",
                    new XElement(A + "xfrm", new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)), Extent(A + "ext")),
                    new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst"))));
            var inline = new XElement(Wp + "inline", Extent(Wp + "extent"),
                new XElement(Wp + "docPr", new XAttribute("id", drawingId), new XAttribute("name", $"截图 {drawingId}")),
                new XElement(Wp + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", new XAttribute("noChangeAspect", 1))),
                new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", Pic.NamespaceName), image)));
            return new XElement(W + "p", new XElement(W + "r", new XElement(W + "drawing", inline)));
        }

        private XElement Extent(XName name) => new(name, new XAttribute("cx", Width), new XAttribute("cy", Height));
    }
}
