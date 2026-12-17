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
    public void ReorderedJobsSurviveRestartWithoutReauthorizingRemoteWork()
    {
        var db = new LibraryDatabase(root.FullName);
        var files = new[] { FileAt("one"), FileAt("two"), FileAt("three") };
        db.ImportMany(files);
        var queue = new TranscriptQueue(db);
        foreach (var file in files) Assert.IsTrue(queue.Enqueue(file, Local, "Base", false));
        var thirdFirst = queue.Pending.Select(w => w.Job.Id).Reverse().ToArray();
        queue.Reorder(thirdFirst);
        Assert.AreEqual(files[^1].MediaId, queue.Next()!.File.MediaId);
        Assert.ThrowsExactly<InvalidOperationException>(() => queue.Reorder(thirdFirst));
        var restored = new TranscriptQueue(new LibraryDatabase(root.FullName));
        restored.Restore();
        CollectionAssert.AreEqual(thirdFirst, restored.Jobs.Select(j => j.Id).ToArray());
        Assert.IsTrue(restored.Jobs.All(j => j.State == JobState.Waiting));
        Assert.IsNull(restored.Next());
    }

    [TestMethod]
    public void CleanShutdownKeepsQueueOrderAndProgressWhileUserCancellationStaysCancelled()
    {
        var db = new LibraryDatabase(root.FullName);
        var files = new[] { FileAt("a"), FileAt("b"), FileAt("c"), FileAt("d") };
        db.ImportMany(files);
        var queue = new TranscriptQueue(db);
        foreach (var file in files) Assert.IsTrue(queue.Enqueue(file, Local, "Base", false));
        var cancelled = queue.Next()!;
        queue.Interrupt(cancelled.Job.Id, false);
        var active = queue.Next()!;
        queue.Update(active.Job.Id, JobState.Running, 65);
        db.SaveChunk(active.Job.Id, 0, [new(0, 100, "已确认", SpeechChannel.Remote, TimingPrecision.Segment)]);
        queue.StopQueued(shutdown: true);
        queue.Interrupt(active.Job.Id, true);
        var restored = new TranscriptQueue(new LibraryDatabase(root.FullName));
        restored.Restore();
        Assert.IsNull(restored.Next());
        var pending = restored.Jobs.Where(j => j.State == JobState.Waiting).ToArray();
        CollectionAssert.AreEqual(files.Skip(1).Select(f => f.MediaId).ToArray(), pending.Select(j => j.MediaId).ToArray());
        Assert.AreEqual(JobState.Cancelled, restored.Jobs.Single(j => j.MediaId == files[0].MediaId).State);
        Assert.AreEqual(65, pending[0].Percent);
        Assert.AreEqual("已确认", db.Chunks(pending[0].Id)[0].Single().Text);
        Assert.IsTrue(restored.Enqueue(files[1], Local, "Base", false, pending[0]));
        restored.Next();
        restored.Update(pending[0].Id, JobState.Complete, 100);
        Assert.ThrowsExactly<InvalidOperationException>(() => restored.Enqueue(files[1], Local, "Base", false, pending[0]));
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
    public void LocalRetryPreservesPersonalHotwordsAndNeverDiscardsCheckpointsForAnotherModel()
    {
        var db = new LibraryDatabase(root.FullName);
        var file = FileAt("local") with { PersonalVocabulary = "声笺" };
        db.Import(file);
        var queue = new TranscriptQueue(db);
        var local = Local with { SpeechPrompt = "项目" };
        Assert.IsTrue(queue.Enqueue(file, local.Personalize(file), "Base", false));
        var active = queue.Next()!;
        db.SaveChunk(active.Job.Id, 0, []);
        var restart = new TranscriptQueue(db);
        restart.Restore();
        var waiting = restart.Jobs.Single();
        var plan = TranscriptQueue.RetryPlan(file, local with { Speech = Speech, Summary = Speech }, waiting);
        Assert.IsNull(plan.Speech);
        Assert.IsNull(plan.Summary);
        Assert.AreEqual("声笺\n项目", plan.SpeechPrompt);
        Assert.ThrowsExactly<InvalidOperationException>(() => restart.Enqueue(file, plan, "Tiny", false, waiting));
        Assert.IsTrue(db.Chunks(waiting.Id).ContainsKey(0));
        Assert.IsTrue(restart.Enqueue(file, plan, "Base", false, waiting));
        Assert.AreEqual(waiting.Id, restart.Next()!.Job.Id);
        restart.Update(waiting.Id, JobState.Complete, 100);
        restart.Update(waiting.Id, JobState.Failed, 60, "延迟回调");
        Assert.AreEqual(JobState.Complete, restart.Jobs.Single().State);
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
        queue.StopQueued(shutdown: false);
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
    public async Task RecordingAndUserPauseAreIndependentAndCancellationReleasesWaiter()
    {
        var control = new TranscriptionControl();
        control.Set(manual: true);
        var task = control.WaitAsync(default);
        control.Set(recording: true);
        control.Set(manual: false);
        Assert.IsFalse(task.IsCompleted);
        control.Set(recording: false);
        await task.WaitAsync(TimeSpan.FromSeconds(1));
        control.Set(manual: true);
        using var cancel = new CancellationTokenSource();
        var interrupted = control.WaitAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => interrupted);
        Assert.IsFalse(control.WaitAsync(default).IsCompleted);
        control.Set(manual: false);
    }

    [TestMethod]
    public async Task LocalCheckpointResumesWithoutLoadingModelOrDuplicatingSentences()
    {
        string path = Path.Combine(root.FullName, "checkpoint.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(16000, 16, 1)))
            writer.WriteSamples(Enumerable.Repeat(.05f, 16000).ToArray(), 0, 16000);
        var file = RecordingStore.Read(new FileInfo(path));
        var line = new TranscriptLine(0, 1, "旧片段", SpeechChannel.Mixed, TimingPrecision.Segment);
        var session = new ChunkSession(new(), new Dictionary<int, TranscriptLine[]> { [0] = [line] },
            (_, _) => Assert.Fail("不应重复保存"), new Progress<string>(), false, false);
        var result = await new LocalTranscriber().TranscribeTimelineAsync(file.Path, false, new Progress<int>(), default, chunks: session);
        Assert.AreEqual(line, result.Single());
        Assert.AreNotEqual(TranscriptQueue.Fingerprint(file, Local, "Base"), TranscriptQueue.Fingerprint(file, Local with { Denoise = true }, "Base"));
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
