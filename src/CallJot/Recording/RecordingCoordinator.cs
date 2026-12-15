using System.Diagnostics;
using CallJot.Detection;
using CallJot.Audio;
using CallJot.Video;
using CallJot.Playback;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Recording;

internal enum RecordingState { Idle, AwaitingConfirmation, Starting, Recording, Stopping, Failed, Suppressed }
internal record RecordingStatus(CallIdentity Id, RecordingState State, bool Active, bool Stale,
    long Started, string? Path, string? Error, long Request = 0, CallDetails? Details = null, bool Video = false);
internal record RecorderSnapshot(AppSettings Settings, CallPhase Phase, RecordingStatus[] Sessions, string? Result);

internal sealed class RecordingCoordinator(Func<IRecordingSession>? sessionFactory, RecordingStore store, AppSettings initial,
    string? historyDirectory = null, Func<CallDetails, RecordingOptions, IRecordingSession>? videoFactory = null,
    Func<string,long>? availableSpace = null)
{
    private sealed class Entry(CallIdentity id)
    {
        internal RecordingStatus Status = new(id, RecordingState.Idle, true, false, 0, null, null);
        internal IRecordingSession? Session;
        internal List<TimeSpan>? Marks;
        internal int Attempt;
        internal readonly Guid RecordingId = Guid.NewGuid();
        internal DateTimeOffset Created;
        internal string? Contact;
        internal LibraryDatabase? Database;
        internal bool CanConfirm;
        internal bool LowSpace;
        internal long LastCheck;
        internal RecordingOptions Options = new();
    }

    private readonly Func<string,long> available = availableSpace ?? DiskGuard.Available;
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<CallIdentity, Entry> entries = [];
    private AppSettings settings = initial;
    private bool exiting;
    private long nextRequest;
    private CallPhase phase = CallPhase.WeixinUnavailable;
    private string? result;
    internal event Action<RecorderSnapshot>? Changed;
    internal event Action<CallIdentity, float, float>? Levels;
    internal RecorderSnapshot Snapshot => new(settings, phase, entries.Values.Select(e => e.Status).ToArray(), result);
    private void Publish() => Changed?.Invoke(Snapshot);

    private async Task Serialize(Func<Task> operation)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (!exiting) await operation().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal Task ObserveAsync(CallStatus[] observations) => Serialize(async () =>
    {
        var next = observations.Max(o => o.Phase);
        bool changed = phase != next;
        phase = next;
        foreach (var (id, entry) in entries.ToArray())
        {
            var observation = Array.Find(observations, o => o.ActiveCall == id);
            if (observation != null)
            {
                entry.CanConfirm = observation.CanConfirm && !observation.IsStale;
                if (!entry.CanConfirm && entry.Status.State == RecordingState.AwaitingConfirmation)
                {
                    entry.Status = entry.Status with { State = RecordingState.Suppressed };
                    changed = true;
                }
                if (entry.Session != null && Environment.TickCount64 - entry.LastCheck >= 2000)
                {
                    entry.LastCheck = Environment.TickCount64;
                    changed |= await CheckSpace(entry);
                }
                if (entry.Session == null && observation.Details is { } details && entry.Status.Details != details)
                {
                    var old = entry.Status.Details;
                    var merged = details with { Contact = details.Contact ?? old?.Contact };
                    if (merged != old)
                    {
                        entry.Status = entry.Status with { Details = merged };
                        if (entry.Status.State == RecordingState.AwaitingConfirmation &&
                            (old?.Window != merged.Window || old?.WindowPid != merged.WindowPid || (merged.IsVideo && old?.IsVideo != true)))
                            RequestConfirmation(entry);
                        changed = true;
                    }
                }
                if (entry.Status.Stale != observation.IsStale)
                {
                    entry.Status = entry.Status with { Stale = observation.IsStale };
                    changed = true;
                }
                continue;
            }
            if (!entry.Status.Active) continue;
            entry.Status = entry.Status with { Active = false };
            await Stop(entry, RecordingState.Idle);
            if (entry.Status.State != RecordingState.Failed) entries.Remove(id);
            changed = true;
        }
        foreach (var item in observations)
        {
            if (item.ActiveCall is not { } id || entries.ContainsKey(id)) continue;
            foreach (var old in entries.Where(e => !e.Value.Status.Active).Select(e => e.Key).ToArray()) entries.Remove(old);
            var entry = entries[id] = new Entry(id);
            entry.Status = entry.Status with { Details = item.Details };
            entry.CanConfirm = item.CanConfirm && !item.IsStale;
            if (settings.AutoRecordEnabled && entry.CanConfirm) RequestConfirmation(entry);
            else entry.Status = entry.Status with { State = RecordingState.Suppressed };
            changed = true;
        }
        if (changed) Publish();
    });

    private async Task<bool> CheckSpace(Entry entry)
    {
        var elapsed = Stopwatch.GetElapsedTime(entry.Status.Started);
        long free;
        try { free = available(settings.OutputDirectory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            result = "暂时无法检查磁盘空间";
            return true;
        }
        if (free <= DiskGuard.Reserve(entry.Options, entry.Status.Video, elapsed))
        {
            await Stop(entry, RecordingState.Suppressed);
            result = "磁盘空间不足，已停止录制 · " + result;
            return true;
        }
        bool low = DiskGuard.Low(entry.Options, entry.Status.Video, elapsed, free);
        if (entry.LowSpace == low) return false;
        entry.LowSpace = low;
        result = low ? "磁盘空间不足，请尽快释放空间" : null;
        return true;
    }

    internal Task StopAsync(CallIdentity id, long? started = null) => Serialize(async () =>
    {
        if (entries.TryGetValue(id, out var entry) && entry.Session != null &&
            (started == null || entry.Status.Started == started)) await Stop(entry, RecordingState.Suppressed);
    });

    internal async Task<bool> MarkAsync(CallIdentity id, long started, TimeSpan elapsed)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (exiting || !entries.TryGetValue(id, out var entry) || entry.Status.State != RecordingState.Recording ||
                entry.Status.Started != started || elapsed < TimeSpan.Zero) return false;
            var marks = entry.Marks ??= [];
            if (marks.Count > 0 && elapsed - marks[^1] < PlaybackHistory.MinimumGap) return false;
            marks.Add(elapsed);
            return true;
        }
        finally { gate.Release(); }
    }

    private void RequestConfirmation(Entry entry)
    {
        entry.Status = entry.Status with { State = RecordingState.AwaitingConfirmation, Request = ++nextRequest, Started = 0 };
    }

    internal Task AnswerAsync(CallIdentity id, long request, bool accepted, bool video = false, string? contact = null) => Serialize(async () =>
    {
        if (!entries.TryGetValue(id, out var entry) || !entry.Status.Active ||
            !entry.CanConfirm || entry.Status.State != RecordingState.AwaitingConfirmation || entry.Status.Request != request) return;
        if (accepted) await Start(entry, video, contact);
        else
        {
            entry.Status = entry.Status with { State = RecordingState.Suppressed };
            Publish();
        }
    });

    internal Task RetryAsync(CallIdentity id) => Serialize(() =>
    {
        if (entries.TryGetValue(id, out var entry) && entry.Status.Active &&
            entry.Status.State is RecordingState.Suppressed or RecordingState.Failed)
        {
            if (entry.CanConfirm) RequestConfirmation(entry);
            else result = "请恢复通话窗口，等待计时控件可见后重试";
            Publish();
        }
        return Task.CompletedTask;
    });

    internal Task ConfigureAsync(AppSettings value) => Serialize(async () =>
    {
        if (entries.Values.Any(e => e.Session != null) &&
            (settings.MicrophoneDeviceId != value.MicrophoneDeviceId || settings.OutputDirectory != value.OutputDirectory))
            throw new InvalidOperationException("录音中无法更改麦克风或目录");
        bool toggle = value.AutoRecordEnabled != settings.AutoRecordEnabled;
        bool scopeChanged = value.MicrophoneDeviceId != settings.MicrophoneDeviceId || value.OutputDirectory != settings.OutputDirectory ||
            value.Recording != settings.Recording || value.Offline != settings.Offline;
        settings = value;
        if (scopeChanged)
            foreach (var pending in entries.Values.Where(e => e.Status.State == RecordingState.AwaitingConfirmation))
                RequestConfirmation(pending);
        if (toggle)
        {
            foreach (var entry in entries.Values.Where(e => e.Status.Active))
            {
                if (value.AutoRecordEnabled && entry.CanConfirm && entry.Session == null && entry.Status.State != RecordingState.AwaitingConfirmation)
                    RequestConfirmation(entry);
                else if (!value.AutoRecordEnabled && entry.Status.State == RecordingState.AwaitingConfirmation)
                    entry.Status = entry.Status with { State = RecordingState.Suppressed };
                else if (!value.AutoRecordEnabled && entry.Session != null) await Stop(entry, RecordingState.Suppressed);
            }
        }
        Publish();
    });

    internal Task ShutdownAsync() => Serialize(async () =>
    {
        exiting = true;
        foreach (var entry in entries.Values) await Stop(entry, RecordingState.Idle);
    });

    private async Task Start(Entry entry, bool video, string? contact)
    {
        result = null;
        entry.Status = entry.Status with { State = RecordingState.Starting, Error = null, Path = null, Started = 0, Video = video };
        Publish();
        try
        {
            var details = entry.Status.Details;
            var options = entry.Options = settings.Recording;
            long free = available(settings.OutputDirectory);
            if (free <= DiskGuard.Reserve(options, video, TimeSpan.Zero)) throw new IOException("磁盘空间不足，请更换目录或释放空间");
            entry.LowSpace = DiskGuard.Low(options, video, TimeSpan.Zero, free);
            if (entry.LowSpace) result = "磁盘空间不足，请尽快释放空间";
            entry.LastCheck = Environment.TickCount64 - 2000;
            if (video && (details == null || details.Window == 0 || details.WindowPid <= 0 || entry.Status.Stale))
                throw new InvalidOperationException("通话窗口不可用，请恢复窗口后重试");
            string path = store.Reserve(settings.OutputDirectory, options, contact ?? details?.Contact, video, entry.Attempt + 1);
            entry.Attempt++;
            entry.Created = DateTimeOffset.Now;
            entry.Contact = contact ?? details?.Contact;
            entry.Database = store.Library;
            entry.Database?.BeginCapture(path);
            entry.Status = entry.Status with { Path = path };
            IRecordingSession Audio() => sessionFactory?.Invoke() ?? new CallAudioSession(options.SplitChannels);
            var session = entry.Session = video
                ? videoFactory?.Invoke(details!, options) ?? new VideoSession(details!.Window, details.WindowPid, options.Width, options.Height, options.FrameRate, options.SplitChannels)
                : options.Audio == AudioFormat.Wav && options.SampleRate == 48000 ? Audio() : new AudioExportSession(Audio(), options);
            var id = entry.Status.Id;
            session.Levels += (remote, mic) => Levels?.Invoke(id, remote, mic);
            session.Failed += error => _ = Task.Run(() => Serialize(async () =>
            {
                if (entry.Session == session) await Stop(entry, RecordingState.Failed, error);
            }));
            await session.StartAsync(id.RootProcessId, settings.MicrophoneDeviceId, path, CancellationToken.None);
            entry.Status = entry.Status with { State = RecordingState.Recording, Started = Stopwatch.GetTimestamp() };
            Publish();
        }
        catch (Exception error) { await Stop(entry, RecordingState.Failed, error); }
    }

    private async Task Stop(Entry entry, RecordingState target, Exception? error = null)
    {
        if (entry.Session is { } session)
        {
            entry.Status = entry.Status with { State = RecordingState.Stopping };
            Publish();
            try { await session.StopAsync(); } catch (Exception e) { error ??= e; }
            try { await session.DisposeAsync(); } catch (Exception e) { error ??= e; }
            entry.Session = null;
        }
        else if (error == null) return;

        string? message = error?.Message;
        if (error != null && entry.Status.Path is { } path)
        {
            try { store.Interrupt(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { message += " · " + e.Message; }
        }
        result = error == null ? "保存成功 · " + Path.GetFileName(entry.Status.Path) : "录制中断";
        if (entry.Database != null && entry.Status.Path is { } finalized)
        {
            try
            {
                entry.Database.EndCapture(finalized, entry.RecordingId, entry.Contact, entry.Options.SplitChannels, entry.Created, entry.Marks);
                entry.Marks = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
            {
                store.Fallback("资料库写入失败，已使用文件夹模式 · " + e.Message);
                result = store.LibraryWarning;
            }
            finally { entry.Database = null; }
        }
        if (entry.Marks is { Count: > 0 } marks)
        {
            entry.Marks = null;
            var file = RecordingStore.Read(new FileInfo(entry.Status.Path!));
            if (file.Length is { } length && length > TimeSpan.Zero)
            {
                try
                {
                    var history = PlaybackHistory.Load(file.Path, length, historyDirectory);
                    foreach (var mark in marks) history.Add(mark < length ? mark : length - TimeSpan.FromTicks(1));
                    history.Save();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result += " · 书签保存失败";
                }
            }
        }
        entry.Status = entry.Status with { State = error == null ? target : RecordingState.Failed, Error = message };
        Publish();
    }
}
