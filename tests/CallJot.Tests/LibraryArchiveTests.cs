using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.Data.Sqlite;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class LibraryArchiveTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Archive => Path.Combine(root.FullName, "library.zip");
    private string Destination => Path.Combine(root.FullName, "restored");
    private LibraryDatabase Database(string name) => new(Path.Combine(root.FullName, name));

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    private RecordingFile Audio(string directory, byte marker)
    {
        string path = Path.Combine(root.CreateSubdirectory(directory).FullName, "同名.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(8000, 16, 1)))
        {
            var samples = new byte[160000];
            samples[^1] = marker;
            writer.Write(samples, 0, samples.Length);
        }
        return RecordingStore.Read(new FileInfo(path)) with
        {
            Contact = "合成样本", Source = "微信", SplitChannels = true,
            Created = new DateTimeOffset(2025, 2, 1, 16, 30, 0, TimeSpan.FromHours(8)),
            Text = "测试文字", Summary = "测试摘要", Resume = TimeSpan.FromTicks(1234567),
            Bookmarks = [TimeSpan.Zero, TimeSpan.FromTicks(4567890)]
        };
    }

    [TestMethod]
    public void EmptyLibraryCreatesFreshFolderAndRemovesCredentialsFromModelUrl()
    {
        var source = Database("source");
        source.Backup(Archive, new AppSettings
        {
            Ai = new() { Url = "https://example.invalid/?key=private", EncryptedKey = "private" }
        });
        var target = Database("target");
        var settings = target.Restore(Archive, Destination);
        Assert.AreEqual(Destination, Path.GetDirectoryName(settings.OutputDirectory));
        Assert.IsEmpty(Directory.GetFileSystemEntries(settings.OutputDirectory));
        Assert.AreEqual("", settings.Ai.Url);
        Assert.IsNull(settings.Ai.EncryptedKey);
        Assert.IsEmpty(target.Query());
    }

    [TestMethod]
    public void RestoringTwiceRetainsEachSummaryTimelineAndDoesNotGrantFolderAccess()
    {
        var db = Database("original");
        var file = Audio("recordings", 9);
        db.Import(file);
        var version = new Plugins.TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.Now, "Base", "原句", []);
        db.SaveVersion(version);
        db.SaveSummary(new(Guid.NewGuid(), version.Id, DateTimeOffset.Now, "会议纪要", "local", "首份摘要"));
        db.SaveSummary(new(Guid.NewGuid(), version.Id, DateTimeOffset.Now, "待办清单", "local", "第二份摘要"));
        db.Backup(Archive, new() { WatchFolder = root.FullName });
        var restored = Database("restored");
        Assert.AreEqual("", restored.Restore(Archive, Destination).WatchFolder);
        restored.Restore(Archive, Destination);
        var files = restored.Query();
        Assert.HasCount(2, files);
        foreach (var copy in files)
        {
            var versions = restored.Versions(copy.MediaId);
            Assert.HasCount(2, versions);
            Assert.AreEqual("测试摘要", restored.Summaries(versions.Single(v => v.Text == "测试文字").Id).Single().Text);
            var draft = versions.Single(v => v.Text == "原句");
            CollectionAssert.AreEqual(new[] { "第二份摘要", "首份摘要" }, restored.Summaries(draft.Id).Select(s => s.Text).ToArray());
        }
    }

    [TestMethod]
    public void EncryptedBackupRejectsWrongPasswordAndTamperingAndRestoresOffline()
    {
        var source = Database("from");
        var target = Database("to");
        var file = Audio("files", 7);
        source.Import(file);
        const string password = "private test passphrase";
        source.Backup(Archive, new(), password);
        var bytes = File.ReadAllBytes(Archive);
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf("manifest.json"u8));
        Assert.ThrowsExactly<InvalidDataException>(() => target.Restore(Archive, Destination, "invalid"));
        bytes[^1] ^= 1;
        File.WriteAllBytes(Archive, bytes);
        Assert.ThrowsExactly<InvalidDataException>(() => target.Restore(Archive, Destination, password));
        Assert.IsEmpty(target.Query());
        bytes[^1] ^= 1;
        File.WriteAllBytes(Archive, bytes);
        target.Restore(Archive, Destination, password);
        CollectionAssert.AreEqual(File.ReadAllBytes(file.Path), File.ReadAllBytes(target.Query().Single().Path));
    }

    [TestMethod]
    [DataRow(262144)]
    [DataRow(524311)]
    public void AuthenticatedBlocksSupportRandomReadsAndDetectInteriorChanges(int size)
    {
        byte[] data = RandomNumberGenerator.GetBytes(size);
        using var raw = File.Create(Archive);
        using (var writer = new EncryptedArchiveStream(raw, "test key", true)) writer.Write(data);
        raw.Position = 0;
        using (var reader = new EncryptedArchiveStream(raw, "test key", false))
        {
            reader.Seek(-5, SeekOrigin.End);
            Assert.AreEqual((int)data[^5], reader.ReadByte());
            reader.Position = 0;
            byte[] restored = new byte[size];
            reader.ReadExactly(restored);
            CollectionAssert.AreEqual(data, restored);
        }
        raw.Position = 40;
        int value = raw.ReadByte();
        raw.Position = 40;
        raw.WriteByte((byte)(value ^ 1));
        raw.Position = 0;
        using var damaged = new EncryptedArchiveStream(raw, "test key", false);
        Assert.ThrowsExactly<InvalidDataException>(() => damaged.ReadByte());
    }

    [TestMethod]
    public void BackupExcludesBothServiceCredentialsAndPrivateVocabulary()
    {
        var speech = new ModelService { Enabled = true, Url = "https://audio.test/v1", Model = "voice", EncryptedKey = "private-audio" };
        var summary = new ModelService { Enabled = true, Url = "https://summary.test/v1", Model = "summary", EncryptedKey = "private-chat" };
        var local = new ModelSettings { Hotwords = "internal-vocabulary" }.WithServices(speech, summary);
        Database("from").Backup(Archive, new() { Ai = local });
        using (var zip = ZipFile.OpenRead(Archive))
        using (var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open()))
        {
            string manifest = reader.ReadToEnd();
            foreach (var secret in new[] { "private-audio", "private-chat", "internal-vocabulary" }) Assert.DoesNotContain(secret, manifest);
        }
        var restored = Database("to").Restore(Archive, Destination).Ai;
        Assert.AreEqual(speech with { EncryptedKey = null }, restored.SpeechService);
        Assert.AreEqual(summary with { EncryptedKey = null }, restored.SummaryService);
        Assert.AreEqual("", restored.Hotwords);
        var localSpeech = speech with { Url = "https://other.test/v1" };
        var merged = restored.RestoreServices(local.WithServices(localSpeech, new()));
        Assert.AreEqual(localSpeech, merged.SpeechService);
        Assert.AreEqual(restored.SummaryService, merged.SummaryService);
        Assert.AreEqual(local.Hotwords, merged.Hotwords);
    }

    [TestMethod]
    public void CleanAccountRestoresPortablePreferencesMediaHistoryAndTrashAcrossDirectories()
    {
        var active = Audio("old-a", 1);
        var other = Audio("old-b", 2) with { Status = "中断" };
        var trashed = Audio("old-trash", 3) with { RecordingId = active.RecordingId, OriginalPath = active.Path };
        var missing = Audio("old-missing", 4) with { Missing = true };
        File.Delete(missing.Path);
        var source = Database("source");
        source.ImportMany([active, other, trashed, missing]);
        var settings = new AppSettings
        {
            AutoRecordEnabled = false, OutputDirectory = Path.GetDirectoryName(active.Path)!, MicrophoneDeviceId = "old-device",
            Ai = new() { Mode = ModelMode.Chat, Url = "https://example.invalid/v1", Model = "test", EncryptedKey = "secret-key" },
            Sources = new() { QQ = true, Rules = [new(Detection.CallSource.Weixin, "wxid_private", "private-peer")] },
            Recording = new() { SplitChannels = true, SampleRate = 44100 },
            Appearance = new() { Mode = ThemeMode.Dark, BackgroundPath = Path.Combine(root.FullName, "private-image.png") },
            Island = new() { Monitor = "old-monitor", Scale = 110 }
        };
        source.Backup(Archive, settings);
        using (var zip = ZipFile.OpenRead(Archive))
        using (var stream = new StreamReader(zip.GetEntry("manifest.json")!.Open()))
        {
            string json = stream.ReadToEnd();
            foreach (var value in new[] { "secret-key", "old-device", "private-image", "old-monitor", "old-a", "wxid_private", "private-peer" })
                Assert.IsFalse(json.Contains(value, StringComparison.Ordinal));
        }
        var target = Database("clean");
        var restored = target.Restore(Archive, Destination);
        Assert.AreEqual(Destination, Path.GetDirectoryName(restored.OutputDirectory));
        Assert.IsFalse(restored.AutoRecordEnabled);
        Assert.AreEqual(settings.Recording, restored.Recording);
        Assert.AreEqual(settings.Ai with { EncryptedKey = null }, restored.Ai);
        Assert.AreEqual(settings.Appearance with { BackgroundPath = null }, restored.Appearance);
        Assert.AreEqual(settings.Island with { Monitor = null }, restored.Island);
        Assert.IsNull(restored.MicrophoneDeviceId);
        var files = Database("clean").Scan(restored.OutputDirectory, []).ToDictionary(f => f.MediaId);
        Assert.HasCount(3, files);
        foreach (var original in new[] { active, other })
        {
            var copy = files[original.MediaId];
            Assert.AreEqual(restored.OutputDirectory, Path.GetDirectoryName(copy.Path));
            CollectionAssert.AreEqual(File.ReadAllBytes(original.Path), File.ReadAllBytes(copy.Path));
            Assert.AreEqual(original.RecordingId, copy.RecordingId);
            Assert.AreEqual(original.Contact, copy.Contact);
            Assert.AreEqual(original.Source, copy.Source);
            Assert.AreEqual(original.Created.Offset, copy.Created.Offset);
            Assert.AreEqual(original.Created, copy.Created);
            Assert.AreEqual(original.SplitChannels, copy.SplitChannels);
            Assert.AreEqual(original.Status, copy.Status);
            Assert.AreEqual(original.Length, copy.Length);
            Assert.AreEqual(original.Text, copy.Text);
            Assert.AreEqual(original.Summary, copy.Summary);
            Assert.AreEqual(original.Resume, copy.Resume);
            CollectionAssert.AreEqual(original.Bookmarks, copy.Bookmarks);
        }
        Assert.IsTrue(File.Exists(files[other.MediaId].Path + ".interrupted"));
        var absent = files[missing.MediaId];
        Assert.IsTrue(absent.Missing);
        Assert.IsFalse(File.Exists(absent.Path));
        Assert.AreEqual(missing.Status, absent.StoredStatus);
        CollectionAssert.AreEqual(missing.Bookmarks, absent.Bookmarks);
        var recycled = target.Query(true).Single();
        Assert.AreEqual(active.RecordingId, recycled.RecordingId);
        Assert.AreEqual(trashed.MediaId, recycled.MediaId);
        Assert.AreEqual(Path.Combine(restored.OutputDirectory, active.Name), recycled.OriginalPath);
        CollectionAssert.AreEqual(File.ReadAllBytes(trashed.Path), File.ReadAllBytes(recycled.Path));
    }

    [TestMethod]
    public void RestoreIntoSourceKeepsOriginalsAndRemapsTheWholeCallTogether()
    {
        var first = Audio("first", 1);
        var second = Audio("second", 2) with { RecordingId = first.RecordingId, OriginalPath = first.Path };
        var db = Database("existing");
        db.ImportMany([first, second]);
        db.Backup(Archive, new());
        db.SaveText(first.RecordingId, "后续编辑", null);
        var restored = db.Restore(Archive, Path.GetDirectoryName(first.Path)!);
        var originals = db.Query();
        var original = originals.Single(f => f.MediaId == first.MediaId);
        Assert.AreEqual(first.Path, original.Path);
        Assert.AreEqual("后续编辑", original.Text);
        var copy = originals.Single(f => f.MediaId != first.MediaId);
        Assert.AreEqual(restored.OutputDirectory, Path.GetDirectoryName(copy.Path));
        Assert.AreNotEqual(first.RecordingId, copy.RecordingId);
        Assert.AreEqual(first.Text, copy.Text);
        CollectionAssert.AreEqual(File.ReadAllBytes(first.Path), File.ReadAllBytes(copy.Path));
        var trashCopy = db.Query(true).Single(f => f.MediaId != second.MediaId);
        Assert.AreEqual(copy.RecordingId, trashCopy.RecordingId);
        Assert.AreEqual(copy.Path, trashCopy.OriginalPath);
        CollectionAssert.AreEqual(second.Bookmarks, trashCopy.Bookmarks);
    }

    [TestMethod]
    [DataRow("media")]
    [DataRow("manifest")]
    [DataRow("path")]
    [DataRow("extra")]
    [DataRow("duplicate")]
    public void CorruptionOrUntrustedNamesLeaveNoActivatedRecordsOrFiles(string damage)
    {
        var source = Database("source");
        source.ImportMany([Audio("a", 1), Audio("b", 2)]);
        source.Backup(Archive, new());
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Update))
        {
            var last = zip.Entries.Last(e => e.FullName.StartsWith("media/", StringComparison.Ordinal));
            if (damage == "media")
            {
                using var file = last.Open();
                file.Seek(-1, SeekOrigin.End);
                file.WriteByte(99);
            }
            else if (damage is "extra" or "duplicate")
                zip.CreateEntry(damage == "extra" ? "../escape.wav" : last.FullName, CompressionLevel.NoCompression);
            else
            {
                JsonNode manifest;
                using (var file = zip.GetEntry("manifest.json")!.Open()) manifest = JsonNode.Parse(file)!;
                var call = manifest["Calls"]![0]!;
                if (damage == "path") call["Media"]![0]!["Name"] = "..\\escape.wav";
                else call["Text"] = "修改后的文字";
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
                ReplaceEntry(zip, "manifest.json", bytes);
                if (damage == "path")
                    ReplaceEntry(zip, "manifest.sha256", Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes))));
            }
        }
        var existing = Audio("existing", 3);
        var target = Database("target");
        target.Import(existing);
        Directory.CreateDirectory(Destination);
        Assert.Throws<InvalidDataException>(() => target.Restore(Archive, Destination));
        Assert.AreEqual(existing.MediaId, target.Query().Single().MediaId);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Destination));
        Assert.IsFalse(File.Exists(Path.Combine(root.FullName, "escape.wav")));
    }

    private static void ReplaceEntry(ZipArchive zip, string name, byte[] bytes)
    {
        zip.GetEntry(name)!.Delete();
        using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        output.Write(bytes);
    }

    [TestMethod]
    public void DatabaseFailureRollsBackExtractedMediaAndEarlierRows()
    {
        var source = Database("source");
        var first = Audio("a", 1);
        source.ImportMany([first, Audio("b", 2) with { RecordingId = first.RecordingId, OriginalPath = first.Path }]);
        source.Backup(Archive, new());
        var target = Database("target");
        using (var connection = target.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER reject_trash BEFORE INSERT ON media WHEN NEW.original_path IS NOT NULL
                BEGIN SELECT RAISE(ABORT, 'rejected'); END;
                """;
            command.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => target.Restore(Archive, Destination));
        Assert.IsEmpty(target.Query());
        Assert.IsEmpty(target.Query(true));
        Assert.IsEmpty(Directory.GetFileSystemEntries(Destination));
    }

    [TestMethod]
    public void BackupFailureLeavesNoPartialFileAndCannotReplaceAnotherBackup()
    {
        var source = Database("source");
        var file = Audio("a", 1);
        source.Import(file);
        using (File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => source.Backup(Archive, new()));
        Assert.IsFalse(File.Exists(Archive));
        Assert.IsEmpty(root.GetFiles("*.tmp"));
        source.Backup(Archive, new());
        byte[] expected = File.ReadAllBytes(Archive);
        Assert.Throws<IOException>(() => source.Backup(Archive, new()));
        CollectionAssert.AreEqual(expected, File.ReadAllBytes(Archive));
    }
}
