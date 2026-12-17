using System.Security.Cryptography;
using System.Text;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Transcription;

// Only the WinUI dispatcher changes job state. Worker threads persist completed chunks separately.
internal sealed class TranscriptQueue(ITranscriptStore? store)
{
    internal sealed record Work(RecordingFile File, TranscriptJob Job, InferencePlan Plan)
    {
        public string Title => File.DisplayTitle;
        public override string ToString() => Title;
    }
    internal bool Finished(Guid id) => jobs[id].State != JobState.Running;
    private readonly Queue<Work> waiting = [];
    internal ITranscriptStore? Store => store;
    private readonly Dictionary<Guid, TranscriptJob> jobs = [];
    private readonly Dictionary<Guid, int> rank = [];
    internal IEnumerable<TranscriptJob> Jobs => jobs.Values.OrderBy(j => j.State is JobState.Queued or JobState.Waiting or JobState.Running ? rank.GetValueOrDefault(j.Id, int.MaxValue - 1) : int.MaxValue)
        .ThenBy(j => j.State is JobState.Queued or JobState.Waiting or JobState.Running ? j.Created.UtcTicks : -j.Created.UtcTicks);
    private const string Interrupted = "上次任务中断，请重新确认";
    internal Work[] Pending => waiting.ToArray();
    internal bool LocalReady => waiting.TryPeek(out var item) && item.Plan.Speech == null && item.Plan.Summary == null;
    internal void Reorder(IReadOnlyList<Guid> order)
    {
        if (order.Count != waiting.Count || !waiting.Select(w => w.Job.Id).ToHashSet().SetEquals(order))
            throw new InvalidOperationException("队列已变化，请重新排序。");
        var byId = waiting.ToDictionary(w => w.Job.Id);
        var priority = jobs.Values.Where(j => j.State == JobState.Running).Select(j => j.Id).Concat(order)
            .Concat(Jobs.Where(j => j.State == JobState.Waiting).Select(j => j.Id)).ToArray();
        (store as IJobOrder)?.SaveOrder(priority);
        rank.Clear();
        foreach (var id in priority) rank.Add(id, rank.Count);
        waiting.Clear();
        foreach (var id in order) waiting.Enqueue(byId[id]);
        Changed?.Invoke();
    }
    internal bool HasWork => waiting.Count > 0;
    internal event Action? Changed;

    internal void Restore()
    {
        if (store == null) return;
        if (store is IJobOrder ordered) foreach (var id in ordered.LoadOrder()) rank[id] = rank.Count;
        foreach (var saved in store.Jobs())
        {
            if (saved.State is JobState.Queued or JobState.Running)
            {
                var interrupted = saved with { State = JobState.Waiting, Error = Interrupted };
                store.SaveJob(interrupted);
                jobs.Add(saved.Id, interrupted);
            }
            else jobs.Add(saved.Id, saved);
        }
    }

    internal static string Fingerprint(RecordingFile file, InferencePlan plan, string model)
    {
        var settings = System.Text.Json.JsonSerializer.Serialize(new
        {
            file.RecordingId, file.MediaId, file.Bytes, file.ModifiedTicks, file.SplitChannels, model,
            Url = plan.Speech?.Endpoint().AbsoluteUri, plan.SpeechPrompt, Format = 1
        });
        if (plan.Normalize || plan.Denoise) settings += $"|{plan.Normalize}|{plan.Denoise}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings)));
    }

    internal static InferencePlan RetryPlan(RecordingFile file, InferencePlan plan, TranscriptJob retry)
    {
        var personalized = plan.Personalize(file);
        if (retry.Automatic || personalized.Speech == null || Fingerprint(file, personalized, retry.Model) == retry.Fingerprint)
            return personalized;
        var local = personalized with { Speech = null, Summary = null };
        return Fingerprint(file, local, retry.Model) == retry.Fingerprint ? local : personalized;
    }

