using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CallJot.Storage;
using Microsoft.Data.Sqlite;

namespace CallJot.Tests;

[TestClass]
public sealed class BookmarkBackupTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Archive => Path.Combine(root.FullName, "backup.zip");
    private string Destination => Path.Combine(root.FullName, "restored");
    private LibraryDatabase Database(string name) => new(Path.Combine(root.FullName, name));
    private static readonly TimeSpan First = TimeSpan.FromTicks(1234567);
    private static readonly TimeSpan Second = TimeSpan.FromTicks(7654321);

    [TestCleanup] public void Cleanup() => root.Delete(true);

    private static byte[] Picture(Color color)
    {
        using var frame = new Bitmap(2, 1);
        frame.SetPixel(0, 0, color);
        using var output = new MemoryStream();
        frame.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    private RecordingFile Capture(LibraryDatabase source, byte[]? second = null)
    {
        string path = Path.Combine(root.FullName, "sample.wav");
        using (var pcm = new Audio.PcmOutput(File.Create(path))) pcm.Write(new float[96000], 96000);
        source.EndCapture(path, Guid.NewGuid(), null, false, DateTimeOffset.UnixEpoch, new[] { First, Second },
            notes: new Dictionary<TimeSpan, string> { [First] = "原始备注" },
            pictures: new Dictionary<TimeSpan, byte[]> { [First] = Picture(Color.Red), [Second] = second ?? Picture(Color.Blue) });
        var file = source.Query().Single();
        source.HideBookmarkImage(file.MediaId, Second, true);
        return file;
    }

    [TestMethod]
    public void MovingToPrivateStorageRemovesVisibleOcrAndKeepsHiddenFramesPrivateOnRecovery()
    {
        var db = Database("source");
        var file = Capture(db);
        var image = db.BookmarkImage(file.MediaId, First).Image!;
        db.SaveOcr(file.MediaId, First, image, "敏感截图编号");
        Assert.AreEqual(file.MediaId, db.Search("敏感截图编号").Single().MediaId);
        string key = PrivateRecording.NewRecoveryCode();
        string path = db.Seal([file], "test-private-archive", key);
        Assert.IsEmpty(db.Search("敏感截图编号"));
        Assert.IsNull(db.OcrText(file.MediaId, First));
        Assert.IsNull(db.BookmarkImage(file.MediaId, First).Image);
        Assert.AreEqual(-1, File.ReadAllBytes(path).AsSpan().IndexOf(image));
        db.RestorePrivate(path, Destination, key);
        Assert.AreEqual("敏感截图编号", db.OcrText(file.MediaId, First));
        Assert.AreEqual(file.MediaId, db.Search("敏感截图编号").Single().MediaId);
        Assert.IsTrue(db.BookmarkImage(file.MediaId, Second).Hidden);
        Assert.IsNull(db.BookmarkImage(file.MediaId, Second).Image);
        CollectionAssert.AreEqual(image, db.BookmarkImage(file.MediaId, First).Image!);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RestoringIntoSourceRemapsBothFramesAndPreservesReversibleHiding(bool encrypted)
    {
        string? password = encrypted ? "local-backup-password" : null;
        var db = Database("source");
        Guid original = Capture(db).MediaId;
        byte[] first = db.BookmarkImage(original, First).Image!;
        db.Backup(Archive, new() { Vault = new() { Enabled = true, Folder = root.FullName, IncludeImages = true } }, password);
        if (encrypted)
            Assert.AreEqual(-1, File.ReadAllBytes(Archive).AsSpan().IndexOf(first));
        else
        {
            using var zip = ZipFile.OpenRead(Archive);
            using var manifest = zip.GetEntry("manifest.json")!.Open();
            var data = JsonNode.Parse(manifest)!;
            Assert.AreEqual("", data["Settings"]!["Vault"]!["Folder"]!.GetValue<string>());
            var images = data["BookmarkImages"]!.AsArray();
            var item = images.Single(i => i!["Ticks"]!.GetValue<long>() == First.Ticks)!;
            Assert.AreEqual(original, item["MediaId"]!.GetValue<Guid>());
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(first)), item["Sha256"]!.GetValue<string>());
            using var frame = zip.GetEntry($"images/{original:N}/{First.Ticks}.png")!.Open();
            CollectionAssert.AreEqual(SHA256.HashData(first), SHA256.HashData(frame));
        }
        db.HideBookmarkImage(original, First, true);
        db.HideBookmarkImage(original, Second, false);
        byte[] second = db.BookmarkImage(original, Second).Image!;
        var settings = db.Restore(Archive, Destination, password);
        Assert.IsFalse(settings.Vault.Enabled);
        Assert.AreEqual("", settings.Vault.Folder);
        Guid copy = db.Query().Single(f => f.MediaId != original).MediaId;
        Assert.AreEqual("原始备注", db.BookmarkNotes(copy)[First]);
        CollectionAssert.AreEqual(first, db.BookmarkImage(copy, First).Image!);
        Assert.IsTrue(db.BookmarkImage(copy, Second).Hidden);
        Assert.IsNull(db.BookmarkImage(copy, Second).Image);
        db.HideBookmarkImage(copy, Second, false);
        CollectionAssert.AreEqual(second, db.BookmarkImage(copy, Second).Image!);
        Assert.IsTrue(db.BookmarkImage(original, First).Hidden);
        Assert.IsFalse(db.BookmarkImage(original, Second).Hidden);
        Assert.IsEmpty(Directory.GetFiles(settings.OutputDirectory, "*.png", SearchOption.AllDirectories));
    }

    [TestMethod]
    public void MissingRecordingKeepsCurrentFramesAndOmitsRemovedBookmarks()
    {
        var source = Database("source");
        var file = Capture(source);
        source.SaveHistory(file.MediaId, TimeSpan.Zero, new[] { First });
        File.Delete(file.Path);
        source.Scan(root.FullName, []);
        source.Backup(Archive, new());
        var target = Database("target");
        target.Restore(Archive, Destination);
        Assert.IsTrue(target.Query().Single().Missing);
        CollectionAssert.AreEqual(source.BookmarkImage(file.MediaId, First).Image!, target.BookmarkImage(file.MediaId, First).Image!);
        Assert.IsFalse(target.BookmarkImage(file.MediaId, Second).Hidden);
        Assert.IsNull(target.BookmarkImage(file.MediaId, Second).Image);
    }

    [TestMethod]
    public void LegacyManifestWithoutImagesStillRestoresBookmarksAndNotes()
    {
        var source = Database("source");
        var file = new RecordingFile(Path.Combine(root.FullName, "old.wav"), TimeSpan.FromSeconds(1), 10, "已保存")
            { Missing = true, Bookmarks = [First] };
        source.Import(file);
        source.SaveBookmarkNote(file.MediaId, First, "旧版备注");
        source.Backup(Archive, new());
        RewriteManifest((_, manifest) =>
        {
            manifest["Version"] = 1;
            manifest.Remove("BookmarkImages");
            manifest["Settings"]!.AsObject().Remove("Vault");
        });
        var target = Database("target");
        target.Restore(Archive, Destination);
        Assert.AreEqual("旧版备注", target.BookmarkNotes(file.MediaId)[First]);
        Assert.IsNull(target.BookmarkImage(file.MediaId, First).Image);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void EmptyOrDamagedHiddenImageDoesNotProduceAPartialBackup(bool empty)
    {
        var source = Database("source");
        Capture(source, empty ? [] : [137, 80, 78, 71]);
        Assert.Throws<InvalidDataException>(() => source.Backup(Archive, new()));
        Assert.IsFalse(File.Exists(Archive));
        Assert.IsEmpty(root.GetFiles("*.tmp"));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("digest")]
    [DataRow("duplicate")]
    [DataRow("orphan")]
    [DataRow("damaged")]
    [DataRow("empty")]
    [DataRow("downgrade")]
    public void InvalidAttachmentsLeaveNoImportedRowsOrExtractedFiles(string damage)
    {
        var source = Database("source");
        var file = Capture(source);
        source.Backup(Archive, new());
        RewriteManifest((zip, manifest) =>
        {
            var images = manifest["BookmarkImages"]!.AsArray();
            var item = images.Single(i => i!["Hidden"]!.GetValue<bool>())!;
            string path = $"images/{file.MediaId:N}/{Second.Ticks}.png";
            switch (damage)
            {
                case "missing": zip.GetEntry(path)!.Delete(); break;
                case "digest": item["Sha256"] = new string('0', 64); break;
                case "duplicate": images.Add(item.DeepClone()); break;
                case "orphan": manifest["Calls"]![0]!["Media"]![0]!["Bookmarks"]!.AsArray().RemoveAt(1); break;
                case "downgrade": manifest["Version"] = 1; break;
                default:
                    byte[] invalid = damage == "empty" ? [] : new byte[128];
                    item["Bytes"] = invalid.Length;
                    item["Sha256"] = Convert.ToHexString(SHA256.HashData(invalid));
                    Replace(zip, path, invalid);
                    break;
            }
        });
        var target = Database("target");
        Directory.CreateDirectory(Destination);
        Assert.Throws<InvalidDataException>(() => target.Restore(Archive, Destination));
        Assert.IsEmpty(target.Query());
        Assert.IsEmpty(Directory.GetFileSystemEntries(Destination));
    }

    [TestMethod]
    public void ImageInsertFailureRollsBackMediaAndEarlierInserts()
    {
        var source = Database("source");
        Capture(source);
        source.Backup(Archive, new());
        var target = Database("target");
        using (var connection = target.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER reject_picture BEFORE INSERT ON bookmark_images
                BEGIN SELECT RAISE(ABORT, 'rejected'); END;
                """;
            command.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => target.Restore(Archive, Destination));
        Assert.IsEmpty(target.Query());
        Assert.IsEmpty(Directory.GetFileSystemEntries(Destination));
    }

    private void RewriteManifest(Action<ZipArchive, JsonObject> change)
    {
        using var zip = ZipFile.Open(Archive, ZipArchiveMode.Update);
        JsonObject manifest;
        using (var stream = zip.GetEntry("manifest.json")!.Open()) manifest = JsonNode.Parse(stream)!.AsObject();
        change(zip, manifest);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        Replace(zip, "manifest.json", bytes);
        Replace(zip, "manifest.sha256", Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes))));
    }

    private static void Replace(ZipArchive zip, string name, byte[] bytes)
    {
        zip.GetEntry(name)!.Delete();
        using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        output.Write(bytes);
    }
}
