using System.Diagnostics;
using CallJot.Detection;
using CallJot.Diagnostics;
using CallJot.Audio;
using CallJot.Video;
using CallJot.Playback;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Recording;

internal enum RecordingState { Idle, AwaitingConfirmation, Starting, Recording, Pausing, Paused, Resuming, Stopping, Failed, Suppressed }
internal record RecordingStatus(CallIdentity Id, RecordingState State, bool Active, bool Stale,
    long Started, string? Path, string? Error, long Request = 0, CallDetails? Details = null, bool Video = false,
    TimeSpan Offset = default, bool CanResume = false, CaptureAlert Alert = CaptureAlert.None)
{
    internal bool Muted { get; init; }
    internal int? RemainingMinutes { get; init; }
    internal bool Busy => State is RecordingState.Starting or RecordingState.Recording or RecordingState.Pausing or
        RecordingState.Paused or RecordingState.Resuming or RecordingState.Stopping;
    internal TimeSpan Elapsed => Offset + (State == RecordingState.Recording && Started != 0 ? Stopwatch.GetElapsedTime(Started) : TimeSpan.Zero);
}
internal record RecorderSnapshot(AppSettings Settings, CallPhase Phase, RecordingStatus[] Sessions, string? Result);

internal sealed class RecordingCoordinator(Func<IRecordingSession>? sessionFactory, RecordingStore store, AppSettings initial,
    string? historyDirectory = null, Func<CallDetails, RecordingOptions, IRecordingSession>? videoFactory = null,
    Func<string,long>? availableSpace = null, DetectionRules? detectionRules = null)
{
    private sealed class Entry(CallIdentity id)
    {
        internal RecordingStatus Status = new(id, RecordingState.Idle, true, false, 0, null, null);
        internal SegmentedSession? Session;
        internal List<TimeSpan>? Marks;
        internal Dictionary<TimeSpan, string>? Notes;
        internal Dictionary<TimeSpan, byte[]>? Pictures;
        internal int Attempt;
        internal readonly Guid RecordingId = Guid.NewGuid();
        internal DateTimeOffset Created;
        internal string? Contact;
        internal Guid? Profile;
        internal string Directory = "";
        internal LibraryDatabase? Database;
        internal bool CanConfirm;
        internal bool Ignored;
        internal bool AutoTranscribe;
        internal bool LowSpace;
        internal long LastCheck;
        internal long PreviousFree;
        internal TimeSpan PreviousElapsed;
        internal RecordingOptions Options = new();
    }

    private readonly Func<string,long> available = availableSpace ?? DiskGuard.Available;
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<CallIdentity, Entry> entries = [];
    private AppSettings settings = initial;
    private bool exiting;
    private long nextRequest;
    private CallPhase phase = CallPhase.SourceUnavailable;
    private string? result;
    internal event Action<RecorderSnapshot>? Changed;
    internal event Action<Guid, string>? RecordingSaved;
    internal event Action<bool, bool>? RecordingFinished;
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
                if (entry.Session != null && entry.Status.Details is { } target && observation.Details is { } live)
                {
                    bool replaced = target.Window != live.Window || target.WindowPid != live.WindowPid;
                    bool peerChanged = target.ContactId != null && live.ContactId != null && target.ContactId != live.ContactId;
                    if (replaced && !entry.Status.Video && id.Source == CallSource.Weixin && entry.CanConfirm &&
                        live.Window != 0 && live.WindowPid > 0 && id.Source.ValidAccount(target.ContactId) &&
                        target.ContactId == live.ContactId && !string.IsNullOrWhiteSpace(target.Contact) && target.Contact == live.Contact)
                    {
                        // Process loopback stays on the same tree. Future segments must verify the new HWND.
                        entry.Status = entry.Status with { Details = live };
                        changed = true;
                    }
                    else if (replaced || peerChanged || entry.Status.Video && !live.IsVideo)
                    {
                        await Stop(entry, RecordingState.Suppressed);
                        changed = true;
                    }
                }
                bool canResume = entry.CanConfirm && (!entry.Status.Video || observation.Details is { IsVideo: true } &&
                    observation.Details.Window == entry.Status.Details?.Window && observation.Details.WindowPid == entry.Status.Details.WindowPid);
                if (entry.Status.CanResume != canResume)
                {
                    entry.Status = entry.Status with { CanResume = canResume };
                    changed = true;
                }
                if (entry.Session != null && entry.Status.State == RecordingState.Recording && Environment.TickCount64 - entry.LastCheck >= 2000)
                {
                    entry.LastCheck = Environment.TickCount64;
                    changed |= await CheckSpace(entry);
                }
                var alert = CaptureAlert.None;
                if (entry.Session != null && entry.Status.State == RecordingState.Recording)
                {
                    alert = entry.Session.Evaluate(entry.Status, observation.Root.Id == id.RootProcessId);
                    if (entry.LowSpace) alert = CaptureAlert.Disk;
                }
                if (entry.Status.Alert != alert)
                {
                    entry.Status = entry.Status with { Alert = alert };
                    changed = true;
                }
                if (entry.Session == null && observation.Details is { } details && entry.Status.Details != details)
                {
                    entry.Status = entry.Status with { Details = details };
                    if (entry.Status.State == RecordingState.AwaitingConfirmation) RequestConfirmation(entry);
                    changed = true;
                }
                if (entry.Ignored && entry.CanConfirm && settings.AutoRecordEnabled && !settings.Sources.Ignore(id.Source, observation.Details))
                {
                    RequestConfirmation(entry);
                    changed = true;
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
            if (item.ActiveCall is not { } id || entries.ContainsKey(id) || !settings.Sources.Enabled(id.Source)) continue;
            foreach (var old in entries.Where(e => !e.Value.Status.Active).Select(e => e.Key).ToArray()) entries.Remove(old);
            var entry = entries[id] = new Entry(id);
            entry.Status = entry.Status with { Details = item.Details };
            entry.CanConfirm = item.CanConfirm && !item.IsStale;
            entry.Ignored = settings.Sources.Ignore(id.Source, item.Details);
            if (settings.AutoRecordEnabled && entry.CanConfirm && !entry.Ignored) RequestConfirmation(entry);
            else entry.Status = entry.Status with { State = RecordingState.Suppressed };
            changed = true;
        }
        if (changed) Publish();
    });

    private async Task<bool> CheckSpace(Entry entry)
    {
        var elapsed = entry.Status.Elapsed;
        long free;
        try { free = available(entry.Directory); }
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
        long rate = DiskGuard.BytesPerSecond(entry.Options, entry.Status.Video);
        var delta = (elapsed - entry.PreviousElapsed).TotalSeconds;
        if (entry.PreviousFree > free && delta >= 1) rate = Math.Max(rate, (long)((entry.PreviousFree - free) / delta));
        entry.PreviousFree = free;
        entry.PreviousElapsed = elapsed;
        long usable = free - DiskGuard.Reserve(entry.Options, entry.Status.Video, elapsed);
        int minutes = (int)Math.Min(int.MaxValue, usable / (double)rate / 120);
        bool changed = minutes != entry.Status.RemainingMinutes;
        if (changed) entry.Status = entry.Status with { RemainingMinutes = minutes };
        if (entry.LowSpace == low) return changed;
        entry.LowSpace = low;
        result = low ? "磁盘空间不足，请尽快释放空间" : null;
        return true;
    }

    internal Task TogglePauseAsync(RecordingStatus expected) => Serialize(async () =>
    {
        if (!entries.TryGetValue(expected.Id, out var entry) || entry.Session is not { } session ||
            entry.Status.State != expected.State || entry.Status.Started != expected.Started || !entry.Status.Active) return;
        try
        {
            if (entry.Status.State == RecordingState.Recording)
            {
                entry.Status = entry.Status with { Offset = entry.Status.Elapsed, State = RecordingState.Pausing, Alert = CaptureAlert.None };
                Publish();
                await session.PauseAsync();
                entry.Status = entry.Status with { State = RecordingState.Paused, Offset = session.Recorded };
                result = null;
                Publish();
            }
            else if (entry.Status.State == RecordingState.Paused)
            {
                if (!entry.Status.CanResume || !entry.CanConfirm)
                {
                    result = "通话窗口不可用，无法继续，请恢复原窗口或停止保存。";
                    Publish();
                    return;
                }
                if (await CheckSpace(entry) && entry.Session == null) return;
                entry.Status = entry.Status with { State = RecordingState.Resuming };
                Publish();
                await session.ResumeAsync();
                entry.Status = entry.Status with { State = RecordingState.Recording, Started = Stopwatch.GetTimestamp() };
                result = entry.LowSpace ? "磁盘空间不足，请尽快释放空间" : null;
                Publish();
            }
        }
        catch (Exception ex) { await Stop(entry, RecordingState.Failed, ex); }
    });

    internal Task StopAsync(CallIdentity id, long? started = null) => Serialize(async () =>
    {
        if (entries.TryGetValue(id, out var entry) && entry.Session != null &&
            (started == null || entry.Status.Started == started)) await Stop(entry, RecordingState.Suppressed);
    });

    internal async Task<bool> MarkAsync(CallIdentity id, long started, TimeSpan elapsed, string? note = null, byte[]? picture = null)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (exiting || !entries.TryGetValue(id, out var entry) || entry.Status.State != RecordingState.Recording ||
                entry.Status.Started != started || elapsed < TimeSpan.Zero) return false;
            if ((note != null || picture != null) && entry.Database == null) return false;
            if (picture != null && (entry.Pictures?.Values.Sum(p => (long)p.Length) ?? 0) + picture.Length > 64L * 1024 * 1024) return false;
            var marks = entry.Marks ??= [];
            int at = marks.BinarySearch(elapsed);
            if (at >= 0) return false;
            at = ~at;
            if (at > 0 && elapsed - marks[at - 1] < PlaybackHistory.MinimumGap ||
                at < marks.Count && marks[at] - elapsed < PlaybackHistory.MinimumGap) return false;
            marks.Insert(at, elapsed);
            if (note != null) (entry.Notes ??= [])[elapsed] = note;
            if (picture != null) (entry.Pictures ??= [])[elapsed] = picture;
            try { entry.Session!.Mark(marks); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result = "临时书签写入失败，结束时将重试";
                Publish();
            }
            return true;
        }
        finally { gate.Release(); }
    }

    private void RequestConfirmation(Entry entry)
    {
        entry.Ignored = false;
        entry.Status = entry.Status with { State = RecordingState.AwaitingConfirmation, Request = ++nextRequest, Started = 0, Offset = default };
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

    internal Task SetHelloAsync(bool enabled, string path) => Serialize(() =>
    {
        var next = settings with { RequireHello = enabled };
        next.Save(path);
        settings = next;
        Publish();
        return Task.CompletedTask;
    });

    internal Task ConfigureAsync(AppSettings value, string? path = null) => Serialize(async () =>
    {
        if (entries.Values.Any(e => e.Session != null) &&
            (settings.MicrophoneDeviceId != value.MicrophoneDeviceId || settings.OutputDirectory != value.OutputDirectory || settings.Sources != value.Sources))
            throw new InvalidOperationException("录制期间无法更改通话来源、麦克风或目录");
        // A delayed settings edit must not undo a verified Windows Hello choice.
        if (value.RequireHello != settings.RequireHello) value = value with { RequireHello = settings.RequireHello };
        if (path != null) value.Save(path);
        bool toggle = value.AutoRecordEnabled != settings.AutoRecordEnabled;
        bool sourceChanged = settings.Sources != value.Sources;
        bool scopeChanged = value.MicrophoneDeviceId != settings.MicrophoneDeviceId || value.OutputDirectory != settings.OutputDirectory ||
            value.Recording != settings.Recording || value.Offline != settings.Offline || value.ActiveAi.AutoTranscribe != settings.ActiveAi.AutoTranscribe ||
            !settings.Contacts.SequenceEqual(value.Contacts);
        settings = value;
        if (!value.ActiveAi.AutoTranscribe)
            foreach (var entry in entries.Values) entry.AutoTranscribe = false;
        if (sourceChanged)
        {
            foreach (var (id, entry) in entries.ToArray())
            {
                if (!settings.Sources.Enabled(id.Source)) entries.Remove(id);
                else if (entry.Status.State == RecordingState.AwaitingConfirmation && settings.Sources.Ignore(id.Source, entry.Status.Details))
                {
                    entry.Ignored = true;
                    entry.Status = entry.Status with { State = RecordingState.Suppressed };
                }
                else if (entry.Ignored && settings.AutoRecordEnabled && entry.CanConfirm && !settings.Sources.Ignore(id.Source, entry.Status.Details))
                    RequestConfirmation(entry);
            }
        }
        if (scopeChanged)
            foreach (var pending in entries.Values.Where(e => e.Status.State == RecordingState.AwaitingConfirmation))
                RequestConfirmation(pending);
        if (toggle)
        {
            foreach (var entry in entries.Values.Where(e => e.Status.Active))
            {
                if (value.AutoRecordEnabled && entry.CanConfirm && entry.Session == null && entry.Status.State != RecordingState.AwaitingConfirmation &&
                    !value.Sources.Ignore(entry.Status.Id.Source, entry.Status.Details))
                    RequestConfirmation(entry);
                else if (!value.AutoRecordEnabled && entry.Status.State == RecordingState.AwaitingConfirmation)
                    entry.Status = entry.Status with { State = RecordingState.Suppressed };
                else if (!value.AutoRecordEnabled && entry.Session != null) await Stop(entry, RecordingState.Suppressed);
            }
        }
        Publish();
    });

    internal async Task<Windows.Graphics.Imaging.SoftwareBitmap?> PreviewAsync(RecordingStatus expected, bool fullSize = false)
    {
        VideoSession? video = null;
        await Serialize(() =>
        {
            if (entries.TryGetValue(expected.Id, out var entry) && entry.Status.Request == expected.Request &&
                entry.Status is { Video: true, Active: true, Stale: false, State: RecordingState.Recording }) video = entry.Session?.ActiveVideo;
            return Task.CompletedTask;
        });
        return video == null || video.IsMinimized ? null : await video.PreviewAsync(fullSize);
    }

    internal Task SwitchMicrophoneAsync(RecordingStatus expected, string deviceId) => Serialize(async () =>
    {
        if (!entries.TryGetValue(expected.Id, out var entry) || entry.Status.Request != expected.Request ||
            entry.Status.State != RecordingState.Recording || entry.Session == null) throw new InvalidOperationException("本次录制已结束或暂停");
        await entry.Session.SwitchAsync(deviceId);
        result = "本次录制已切换麦克风";
        Publish();
    });

    internal async Task<CallAudioSession?> CaptionSourceAsync(RecordingStatus expected)
    {
        CallAudioSession? source = null;
        await Serialize(() =>
        {
            if (entries.TryGetValue(expected.Id, out var entry) && entry.Status.Request == expected.Request &&
                entry.Status is { Active: true, Stale: false, State: RecordingState.Recording }) source = entry.Session?.Audio;
            return Task.CompletedTask;
        });
        return source;
    }

    internal Task ToggleMuteAsync(RecordingStatus expected) => Serialize(() =>
    {
        if (entries.TryGetValue(expected.Id, out var entry) && entry.Status.Request == expected.Request &&
            entry.Status.State is RecordingState.Recording or RecordingState.Paused && entry.Session != null)
        {
            entry.Session.Mute(!entry.Status.Muted);
            entry.Status = entry.Status with { Muted = !entry.Status.Muted };
            Publish();
        }
        return Task.CompletedTask;
    });

    internal Task ShutdownAsync() => Serialize(async () =>
    {
        exiting = true;
        foreach (var entry in entries.Values) await Stop(entry, RecordingState.Idle);
    });

    private async Task Start(Entry entry, bool video, string? contact)
    {
        result = null;
        entry.Status = entry.Status with { State = RecordingState.Starting, Error = null, Path = null, Started = 0, Video = video, CanResume = entry.CanConfirm, Muted = false };
        Publish();
        try
        {
            var details = entry.Status.Details;
            var profile = ContactProfile.Resolve(settings, entry.Status.Id, details);
            entry.Profile = profile?.Id;
            var options = entry.Options = profile?.Options(settings.Recording) ?? settings.Recording;
            entry.Directory = profile?.Folder is { Length: > 0 } directory ? directory : settings.OutputDirectory;
            if (profile?.Folder.Length > 0 && !Directory.Exists(entry.Directory)) throw new IOException("联系人录制目录不可用，请修改联系人设置。");
            long free = available(entry.Directory);
            if (free <= DiskGuard.Reserve(options, video, TimeSpan.Zero)) throw new IOException("磁盘空间不足，请更换目录或释放空间");
            entry.LowSpace = DiskGuard.Low(options, video, TimeSpan.Zero, free);
            entry.PreviousFree = free;
            entry.PreviousElapsed = TimeSpan.Zero;
            entry.Status = entry.Status with { RemainingMinutes = null };
            if (entry.LowSpace) result = "磁盘空间不足，请尽快释放空间";
            entry.LastCheck = Environment.TickCount64 - 2000;
            if (video && (details is not { IsVideo: true, Window: not 0, WindowPid: > 0 } || entry.Status.Stale))
                throw new InvalidOperationException("通话窗口不可用，请恢复窗口后重试");
            string path = store.Reserve(entry.Directory, options, contact ?? details?.Contact, video, entry.Attempt + 1);
            entry.Attempt++;
            entry.Created = DateTimeOffset.Now;
            entry.Contact = contact ?? details?.Contact;
            entry.Database = store.Library;
            entry.AutoTranscribe = settings.ActiveAi.AutoTranscribe;
            entry.Database?.BeginCapture(path);
            entry.Status = entry.Status with { Path = path };
            var id = entry.Status.Id;
            IRecordingSession CreateSegment()
            {
                if (video && videoFactory != null) return videoFactory(details!, options);
                if (!video && sessionFactory != null) return sessionFactory();
                var target = entry.Status.Details ?? throw new IOException("无法确认通话窗口");
                CallDetector.VerifyTarget(id, target, video, detectionRules ?? DetectionRules.BuiltIn);
                return video
                    ? new VideoSession(target.Window, target.WindowPid, options.Width, options.Height, options.FrameRate, options.SplitChannels)
                    : new CallAudioSession(options.SplitChannels);
            }
            var session = entry.Session = new SegmentedSession(CreateSegment, options, video);
            session.MicrophoneRestored += gap => _ = Serialize(() =>
            {
                if (entry.Session == session)
                {
                    result = $"麦克风已恢复 · {entry.Status.Elapsed:hh\\:mm\\:ss} 前约 {gap.TotalSeconds:F1} 秒输入中断";
                    Publish();
                }
                return Task.CompletedTask;
            });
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
        IReadOnlyList<TimeSpan>? durations = null;
        string? audio = null, audioWarning = null, retainedFolder = null;
        if (entry.Session is { } session)
        {
            entry.Status = entry.Status with { Offset = entry.Status.Elapsed, State = RecordingState.Stopping };
            Publish();
            try { await session.StopAsync(); } catch (Exception e) { error ??= e; }
            try { await session.DisposeAsync(); } catch (Exception e) { error ??= e; }
            durations = session.Durations;
            if (error == null) entry.Status = entry.Status with { Offset = session.Recorded };
            retainedFolder = session.RetainedFolder;
            audio = session.SavedAudio;
            audioWarning = session.AudioWarning;
            entry.Session = null;
        }
        else if (error == null) return;

        string? message = error == null ? null : AlertText.Failure(error);
        if (retainedFolder != null) message += $" · 原始分段保留于 {retainedFolder}";
        if (error != null && entry.Status.Path is { } path)
        {
            try { store.Interrupt(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { message += " · " + e.Message; }
        }
        // The tray keeps this status after a recording can be moved into encrypted storage.
        result = error == null ? settings.English ? "Saved" : "保存成功" : settings.English ? "Recording interrupted" : "录制中断";
        if (audioWarning != null) result += " · " + audioWarning;
        else if (audio != null) result += " · 已另存 WAV";
        if (entry.Database != null && entry.Status.Path is { } finalized)
        {
            try
            {
                entry.Database.EndCapture(finalized, entry.RecordingId, entry.Contact, entry.Options.SplitChannels, entry.Created, entry.Marks,
                    durations, entry.Status.Id.Source.Label(), entry.Notes, entry.Pictures, entry.Profile);
                if (audio != null) entry.Database.EndCapture(audio, entry.RecordingId, entry.Contact, entry.Options.SplitChannels,
                    entry.Created, entry.Marks, durations, entry.Status.Id.Source.Label(), entry.Notes);
                if (error == null && entry.AutoTranscribe && settings.ActiveAi.AutoTranscribe && durations is { Count: > 0 })
                    RecordingSaved?.Invoke(entry.RecordingId, finalized);
                entry.Marks = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
            {
                store.Fallback("资料库写入失败，已使用文件夹模式 · " + e.Message);
                result = store.LibraryWarning;
            }
            finally { entry.Database = null; entry.Notes = null; entry.Pictures = null; }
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
        entry.Status = entry.Status with { State = error == null ? target : RecordingState.Failed, Error = message, Alert = CaptureAlert.None };
        Publish();
        RecordingFinished?.Invoke(error == null && durations is { Count: > 0 }, settings.English);
    }
}
