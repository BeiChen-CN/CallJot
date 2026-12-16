using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace CallJot.Storage;

internal static class PdfReport
{
    // A4 at 144 dpi. Rasterize locally so readers need neither the Windows font nor the original attachments.
    private const int Width = 1190, Height = 1684, Margin = 90;
    private const int ContentWidth = Width - 2 * Margin, ContentHeight = Height - 2 * Margin;

    internal static void Write(Stream output, ExportDocument document)
    {
        using var encoded = new MemoryStream();
        var row = new byte[Width * 3];
        var writer = new PdfWriter(output);
        writer.Start();
        Render(document, page =>
        {
            encoded.SetLength(0);
            Compress(page, encoded, row);
            writer.AddPage(encoded.GetBuffer().AsSpan(0, (int)encoded.Length));
        });
        writer.Finish();
    }

    private static void Render(ExportDocument document, Action<Bitmap> emit)
    {
        using var page = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
        using var canvas = Graphics.FromImage(page);
        canvas.PageUnit = GraphicsUnit.Pixel;
        canvas.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
        canvas.Clear(Color.White);
        using var title = new Font("Microsoft YaHei UI", 38, FontStyle.Bold, GraphicsUnit.Pixel);
        using var heading = new Font("Microsoft YaHei UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var body = new Font("Microsoft YaHei UI", 22, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormatFlags.LineLimit) { Trimming = StringTrimming.None };
        float y = Margin;

        void NextPage()
        {
            canvas.Flush(FlushIntention.Sync);
            emit(page);
            canvas.Clear(Color.White);
            y = Margin;
        }

        foreach (var block in document.Blocks())
        {
            if (block.Image is { } png)
            {
                using var source = new MemoryStream(png, writable: false);
                using var image = Image.FromStream(source);
                float scale = Math.Min(1f, Math.Min((float)ContentWidth / image.Width, (float)ContentHeight / image.Height));
                int width = Math.Max(1, (int)MathF.Round(image.Width * scale));
                int height = Math.Max(1, (int)MathF.Round(image.Height * scale));
                if (y + height > Height - Margin) NextPage();
                canvas.DrawImage(image, (Width - width) / 2, (int)y, width, height);
                y += height + 12;
                continue;
            }

            var text = block.Text.AsSpan();
            if (text.IsWhiteSpace())
            {
                if (y > Margin) y += 14;
                continue;
            }
            var font = block.Heading switch { 0 => body, 1 => title, _ => heading };
            if (block.Heading > 0 && y + font.GetHeight(canvas) + 8 + body.GetHeight(canvas) > Height - Margin)
                NextPage();
            while (!text.IsEmpty)
            {
                if (y >= Height - Margin) NextPage();
                // Limit each GDI+ layout operation even when the whole transcript is one paragraph.
                var chunk = text[..Math.Min(text.Length, 16384)];
                var area = new RectangleF(Margin, y, ContentWidth, Height - Margin - y);
                var size = canvas.MeasureString(chunk, font, area.Size, format, out int fitted, out _);
                if (fitted == 0)
                {
                    if (y == Margin) throw new InvalidDataException("部分文字无法在 PDF 页面内排版。");
                    NextPage();
                    continue;
                }
                canvas.DrawString(chunk[..fitted], font, Brushes.Black, area, format);
                y += MathF.Ceiling(size.Height);
                text = text[fitted..];
            }
            y += 8;
        }
        canvas.Flush(FlushIntention.Sync);
        emit(page);
    }

    private static void Compress(Bitmap page, Stream target, byte[] row)
    {
        using var compressed = new ZLibStream(target, CompressionLevel.Fastest, leaveOpen: true);
        var pixels = page.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            // GDI+ stores padded BGR rows. PDF DeviceRGB expects contiguous RGB samples.
            for (int y = 0; y < Height; y++)
            {
                Marshal.Copy(pixels.Scan0 + y * pixels.Stride, row, 0, row.Length);
                for (int x = 0; x < row.Length; x += 3)
                    (row[x], row[x + 2]) = (row[x + 2], row[x]);
                compressed.Write(row);
            }
        }
        finally { page.UnlockBits(pixels); }
    }

    private sealed class PdfWriter(Stream output)
    {
        // Object 1 is the page tree, written last once all page references are known.
        private readonly List<long> offsets = [0, 0];
        private readonly List<int> pages = [];
        private long position;

        internal void Start()
        {
            WriteBytes("%PDF-1.4\n%声笺\n"u8);
            BeginObject(); // Object 2 draws each page's own /Im resource.
            const string draw = "q 595 0 0 842 0 0 cm /Im Do Q";
            Syntax($"<< /Length {draw.Length} >>\nstream\n{draw}\nendstream\nendobj\n");
        }

        internal void AddPage(ReadOnlySpan<byte> image)
        {
            int resource = BeginObject();
            Syntax($"<< /Type /XObject /Subtype /Image /Width {Width} /Height {Height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {image.Length} >>\nstream\n");
            WriteBytes(image);
            Syntax("\nendstream\nendobj\n");
            pages.Add(BeginObject());
            Syntax($"<< /Type /Page /Parent 1 0 R /Resources << /XObject << /Im {resource} 0 R >> >> /Contents 2 0 R >>\nendobj\n");
        }

        internal void Finish()
        {
            offsets[1] = position;
            Syntax($"1 0 obj\n<< /Type /Pages /MediaBox [0 0 595 842] /Count {pages.Count} /Kids [");
            foreach (int page in pages) Syntax($"{page} 0 R ");
            Syntax("] >>\nendobj\n");
            int root = BeginObject();
            Syntax("<< /Type /Catalog /Pages 1 0 R >>\nendobj\n");
            long xref = position;
            Syntax($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
            for (int i = 1; i < offsets.Count; i++) Syntax($"{offsets[i]:D10} 00000 n \n");
            Syntax($"trailer\n<< /Size {offsets.Count} /Root {root} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        }

        private int BeginObject()
        {
            int id = offsets.Count;
            offsets.Add(position);
            Syntax($"{id} 0 obj\n");
            return id;
        }

        private void Syntax(string text)
        {
            Span<byte> bytes = stackalloc byte[text.Length];
            Encoding.ASCII.GetBytes(text, bytes);
            WriteBytes(bytes);
        }

        private void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            output.Write(bytes);
            position += bytes.Length;
        }
    }
}