    internal bool Enqueue(RecordingFile file, InferencePlan plan, string model, bool automatic, TranscriptJob? retry = null)
    {
        if (!file.Playable || automatic && (file.Status != "已保存" || plan.Speech != null || plan.Summary != null || NetworkPolicy.IsNetworkPath(file.Path)))
            return false;
        if (retry != null && (!jobs.TryGetValue(retry.Id, out var existing) || existing != retry || existing.Automatic != automatic))
            throw new InvalidOperationException("任务状态已改变，请重新选择。");
        if (jobs.Values.Any(j => j.MediaId == file.MediaId && (j.State is JobState.Queued or JobState.Running || automatic && j.Automatic && retry == null)))
            return false;
        string fingerprint = Fingerprint(file, plan, model);
        if (retry is { State: JobState.Waiting, Percent: 0 } && retry.Model != model && plan.Speech == null &&
            retry.Fingerprint == Fingerprint(file, plan, retry.Model) && store?.Chunks(retry.Id).Count is null or 0)
            retry = retry with { Model = model, Fingerprint = fingerprint };
        if (retry != null && (retry.MediaId != file.MediaId || retry.RecordingId != file.RecordingId ||
            retry.State is not (JobState.Failed or JobState.Waiting or JobState.Cancelled) || retry.Fingerprint != fingerprint))
            throw new InvalidOperationException("文件、模型或转写提示词已变化，请核对后新建任务。");
        var job = retry == null
            ? new TranscriptJob(Guid.NewGuid(), file.RecordingId, file.MediaId, DateTimeOffset.UtcNow, model, automatic, JobState.Queued, 0, null, fingerprint)
            : retry with { State = JobState.Queued, Error = null };
        Save(job);
        waiting.Enqueue(new(file, job, plan));
        return true;
    }

    internal Work? Next()
    {
        while (waiting.TryDequeue(out var work))
        {
            if (jobs[work.Job.Id].State != JobState.Queued) continue;
            Update(work.Job.Id, JobState.Running, work.Job.Percent);
            return work;
        }
        return null;
    }

    internal void Interrupt(Guid id, bool shutdown) => Update(id, shutdown ? JobState.Waiting : JobState.Cancelled, -1,
        shutdown ? Interrupted : "已取消，重试需重新确认");

    internal void StopQueued(bool shutdown)
    {
        IOException? failure = null;
        while (waiting.TryDequeue(out var work))
        {
            try { Interrupt(work.Job.Id, shutdown); }
            catch (IOException e) { failure = e; }
        }
        if (failure != null) throw failure;
    }

    internal void Update(Guid id, JobState state, int percent, string? error = null)
    {
        var current = jobs[id];
        if (current.State == JobState.Complete) return;
        if (current.State != JobState.Running && state == JobState.Running && current.State != JobState.Queued) return;
        if (percent < 0 || state == JobState.Running && current.Percent > percent) percent = current.Percent;
        if (current.State == state && current.Percent == percent && current.Error == error) return;
        Save(current with { State = state, Percent = percent, Error = error });
    }

    private void Save(TranscriptJob job)
    {
        store?.SaveJob(job);
        jobs[job.Id] = job;
        Changed?.Invoke();
    }

    internal static void VerifyFile(RecordingFile file)
    {
        NetworkPolicy.RequireLocal(file.Path);
        var info = new FileInfo(file.Path);
        if (!info.Exists || file.Bytes != info.Length || file.ModifiedTicks != info.LastWriteTimeUtc.Ticks)
            throw new IOException("文件已移动或更改，请刷新录制库后重试。");
    }

    internal static string Format(TranscriptLine[] lines, string? contact)
    {
        var text = new StringBuilder();
        foreach (var line in lines)
        {
            if (text.Length > 0) text.AppendLine();
            if (line.Precision != TimingPrecision.Unknown)
                text.Append('[').Append(RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(line.StartMs))).Append("] ");
            if (line.Precision == TimingPrecision.Chunk) text.Append("约 · ");
            string speaker = line.Speaker(contact);
            if (speaker.Length != 0) text.Append(speaker).Append("　");
            text.Append(line.Text);
        }
        return text.ToString();
    }
}
