using CallJot.Plugins;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public sealed class SummaryHistoryTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private static readonly DateTimeOffset Created = new(2026, 3, 5, 9, 20, 0, TimeSpan.FromHours(8));
    private LibraryDatabase Open(string name = "library") => new(Path.Combine(root.FullName, name));
    private RecordingFile Take(string name = "通话.wav") =>
        new(Path.Combine(root.FullName, name), TimeSpan.FromSeconds(5), 100, "已保存") { Created = Created, Missing = true };
    private static TranscriptVersion Draft(RecordingFile file) =>
        new(Guid.NewGuid(), file.RecordingId, file.MediaId, Created, "转写模型", "原文", []);
    private static SummaryRevision Summary(TranscriptVersion draft, string text) =>
        new(Guid.NewGuid(), draft.Id, Created.AddMinutes(1), "会议纪要", "摘要模型", text);

    [TestCleanup] public void Cleanup() => root.Delete(true);

    [TestMethod]
    public void RemovingActiveRevisionRestoresPreviousSearchResultAndClearsLastSummary()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var draft = Draft(file);
        db.SaveVersion(draft);
        var first = Summary(draft, "采购预算");
        var second = Summary(draft, "预定交期") with { Template = "跟进记录", Model = "另一模型" };
        ISummaryStore store = db;
        store.SaveSummary(first);
        Assert.AreEqual(draft.Id, db.Search(first.Text).Single().VersionId);
        store.SaveSummary(second);
        Assert.IsEmpty(db.Search(first.Text));
        Assert.AreEqual(draft.Id, db.Search(second.Text).Single().VersionId);
        var reopened = Open();
        var history = reopened.Summaries(draft.Id);
        CollectionAssert.AreEqual(new[] { second, first }, history);
        Assert.AreEqual(second.Created.Offset, history[0].Created.Offset);
        Assert.AreEqual(second.Text, reopened.Query().Single().Summary);
        reopened.DeleteSummary(draft.Id, second.Id);
        Assert.AreEqual(first.Text, reopened.Query().Single().Summary);
        Assert.AreEqual(first.Text, reopened.Versions(file.MediaId).Single().Summary);
        Assert.IsEmpty(reopened.Search(second.Text));
        Assert.AreEqual(draft.Id, reopened.Search(first.Text).Single().VersionId);
        reopened.DeleteSummary(draft.Id, first.Id);
        Assert.IsNull(reopened.Query().Single().Summary);
        Assert.IsNull(reopened.Versions(file.MediaId).Single().Summary);
        Assert.IsEmpty(reopened.Search(first.Text));
        Assert.IsEmpty(Open().Summaries(draft.Id));
    }

    [TestMethod]
    public void IdenticalDraftsAndIdenticalSummariesRemainIndependent()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var older = Draft(file);
        var newer = Draft(file);
        db.SaveVersion(older);
        db.SaveVersion(newer);
        var late = Summary(older, "较早版本摘要");
        db.SaveSummary(late);
        Assert.IsNull(db.Query().Single().Summary);
        Assert.IsEmpty(db.Search(late.Text));
        var first = Summary(newer, late.Text);
        var second = Summary(newer, late.Text) with { Template = "简要概括" };
        db.SaveSummary(first);
        db.SaveSummary(second);
        Assert.Throws<IOException>(() => db.DeleteSummary(newer.Id, late.Id));
        Assert.Throws<IOException>(() => db.SaveSummary(second with { VersionId = older.Id, Text = "覆盖旧稿" }));
        db.DeleteSummary(older.Id, late.Id);
        db.DeleteSummary(newer.Id, first.Id);
        Assert.AreEqual(second, db.Summaries(newer.Id).Single());
        Assert.IsEmpty(db.Summaries(older.Id));
        Assert.AreEqual(second.Text, db.Query().Single().Summary);
        Assert.AreEqual(newer.Id, db.Search(second.Text).Single().VersionId);
        Assert.IsNull(db.Versions(file.MediaId).Single(v => v.Id == older.Id).Summary);
    }

    [TestMethod]
    public void LegacyDraftsGainStableHistoryAndSavingAnUnchangedTranscriptDoesNotEraseIt()
    {
        var db = Open();
        var file = Take() with { Text = "旧版原文", Summary = "旧版摘要" };
        db.Import(file);
        var draft = Draft(file);
        db.SaveVersion(draft);
        var old = db.Versions(file.MediaId).Single(v => v.Text == file.Text);
        Assert.AreEqual(file.Summary, db.Summaries(old.Id).Single().Text);
        db.SaveVersion(draft with { Summary = "原有摘要" });
        // Reopen a library from before the history table existed.
        using (var connection = db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE summary_revisions";
            command.ExecuteNonQuery();
        }
        var upgraded = Open();
        var legacy = upgraded.Summaries(draft.Id).Single();
        Assert.AreEqual("原有摘要", legacy.Text);
        Assert.AreEqual("", legacy.Template);
        Assert.AreEqual("", legacy.Model);
        Assert.AreEqual(legacy, Open().Summaries(draft.Id).Single());
        var current = Summary(draft, "后续工作");
        upgraded.SaveSummary(current);
        upgraded.SaveVersion(draft);
        upgraded.SaveVersion(draft with { Summary = current.Text });
        CollectionAssert.AreEqual(new[] { current, legacy }, upgraded.Summaries(draft.Id));
        upgraded.DeleteSummary(draft.Id, current.Id);
        Assert.AreEqual(legacy.Text, upgraded.Query().Single().Summary);
    }

    [TestMethod]
    public void FailureUpdatingCallRollsBackInsertAndDeleteAndDetachedTextIsPreserved()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var draft = Draft(file);
        db.SaveVersion(draft);
        var first = Summary(draft, "第一版摘要");
        var next = Summary(draft, "第二版摘要");
        db.SaveSummary(first);
        using (var connection = db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER reject_summary BEFORE UPDATE OF summary ON recordings
                BEGIN SELECT RAISE(ABORT,'failed'); END;
                """;
            command.ExecuteNonQuery();
            Assert.Throws<IOException>(() => db.SaveSummary(next));
            Assert.Throws<IOException>(() => db.DeleteSummary(draft.Id, first.Id));
            command.CommandText = "DROP TRIGGER reject_summary";
            command.ExecuteNonQuery();
        }
        Assert.AreEqual(first, db.Summaries(draft.Id).Single());
        Assert.AreEqual(first.Text, db.Versions(file.MediaId).Single().Summary);
        db.SaveText(file.RecordingId, draft.Text, "独立记录");
        db.SaveSummary(next);
        Assert.AreEqual("独立记录", db.Query().Single().Summary);
        Assert.AreEqual(next.Text, db.Versions(file.MediaId).Single().Summary);
        db.DeleteSummary(draft.Id, next.Id);
        Assert.AreEqual("独立记录", db.Query().Single().Summary);
    }

    [TestMethod]
    public void PurgingAnotherTakeRestoresTheSurvivorsLatestSummaryAndRemovesOnlyItsOwnHistory()
    {
        var db = Open();
        var first = Take();
        var trash = Take("回收.wav") with { RecordingId = first.RecordingId, OriginalPath = first.Path };
        db.ImportMany([first, trash]);
        var survivor = Draft(first);
        var removed = Draft(trash);
        db.SaveVersion(survivor);
        db.SaveVersion(removed);
        var keep = Summary(survivor, "保留摘要");
        db.SaveSummary(keep);
        Assert.IsNull(db.Query().Single().Summary);
        db.SaveSummary(Summary(removed, "回收摘要"));
        db.Purge(db.Query(true).Single());
        Assert.AreEqual(keep.Text, db.Query().Single().Summary);
        Assert.AreEqual(keep, db.Summaries(survivor.Id).Single());
        Assert.IsEmpty(db.Summaries(removed.Id));
        Assert.Throws<IOException>(() => db.SaveSummary(Summary(removed, "已删除")));
    }

    [TestMethod]
    public void RestoringTwiceKeepsHistoryInOrderAndDeletingFromCopyDoesNotAffectOriginal()
    {
        var db = Open();
        var file = Take();
        db.Import(file);
        var draft = Draft(file);
        db.SaveVersion(draft);
        var first = Summary(draft, "初步安排");
        var latest = Summary(draft, "最终安排");
        db.SaveSummary(first);
        db.SaveSummary(latest);
        string archive = Path.Combine(root.FullName, "备份.zip");
        string destination = Path.Combine(root.FullName, "还原");
        db.Backup(archive, new());
        var restored = Open("restored");
        restored.Restore(archive, destination);
        restored.Restore(archive, destination);
        var copy = restored.Query().Single(f => f.MediaId != file.MediaId);
        var version = restored.Versions(copy.MediaId).Single();
        var copied = restored.Summaries(version.Id);
        CollectionAssert.AreEqual(new[] { latest.Text, first.Text }, copied.Select(s => s.Text).ToArray());
        restored.DeleteSummary(version.Id, copied[0].Id);
        Assert.AreEqual(first.Text, restored.Versions(copy.MediaId).Single().Summary);
        CollectionAssert.AreEqual(new[] { latest, first }, restored.Summaries(draft.Id));
    }
}
