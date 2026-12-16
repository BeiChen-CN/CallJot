using System.Drawing;
using System.Drawing.Imaging;
using CallJot.Storage;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace CallJot.Tests;

[TestClass]
public sealed class PdfReportTests
{
    [TestMethod]
    public async Task ChineseHeadingAndLineBreakRenderDistinctGlyphs()
    {
        using var stream = Export(new("# 口\n口<br>田", new Dictionary<string, byte[]>()));
        var pdf = await PdfDocument.LoadFromStreamAsync(stream);
        Assert.AreEqual(1u, pdf.PageCount);
        await Render(pdf, 0, page =>
        {
            // The closed outlines form continuous rows. Two identical missing-glyph boxes would have equal ink.
            var lines = new List<int>();
            int ink = 0;
            for (int y = 0; y < page.Height / 3; y++)
            {
                int row = 0;
                for (int x = 0; x < page.Width / 4; x++)
                    if (page.GetPixel(x, y).R < 150) row++;
                if (row == 0 && ink > 0)
                {
                    lines.Add(ink);
                    ink = 0;
                }
                ink += row;
            }
            Assert.HasCount(3, lines);
            Assert.IsGreaterThan(lines[1], lines[0], "标题应大于正文。");
            Assert.IsGreaterThan(lines[1], lines[2], "正文中的「田」应比「口」多出内部笔画。");
        });
    }

    [TestMethod]
    public async Task SingleUnbrokenParagraphWrapsAcrossPages()
    {
        using var stream = Export(new(new string('录', 5500), new Dictionary<string, byte[]>()));
        var pdf = await PdfDocument.LoadFromStreamAsync(stream);
        Assert.IsGreaterThanOrEqualTo(3u, pdf.PageCount);
        await Render(pdf, 1, page =>
        {
            // A full continuation page must contain text in all four quadrants.
            for (int top = 0; top < 2; top++)
                for (int left = 0; left < 2; left++)
                {
                    int dark = 0;
                    for (int y = top * page.Height / 2; y < (top + 1) * page.Height / 2; y += 6)
                        for (int x = left * page.Width / 2; x < (left + 1) * page.Width / 2; x += 6)
                            if (page.GetPixel(x, y).R < 150) dark++;
                    Assert.IsGreaterThan(100, dark);
                }
        });
    }

    [TestMethod]
    public async Task ScreenshotsKeepAspectAndMoveIntactToNextPage()
    {
        var images = new Dictionary<string, byte[]>
        {
            ["assets/1.png"] = Png(1200, 400, Color.Red),
            ["assets/2.png"] = Png(600, 1800, Color.Blue),
            ["assets/3.png"] = Png(600, 1800, Color.Green)
        };
        using var stream = Export(new("![截图](assets/1.png)\n![截图](assets/2.png)", images));
        var pdf = await PdfDocument.LoadFromStreamAsync(stream);
        Assert.AreEqual(2u, pdf.PageCount);
        await Render(pdf, 0, page => CheckImage(page, Color.Red, 3));
        await Render(pdf, 1, page => CheckImage(page, Color.Blue, 1d / 3));
    }

    private static IRandomAccessStream Export(ExportDocument document)
    {
        var stream = new MemoryStream();
        PdfReport.Write(stream, document);
        stream.Position = 0;
        return stream.AsRandomAccessStream();
    }

    private static async Task Render(PdfDocument pdf, uint index, Action<Bitmap> check)
    {
        using var page = pdf.GetPage(index);
        using var rendered = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(rendered, new PdfPageRenderOptions { DestinationWidth = 1190, DestinationHeight = 1684 });
        rendered.Seek(0);
        using var input = rendered.AsStreamForRead();
        using var bitmap = new Bitmap(input);
        check(bitmap);
    }

    private static byte[] Png(int width, int height, Color color)
    {
        using var bitmap = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(color);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static void CheckImage(Bitmap page, Color color, double ratio)
    {
        int left = page.Width, right = 0, top = page.Height, bottom = 0;
        for (int y = 0; y < page.Height; y += 4)
            for (int x = 0; x < page.Width; x += 4)
            {
                var pixel = page.GetPixel(x, y);
                if (Math.Abs(pixel.R - color.R) + Math.Abs(pixel.G - color.G) + Math.Abs(pixel.B - color.B) > 30) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
        Assert.IsTrue(right > left && bottom > top);
        Assert.AreEqual(ratio, (double)(right - left) / (bottom - top), 0.05);
    }
}
