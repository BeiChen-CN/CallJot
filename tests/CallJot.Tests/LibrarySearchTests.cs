using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class LibrarySearchTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private LibraryDatabase Open() => new(Path.Combine(root.FullName, "profile"));
    private RecordingFile Take(string name = "录音.wav") =>
        new(Path.Combine(root.FullName, name), TimeSpan.FromMinutes(2), 3, "已保存") { Missing = true };

    private static TranscriptVersion Version(RecordingFile file, string text, params TranscriptLine[] lines) =>
        new(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.UnixEpoch, "本地模型", text, lines);

    private static void Execute(LibraryDatabase library, string sql)
    {
        using var db = library.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [TestCleanup] public void Cleanup() => root.Delete(true);

    [TestMethod]
    public void CaptureBookmarksKeepNotesAndRecoverDeletedFrames()
    {
        var db = Open();
        var path = Path.Combine(root.FullName, "sample.wav");
        using (var pcm = new Audio.PcmOutput(File.Create(path))) pcm.Write(new float[96000], 96000);
        byte[] png = [137, 80, 78, 71];
        var mark = TimeSpan.FromMilliseconds(500);
        db.EndCapture(path, Guid.NewGuid(), null, true, DateTimeOffset.Now, new[] { mark },
            notes: new Dictionary<TimeSpan, string> { [mark] = "确认日期" }, pictures: new Dictionary<TimeSpan, byte[]> { [mark] = png });
        var id = db.Query().Single().MediaId;
        Assert.AreEqual(500L, db.Search("确认日期").Single().StartMs);
        CollectionAssert.AreEqual(png, db.BookmarkImage(id, mark).Image!);
        db.HideBookmarkImage(id, mark, true);
        Assert.IsNull(db.BookmarkImage(id, mark).Image);
        db.HideBookmarkImage(id, mark, false);
        CollectionAssert.AreEqual(png, db.BookmarkImage(id, mark).Image!);
    }

    [TestMethod]
    public void SuggestedLabelsAreLocalUntilAcceptedAndKeepMediaIdentity()
    {
        var db = Open();
        var file = new RecordingFile(Path.Combine(root.FullName, "meeting.wav"), TimeSpan.FromSeconds(20), 512, "已保存")
            { Text = "你好。项目交付会议。再见。" };
        db.Import(file);
        var proposal = RecordingLabels.Suggest(file, null);
        Assert.AreEqual("项目交付会议", proposal.Title);
        Assert.IsNull(db.Query().Single().Title);
        db.SetLabels(file, proposal with { Tags = "里程碑、里程碑", Pinned = true, Favorite = true });
        var saved = db.Query().Single();
        Assert.AreEqual(file.MediaId, saved.MediaId);
        Assert.AreEqual(file.Path, saved.Path);
        Assert.AreEqual("里程碑", saved.Tags);
        Assert.AreEqual(file.MediaId, db.Search("里程碑").Single().MediaId);
        Assert.IsTrue(saved.Favorite && saved.Pinned);
        db.SetLabels(file, new("", "", false, false));
        Assert.IsEmpty(db.Search("里程碑"));
        Assert.AreEqual(file.Name, db.Query().Single().DisplayTitle);
    }

    [TestMethod]
    public void CombinedFiltersMatchWholeTagsAndPreserveCallColorAcrossEditsAndRestart()
    {
        var db = Open();
        var file = Take();
        var second = Take("second.wav") with { RecordingId = file.RecordingId };
        db.ImportMany([file, second, Take("unmarked.wav")]);
        db.SetLabels(file, new("标题", "预算,Delta,年度计划", true, true, 5));
        var files = Open().Query();
        var filter = new LabelFilter(5, true, true, "delta");
        Assert.HasCount(2, files.Where(filter.Matches).ToArray());
        var saved = files.Single(f => f.MediaId == file.MediaId);
        Assert.IsFalse((filter with { Tag = "计划" }).Matches(saved));
        Assert.IsFalse(filter.Matches(saved with { Favorite = false }));
        Assert.IsFalse(filter.Matches(saved with { Pinned = false }));
        Assert.IsFalse(filter.Matches(saved with { LabelColor = 1 }));
        db.SetLabels(saved, RecordingLabels.From(saved) with { Tags = "采购" });
        Assert.AreEqual(5, db.Query().Single(f => f.MediaId == second.MediaId).LabelColor);
        Assert.ThrowsExactly<ArgumentException>(() => db.SetLabels(saved, new("", "", false, false, 7)));
        db.SetLabels(saved, new("", "", false, false));
        Assert.IsTrue(db.Query().All(new LabelFilter(0).Matches));
    }

    [TestMethod]
    public void EditsPreserveSourceAndReindexOnlyTheCurrentDraft()
    {
        var db = Open();
        var file = new RecordingFile(Path.Combine(root.FullName, "revision.wav"), TimeSpan.FromSeconds(3), 128, "已保存");
        db.Import(file);
        var first = new TranscriptLine(100, 600, "原句", SpeechChannel.Remote, TimingPrecision.Segment);
        var second = first with { Id = Guid.NewGuid(), StartMs = 700, EndMs = 1100 };
        var local = first with { Id = Guid.NewGuid(), Channel = SpeechChannel.Microphone };
        var original = new TranscriptVersion(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.UtcNow, "Base", "原句", [first, local, second], "旧摘要");
        db.SaveVersion(original);
        var edit = TranscriptRevision.Edit(original, first.Id, "修正日期", "客户", true, true, "重要线索", null);
        db.SaveVersion(edit);
        Assert.AreEqual(first.Id, edit.Lines[0].Id);
        Assert.AreEqual(local, edit.Lines[1]);
        Assert.AreEqual("客户", edit.Lines[2].Speaker(null));
        Assert.IsNull(edit.Summary);
        Assert.AreEqual(100L, db.Search("重要线索").Single().StartMs);
        Assert.AreEqual(edit.Id, db.Search("修正日期").Single().VersionId);
        Assert.IsTrue(db.Versions(file.MediaId).First().Lines[0].Favorite);
        Assert.AreEqual("原句", original.Lines[0].Text);
        StringAssert.Contains(TranscriptExport.Format(file, edit, ".md"), "重要线索");
        Assert.DoesNotContain("重要线索", TranscriptExport.Format(file, edit, ".srt"));
        db.SaveVersion(original with { Id = Guid.NewGuid() });
        Assert.IsEmpty(db.Search("重要线索"));
        Assert.IsEmpty(db.Search("修正日期"));
        Assert.HasCount(3, db.Versions(file.MediaId));
    }

    [TestMethod]
    public void LiteralTermsIncludeShortChineseSupplementaryCharactersAndFtsSyntax()
    {
        var library = Open();
        var file = Take("项目_a.wav") with
        {
            Contact = "小王", Summary = "下周复核",
            Text = new string('前', 300) + "预算表 +\"OR\"* 50%_ \\ 𠀀甲" + new string('后', 300)
        };
        library.ImportMany([file, Take("项目xa.wav") with { Text = "预算 5000" }]);
        foreach (var term in new[] { "预算表", "+\"OR\"*", "50%_", "%_", "\\", "𠀀甲" })
        {
            var hit = library.Search(term).Single();
            Assert.AreEqual(file.MediaId, hit.MediaId);
            Assert.AreEqual("转写", hit.Field);
            Assert.Contains(term, hit.Snippet);
            Assert.IsLessThanOrEqualTo(96, hit.Snippet.Length);
            Assert.IsNull(hit.StartMs);
            Assert.IsNull(hit.VersionId);
        }
        Assert.AreEqual("联系人", library.Search("王").Single().Field);
        Assert.AreEqual("文件名", library.Search("_A").Single().Field);
        Assert.AreEqual("摘要", library.Search("复核").Single().Field);
        Assert.IsEmpty(library.Search("   "));
        Assert.Throws<OperationCanceledException>(() => library.Search("王", new CancellationToken(true)));
        library.SaveText(file.RecordingId, "更新原文", null);
        Assert.IsEmpty(library.Search("预算表"));
        Assert.IsEmpty(library.Search("复核"));
        Assert.AreEqual(file.MediaId, Open().Search("更新原文").Single().MediaId);
    }

    [TestMethod]
    public void EarliestTimedSentenceWinsAndRerunsDoNotCrossTakeBoundaries()
    {
        var db = Open();
        var first = Take("红杉树.wav") with { Contact = "红杉树", Text = "旧版原文" };
        var second = Take("另一段.wav") with { RecordingId = first.RecordingId };
        db.Import(first);
        Assert.AreEqual(first.MediaId, db.Search("旧版原文").Single().MediaId);
        db.Import(second);
        Assert.IsEmpty(db.Search("旧版原文"));
        var version = Version(first, "红杉树原稿",
            new(1900, 2300, "红杉树后句", SpeechChannel.Microphone, TimingPrecision.Segment),
            new(350, 900, "红杉树前句", SpeechChannel.Remote, TimingPrecision.Segment));
        db.SaveVersion(version);
        var hits = db.Search("红杉树");
        Assert.HasCount(2, hits);
        var match = hits.Single(h => h.MediaId == first.MediaId);
        Assert.AreEqual(new LibraryHit(first.MediaId, "转写", "红杉树前句", 350, version.Id), match);
        Assert.AreEqual("联系人", hits.Single(h => h.MediaId == second.MediaId).Field);
        Assert.AreEqual(first.MediaId, db.Search("树原稿").Single().MediaId);
        var other = Version(second, "第二段私有内容") with { Summary = "另一个摘要" };
        db.SaveVersion(other);
        db.SaveVersion(version with { Summary = "甲的摘要" });
        Assert.AreEqual(version.Id, db.Search("甲的摘要").Single().VersionId);
        Assert.AreEqual(second.MediaId, db.Search("另一个摘要").Single().MediaId);
        var latest = Version(first, "新原文", new TranscriptLine(123, 456, "未知时间", SpeechChannel.Mixed, TimingPrecision.Unknown));
        db.SaveVersion(latest);
        db.SaveVersion(version with { Summary = "过时摘要" });
        var reopened = Open();
        foreach (string term in new[] { "过时摘要", "甲的摘要", "树原稿", "树前句", "旧版原文" })
            Assert.IsEmpty(reopened.Search(term));
        var untimed = reopened.Search("未知时间").Single();
        Assert.IsNull(untimed.StartMs);
        Assert.AreEqual(latest.Id, untimed.VersionId);
        Assert.AreEqual(other.Id, reopened.Search("私有内容").Single().VersionId);
    }

    [TestMethod]
    public void BookmarkChangesPreserveUnchangedNotesAndArchiveRemapsTheirMedia()
    {
        var db = Open();
        var mark = TimeSpan.FromTicks(654321234);
        var file = Take() with { Bookmarks = [TimeSpan.Zero, mark] };
        db.Import(file);
        Assert.AreEqual(65432L, db.Search("00:01:05.432").Single().StartMs);
        db.SaveBookmarkNote(file.MediaId, mark, "签订合同");
        Assert.AreEqual(65432L, db.Search("签订合同").Single().StartMs);
        db.SaveBookmarkNote(file.MediaId, mark, "跟进合同");
        db.SaveHistory(file.MediaId, TimeSpan.FromSeconds(2), new[] { TimeSpan.FromSeconds(1), mark });
        Assert.IsEmpty(db.Search("签订合同"));
        Assert.IsEmpty(db.Search("00:00:00"));
        Assert.AreEqual("跟进合同", Open().BookmarkNotes(file.MediaId)[mark]);
        string archive = Path.Combine(root.FullName, "backup.zip");
        db.Backup(archive, new());
        db.SaveBookmarkNote(file.MediaId, mark, null);
        Assert.IsEmpty(db.Search("跟进合同"));
        db.Restore(archive, Path.Combine(root.FullName, "restored"));
        var copy = db.Query().Single(f => f.MediaId != file.MediaId);
        Assert.AreEqual(new LibraryHit(copy.MediaId, "备注", "跟进合同", 65432, null), db.Search("跟进合同").Single());
        db.SaveHistory(copy.MediaId, TimeSpan.Zero, []);
        Assert.IsEmpty(db.Search("跟进合同"));
        Assert.Throws<IOException>(() => db.SaveBookmarkNote(copy.MediaId, mark, "已过期"));
    }

    [TestMethod]
    public void RenameRecycleRestoreAndPurgeUpdateAlreadyIndexedHits()
    {
        var db = Open();
        var file = Take("原始文件.wav");
        File.WriteAllBytes(file.Path, [1, 2, 3]);
        file = file with { Missing = false, ModifiedTicks = File.GetLastWriteTimeUtc(file.Path).Ticks, Text = "测试原文" };
        db.Import(file);
        Assert.AreEqual(file.MediaId, db.Search("原始文件").Single().MediaId);
        db.Rename(file, "改名文件.wav");
        Assert.IsEmpty(db.Search("原始文件"));
        Assert.AreEqual(file.MediaId, db.Search("改名文件").Single().MediaId);
        db.Recycle(db.Query().Single());
        Assert.IsEmpty(db.Search("测试原文"));
        db.RestoreFile(db.Query(true).Single());
        Assert.AreEqual(file.MediaId, db.Search("测试原文").Single().MediaId);
        db.Recycle(db.Query().Single());
        db.Purge(db.Query(true).Single());
        Assert.IsEmpty(db.Search("改名文件"));
        Assert.IsEmpty(db.Search("测试原文"));
    }

    [TestMethod]
    public void RebuildRestoresLostTrigramsWithoutChangingSourceOrShortSearch()
    {
        var db = Open();
        var file = Take() with { Text = "华东区项目" };
        db.Import(file);
        var expected = db.Search("东区项").Single();
        Execute(db, "INSERT INTO library_fts(library_fts) VALUES('delete-all')");
        Assert.IsEmpty(db.Search("东区项"));
        Assert.AreEqual(expected, db.Search("东区").Single());
        db.RebuildSearch();
        Assert.AreEqual(expected, Open().Search("东区项").Single());
        Assert.AreEqual(file.Text, db.Query().Single().Text);
    }

    [TestMethod]
    public void LegacyBookmarksAcquireNullableNotesWithoutLosingTicks()
    {
        var db = Open();
        var position = TimeSpan.FromTicks(9912321);
        var file = Take() with { Bookmarks = [position] };
        db.Import(file);
        Execute(db, "ALTER TABLE bookmarks DROP COLUMN note; PRAGMA user_version=2;");
        var migrated = Open();
        Assert.IsEmpty(migrated.BookmarkNotes(file.MediaId));
        migrated.SaveBookmarkNote(file.MediaId, position, "新版备注");
        Assert.AreEqual(991L, migrated.Search("新版备注").Single().StartMs);
        Assert.AreEqual(position, migrated.LoadHistory(file.MediaId).Bookmarks.Single());
    }
}
