using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class TranscriptQueueTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private static readonly InferencePlan Local = new(null, null, "", "");
    private static readonly ModelSettings Speech = new() { Mode = ModelMode.Audio, Url = "https://example.test/v1", Model = "voice" };

    [TestCleanup] public void Cleanup() => root.Delete(true);

    private RecordingFile FileAt(string name)
    {
        var path = Path.Combine(root.FullName, name + ".wav");
        using (var pcm = new CallJot.Audio.PcmOutput(File.Create(path))) pcm.Write([1, -1], 2);
        return RecordingStore.Read(new FileInfo(path));
    }

    [TestMethod]
    public void RestartRetainsSuccessfulChunksAndRequiresMatchingSourceAndNewApproval()
    {
        var db = new LibraryDatabase(root.FullName);
        var file = FileAt("sample");
        db.Import(file);
        var queue = new TranscriptQueue(db);
        var plan = Local with { Speech = Speech, SpeechPrompt = "test vocabulary" };
        Assert.IsTrue(queue.Enqueue(file, plan, "voice", false));
        var active = queue.Next()!;
        queue.Update(active.Job.Id, JobState.Running, 55);
        db.SaveChunk(active.Job.Id, 0, [new(500, 1000, "第一句", SpeechChannel.Mixed, TimingPrecision.Segment)]);
        var restored = new TranscriptQueue(new LibraryDatabase(root.FullName));
        restored.Restore();
        Assert.IsNull(restored.Next());
        var job = restored.Jobs.Single();
        Assert.AreEqual(JobState.Waiting, job.State);
        Assert.AreEqual(55, job.Percent);
        Assert.ThrowsExactly<InvalidOperationException>(() => restored.Enqueue(file with { Bytes = 999 }, plan, "voice", false, job));
        Assert.ThrowsExactly<InvalidOperationException>(() => restored.Enqueue(file, plan with { Speech = Speech with { Url = "https://other.test" } }, "voice", false, job));
        Assert.ThrowsExactly<InvalidOperationException>(() => restored.Enqueue(file, plan with { SpeechPrompt = "changed" }, "voice", false, job));
        Assert.IsTrue(restored.Enqueue(file, plan, "voice", false, job));
        Assert.AreEqual(job.Id, restored.Next()!.Job.Id);
        Assert.AreEqual("第一句", db.Chunks(job.Id)[0].Single().Text);
        restored.Update(job.Id, JobState.Complete, 100);
        Assert.IsEmpty(db.Chunks(job.Id));
    }

    [TestMethod]
    public void BatchDeduplicatesMediaContinuesPastFailureAndCancelsPendingItems()
    {
        var queue = new TranscriptQueue(null);
        var a = FileAt("A");
        var b = FileAt("B");
        var c = FileAt("C");
        foreach (var file in new[] { a, b, c }) Assert.IsTrue(queue.Enqueue(file, Local, "Base", false));
        Assert.IsFalse(queue.Enqueue(a, Local, "Base", false));
        var first = queue.Next()!;
        queue.Update(first.Job.Id, JobState.Failed, 10, "failure");
        Assert.AreEqual(b.MediaId, queue.Next()!.File.MediaId);
        queue.CancelQueued();
        Assert.IsNull(queue.Next());
        Assert.AreEqual(JobState.Cancelled, queue.Jobs.Single(j => j.MediaId == c.MediaId).State);
        Assert.AreEqual(JobState.Failed, queue.Jobs.Single(j => j.MediaId == a.MediaId).State);
    }

    [TestMethod]
    public void AutomaticWorkNeverUsesAnEndpointOrInterruptedMedia()
    {
        var queue = new TranscriptQueue(null);
        var file = FileAt("A");
        Assert.IsFalse(queue.Enqueue(file, Local with { Speech = Speech }, "voice", true));
        Assert.IsFalse(queue.Enqueue(file, Local with { Summary = Speech with { Mode = ModelMode.Chat } }, "Base", true));
        Assert.IsFalse(queue.Enqueue(file with { Status = "中断" }, Local, "Base", true));
        Assert.IsFalse(queue.Enqueue(file with { Missing = true }, Local, "Base", true));
        Assert.IsTrue(queue.Enqueue(file, Local, "Base", true));
        var active = queue.Next()!;
        queue.Update(active.Job.Id, JobState.Waiting, 0, "缺少模型");
        Assert.IsTrue(queue.Enqueue(file, Local, "Tiny", true, queue.Jobs.Single()));
        Assert.AreEqual("Tiny", queue.Next()!.Job.Model);
        File.AppendAllText(file.Path, "modified");
        Assert.ThrowsExactly<IOException>(() => TranscriptQueue.VerifyFile(file));
    }

    [TestMethod]
    public void ChannelLabelsPreserveOverlapAndMarkApproximateTextOnlyResponses()
    {
        TranscriptLine[] lines = [new(1000, 2400, "你好", SpeechChannel.Remote, TimingPrecision.Segment),
            new(1500, 3000, "你好", SpeechChannel.Microphone, TimingPrecision.Segment),
            new(5000, 6400, "今天开会", SpeechChannel.Mixed, TimingPrecision.Chunk)];
        var text = TranscriptQueue.Format(lines, "小林");
        Assert.AreEqual("[00:00:01] 小林　你好\r\n[00:00:01] 我方　你好\r\n[00:00:05] 约 · 今天开会", text);
        Assert.Contains("对方　你好", TranscriptQueue.Format(lines, null));
    }
}
