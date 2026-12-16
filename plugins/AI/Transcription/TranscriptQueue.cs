using System.Security.Cryptography;
using System.Text;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Transcription;

// Only the WinUI dispatcher changes job state. Worker threads persist completed chunks separately.
internal sealed class TranscriptQueue(ITranscriptStore? store)
{
    internal sealed record Work(RecordingFile File, TranscriptJob Job, InferencePlan Plan);
    private readonly Queue<Work> waiting = [];
    internal ITranscriptStore? Store => store;
    private readonly Dictionary<Guid, TranscriptJob> jobs = [];
    internal IEnumerable<TranscriptJob> Jobs => jobs.Values.OrderByDescending(j => j.Created);
    internal bool HasWork => waiting.Count > 0;
    internal event Action? Changed;

    internal void Restore()
    {
        if (store == null) return;
        foreach (var saved in store.Jobs())
        {
            if (saved.State is JobState.Queued or JobState.Running)
            {
                var interrupted = saved with { State = JobState.Waiting, Error = "上次任务中断，请重新确认" };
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

    internal bool Enqueue(RecordingFile file, InferencePlan plan, string model, bool automatic, TranscriptJob? retry = null)
    {
        if (!file.Playable || automatic && (file.Status != "已保存" || plan.Speech != null || plan.Summary != null || NetworkPolicy.IsNetworkPath(file.Path)))
            return false;
        if (jobs.Values.Any(j => j.MediaId == file.MediaId && (j.State is JobState.Queued or JobState.Running || automatic && j.Automatic && retry == null)))
            return false;
        string fingerprint = Fingerprint(file, plan, model);
        if (retry is { State: JobState.Waiting } && plan.Speech == null &&
            retry.Fingerprint == Fingerprint(file, plan, retry.Model)) retry = retry with { Model = model, Fingerprint = fingerprint };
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

    internal void CancelQueued()
    {
        IOException? failure = null;
        while (waiting.TryDequeue(out var work))
        {
            try { Update(work.Job.Id, JobState.Cancelled, -1); }
            catch (IOException e) { failure = e; }
        }
        if (failure != null) throw failure;
    }

    internal void Update(Guid id, JobState state, int percent, string? error = null)
    {
        var current = jobs[id];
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
