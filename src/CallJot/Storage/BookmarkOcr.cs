using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace CallJot.Storage;

internal static class BookmarkOcr
{
    internal static async Task<string> RecognizeAsync(byte[] png, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? throw new InvalidOperationException("请先安装 Windows OCR 语言包。");
        using var source = new MemoryStream(png, false).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, source).AsTask(token);
        double scale = Math.Min(1, (double)OcrEngine.MaxImageDimension / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform { ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * scale)),
            ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * scale)) };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token);
        var result = await engine.RecognizeAsync(bitmap).AsTask(token);
        return string.Join("\n", result.Lines.Select(l => string.Join(engine.RecognizerLanguage.LanguageTag.StartsWith("zh", StringComparison.Ordinal) ? "" : " ", l.Words.Select(w => w.Text))));
    }
}

internal sealed partial class LibraryDatabase
{
    private const string OcrSchema = """
        CREATE TABLE IF NOT EXISTS bookmark_ocr(media_id TEXT NOT NULL, ticks INTEGER NOT NULL, body TEXT NOT NULL,
            PRIMARY KEY(media_id,ticks), FOREIGN KEY(media_id,ticks) REFERENCES bookmarks(media_id,ticks) ON DELETE CASCADE,
            FOREIGN KEY(media_id,ticks) REFERENCES bookmark_images(media_id,ticks) ON DELETE CASCADE);
        CREATE TRIGGER IF NOT EXISTS erase_ocr AFTER UPDATE OF hidden,png ON bookmark_images WHEN NEW.hidden=1 OR NEW.png<>OLD.png
            BEGIN DELETE FROM bookmark_ocr WHERE media_id=NEW.media_id AND ticks=NEW.ticks; END;
        CREATE TRIGGER IF NOT EXISTS ocr_removed AFTER DELETE ON bookmark_ocr BEGIN INSERT OR IGNORE INTO search_pending VALUES(OLD.media_id); END;
        CREATE TRIGGER IF NOT EXISTS ocr_saved AFTER INSERT ON bookmark_ocr BEGIN INSERT OR IGNORE INTO search_pending VALUES(NEW.media_id); END;
        """;

    internal void SaveOcr(Guid media, TimeSpan time, byte[] picture, string text)
    {
        lock (Gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("没有识别到可保存的文字。");
            if (Execute(db, tx, """
                INSERT OR REPLACE INTO bookmark_ocr SELECT i.media_id,i.ticks,@p2 FROM bookmark_images i JOIN media m ON m.id=i.media_id
                JOIN bookmarks b ON b.media_id=i.media_id AND b.ticks=i.ticks
                WHERE i.media_id=@p0 AND i.ticks=@p1 AND i.hidden=0 AND i.png=@p3 AND m.original_path IS NULL
                """, media.ToString("N"), time.Ticks, text, picture) != 1) throw new IOException("截图已移除或发生变化。");
            tx.Commit();
        }
    }
    internal string? OcrText(Guid media, TimeSpan time)
    {
        lock (Gate)
        {
            using var db = Open();
            using var cmd = Sql(db, null, "SELECT body FROM bookmark_ocr WHERE media_id=@p0 AND ticks=@p1", media.ToString("N"), time.Ticks);
            return cmd.ExecuteScalar() as string;
        }
    }
}
