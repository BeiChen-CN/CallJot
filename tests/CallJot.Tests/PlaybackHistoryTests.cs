using CallJot.Playback;

namespace CallJot.Tests;

[TestClass]
public class PlaybackHistoryTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string Storage => Path.Combine(_root.FullName, "Playback");
    private string Audio => Path.Combine(_root.FullName, "private-call.wav");

    [TestInitialize]
    public void CreateAudio() => File.WriteAllBytes(Audio, [1, 2, 3, 4]);

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private PlaybackHistory Load() => PlaybackHistory.Load(Audio, Duration, Storage);

    [TestMethod]
    public void RestartRestoresPrecisePositionAndSortedDistinctBookmarksIncludingRemovals()
    {
        var history = Load();
        var middle = TimeSpan.FromSeconds(5);
        var next = middle + TimeSpan.FromMilliseconds(250);
        history.Resume = TimeSpan.FromTicks(12_345_678);
        Assert.IsTrue(history.Add(middle));
        Assert.IsFalse(history.Add(middle));
        Assert.IsFalse(history.Add(middle - TimeSpan.FromMilliseconds(249)));
        Assert.IsFalse(history.Add(middle + TimeSpan.FromMilliseconds(249)));
        Assert.IsTrue(history.Add(next));
        Assert.IsTrue(history.Add(TimeSpan.Zero));
        history.Save();

        var restored = Load();
        Assert.AreEqual(history.Resume, restored.Resume);
        CollectionAssert.AreEqual(new[] { TimeSpan.Zero, middle, next }, restored.Bookmarks.ToArray());
        restored.Remove(middle);
        restored.Save();
        CollectionAssert.AreEqual(new[] { TimeSpan.Zero, next }, Load().Bookmarks.ToArray());
    }

    [TestMethod]
    public void SameNameSizeAndTimestampInAnotherDirectoryDoNotShareHistoryOrExposeFileName()
    {
        string other = Path.Combine(_root.CreateSubdirectory("other").FullName, Path.GetFileName(Audio));
        File.Copy(Audio, other);
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(Audio));
        var history = Load();
        history.Resume = TimeSpan.FromSeconds(2);
        history.Add(TimeSpan.FromSeconds(3));
        history.Save();

        var unrelated = PlaybackHistory.Load(other, Duration, Storage);
        Assert.AreEqual(TimeSpan.Zero, unrelated.Resume);
        Assert.IsEmpty(unrelated.Bookmarks);
        string record = Directory.GetFiles(Storage).Single();
        Assert.IsFalse(Path.GetFileName(record).Contains("private-call", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(File.ReadAllText(record).Contains("private-call", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ReplacementInvalidatesHistoryWhenOnlySizeOrOnlyLastWriteChanges(bool changeSize)
    {
        DateTime timestamp = File.GetLastWriteTimeUtc(Audio);
        var history = Load();
        history.Resume = TimeSpan.FromSeconds(3);
        history.Add(TimeSpan.Zero);
        history.Save();

        if (changeSize) File.WriteAllBytes(Audio, [5, 6]);
        File.SetLastWriteTimeUtc(Audio, changeSize ? timestamp : timestamp.AddMinutes(1));
        var replacement = Load();
        Assert.AreEqual(TimeSpan.Zero, replacement.Resume);
        Assert.IsEmpty(replacement.Bookmarks);
    }

    [TestMethod]
    public void EndAndOutOfRangePositionsResetResumeAndCannotBeBookmarked()
    {
        var history = Load();
        history.Resume = Duration - TimeSpan.FromTicks(1);
        history.Save();
        Assert.AreEqual(Duration - TimeSpan.FromTicks(1), Load().Resume);
        foreach (var invalid in new[] { Duration, TimeSpan.MaxValue, TimeSpan.MinValue })
        {
            history.Resume = invalid;
            Assert.AreEqual(TimeSpan.Zero, history.Resume);
            Assert.IsFalse(history.Add(invalid));
        }
        history.Save();
        Assert.AreEqual(TimeSpan.Zero, Load().Resume);
    }

    [TestMethod]
    public void CorruptRecordDoesNotPreventSavingNewProgress()
    {
        var history = Load();
        history.Resume = TimeSpan.FromSeconds(1);
        history.Add(TimeSpan.Zero);
        history.Save();
        File.WriteAllText(Directory.GetFiles(Storage).Single(), "{\"Resume\":");
        var recovered = Load();
        Assert.AreEqual(TimeSpan.Zero, recovered.Resume);
        Assert.IsEmpty(recovered.Bookmarks);
        recovered.Resume = TimeSpan.FromSeconds(7);
        recovered.Save();
        Assert.AreEqual(recovered.Resume, Load().Resume);
    }

    [TestMethod]
    public void LockedRecordReportsReadFailureInsteadOfReturningEmptyHistory()
    {
        var history = Load();
        history.Resume = TimeSpan.FromSeconds(1);
        history.Save();
        using var locked = File.Open(Directory.GetFiles(Storage).Single(), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<IOException>(() => Load());
    }

    [TestMethod]
    public void SaveReportsStorageFailureAndKeepsProgressForRetry()
    {
        var history = Load();
        history.Resume = TimeSpan.FromSeconds(2);
        File.WriteAllText(Storage, "occupied");
        Assert.Throws<IOException>(() => history.Save());
        File.Delete(Storage);
        history.Save();
        Assert.AreEqual(TimeSpan.FromSeconds(2), Load().Resume);
    }
}
