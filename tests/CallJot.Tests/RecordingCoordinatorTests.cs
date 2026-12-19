using CallJot.Audio;
using CallJot.Detection;
using CallJot.Recording;
using CallJot.Playback;
using CallJot.Settings;
using CallJot.Storage;

namespace CallJot.Tests;

[TestClass]
public class RecordingCoordinatorTests
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private readonly RecordingStore store = new();
    private readonly List<Session> sessions = [];
    private readonly CallIdentity id = new(42, DateTime.UnixEpoch, 1);
    private AppSettings Settings => new() { OutputDirectory = folder.FullName };
    private RecordingCoordinator Create(AppSettings? value = null) => new(() =>
    {
        var session = new Session();
        sessions.Add(session);
        return session;
    }, store, value ?? Settings, folder.FullName);
    [TestCleanup] public void Cleanup() => folder.Delete(true);
    private static CallStatus Connected(CallIdentity id) => new(new(id.RootProcessId, id.RootStartedUtc, id.Source), CallPhase.Connected, id);

    private sealed class Session : IRecordingSession
    {
        public event Action<Exception>? Failed;
        public event Action<float, float>? Levels;
        public int Pid, Stops;
        public string Path = "";
        public bool Disposed, DiskFull;
        public Task StartAsync(int pid, string? microphone, string path, CancellationToken token)
        {
            Pid = pid;
            Path = path;
            if (microphone == "denied") throw new UnauthorizedAccessException("麦克风访问被拒绝");
            using var output = new PcmOutput(File.OpenWrite(path));
            output.Write([1, -1], 2);
            Levels?.Invoke(.5f, .5f);
            return Task.CompletedTask;
        }
        public void LoseDevice() => Failed?.Invoke(new IOException("设备已移除"));
        public Task StopAsync()
        {
            Stops++;
            if (DiskFull) throw new IOException("磁盘写入失败");
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private static Task Accept(RecordingCoordinator c)
    {
        var request = c.Snapshot.Sessions.Single(s => s.State == RecordingState.AwaitingConfirmation);
        return c.AnswerAsync(request.Id, request.Request, true);
    }

    [TestMethod]
    public async Task VideoChoiceUsesConfirmedWindowAndEditedDisplayName()
    {
        var details = new CallDetails(324, 123, true, "联系人");
        var video = new Session();
        var c = new RecordingCoordinator(() => throw new AssertFailedException("unexpected audio"), store, Settings, folder.FullName,
            (target, _) => { Assert.AreEqual(details, target); return video; });
        await c.ObserveAsync([Connected(id) with { Details = details }]);
        Assert.IsEmpty(folder.GetFiles());
        await c.AnswerAsync(id, c.Snapshot.Sessions.Single().Request, true, true, "小王");
        Assert.EndsWith("_小王.mp4", c.Snapshot.Sessions.Single().Path!);
        Assert.IsTrue(c.Snapshot.Sessions.Single().Video);
        await c.ShutdownAsync();
        Assert.AreEqual(1, video.Stops);
    }

    [TestMethod]
    public async Task DuplicatePauseAndResumeKeepOneFileAndOneMediaTimeline()
    {
        var db = new LibraryDatabase(Path.Combine(folder.FullName, "data"));
        var c = new RecordingCoordinator(() =>
        {
            var session = new Session();
            sessions.Add(session);
            return session;
        }, new RecordingStore(db), Settings);
        await c.ObserveAsync([Connected(id)]);
        await Accept(c);
        var first = c.Snapshot.Sessions.Single();
        using (var wav = new PcmOutput(File.Create(sessions.Single().Path))) wav.Write(new float[96000], 96000);
        await Task.WhenAll(c.TogglePauseAsync(first), c.TogglePauseAsync(first));
        var paused = c.Snapshot.Sessions.Single();
        Assert.AreEqual(TimeSpan.FromSeconds(1), paused.Elapsed);
        Assert.IsTrue(sessions.Single().Disposed);
        Assert.AreEqual(RecordingState.Paused, paused.State);
        Assert.IsFalse(await c.MarkAsync(id, paused.Started, paused.Elapsed));
        Assert.IsEmpty(CallJot.Recovery.RecoveryService.Scan(folder.FullName));
        await c.ObserveAsync([Connected(id) with { CanConfirm = false }]);
        await c.TogglePauseAsync(paused);
        Assert.HasCount(1, sessions);
        await c.ObserveAsync([Connected(id)]);
        await Task.WhenAll(c.TogglePauseAsync(paused), c.TogglePauseAsync(paused));
        Assert.HasCount(2, sessions);
        var next = c.Snapshot.Sessions.Single();
        Assert.AreEqual(first.Path, next.Path);
        Assert.AreEqual(TimeSpan.FromSeconds(1), next.Offset);
        Assert.IsTrue(await c.MarkAsync(id, next.Started, TimeSpan.FromSeconds(1.2)));
        using (var wav = new PcmOutput(File.Create(sessions[1].Path))) wav.Write(new float[48000], 48000);
        await c.TogglePauseAsync(next);
        await c.ObserveAsync([new(default, CallPhase.Idle, null)]);
        var media = db.Query().Single();
        Assert.AreEqual(TimeSpan.FromSeconds(1.5), media.Length);
        Assert.AreEqual(TimeSpan.FromSeconds(1.2), media.Bookmarks.Single());
        Assert.IsTrue(sessions.All(s => s.Disposed && s.Stops == 1));
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT end_ms FROM segments WHERE ordinal=1";
        Assert.AreEqual(1500L, cmd.ExecuteScalar());
    }

    [TestMethod]
    public async Task InvalidFinalMediaIsNotReportedAsSaved()
    {
        var c = Create();
        await c.ObserveAsync([Connected(id)]);
        await Accept(c);
        File.WriteAllText(sessions[0].Path, "invalid");
        await c.StopAsync(id);
        Assert.AreEqual(RecordingState.Failed, c.Snapshot.Sessions.Single().State);
        Assert.AreEqual("录制中断", c.Snapshot.Result);
    }

    [TestMethod]
    public async Task VideoCannotStartWithoutValidWindow()
    {
        var c = Create();
        await c.ObserveAsync([Connected(id)]);
        await c.AnswerAsync(id, c.Snapshot.Sessions.Single().Request, true, true);
        Assert.AreEqual(RecordingState.Failed, c.Snapshot.Sessions.Single().State);
        Assert.IsEmpty(sessions);
        Assert.IsEmpty(folder.GetFiles());
    }

    [TestMethod]
    public async Task LiveMarksBelongToFinalizedTakeAndOldControlsCannotStopRetry()
    {
        var c = Create();
        await c.ObserveAsync([Connected(id)]);
        Assert.IsFalse(await c.MarkAsync(id, 0, TimeSpan.Zero));
        await Accept(c);
        var first = c.Snapshot.Sessions.Single();
        var mark = TimeSpan.FromMilliseconds(320);
        Assert.IsTrue(await c.MarkAsync(id, first.Started, mark));
        Assert.IsFalse(await c.MarkAsync(id, first.Started, mark + TimeSpan.FromMilliseconds(10)));
        using (var output = new PcmOutput(File.Create(sessions.Single().Path))) output.Write(new float[96000], 96000);
        await c.StopAsync(id, first.Started);
        var history = PlaybackHistory.Load(first.Path!, TimeSpan.FromSeconds(1), folder.FullName);
        Assert.AreEqual(mark, history.Bookmarks.Single());
        await c.RetryAsync(id);
        await Accept(c);
        await c.StopAsync(id, first.Started);
        Assert.IsFalse(await c.MarkAsync(id, first.Started, mark));
        Assert.AreEqual(RecordingState.Recording, c.Snapshot.Sessions.Single().State);
        await c.ShutdownAsync();
    }

    [TestMethod]
    public async Task InvalidWindowEvidenceAndChangedConsentScopeRejectStaleApproval()
    {
        var c = Create();
        await c.ObserveAsync([Connected(id)]);
        var pending = c.Snapshot.Sessions.Single();
        await c.ConfigureAsync(Settings with { Recording = new() { SplitChannels = true } });
        await c.AnswerAsync(id, pending.Request, true);
        Assert.IsEmpty(sessions);
        var updated = c.Snapshot.Sessions.Single();
        await c.ObserveAsync([Connected(id) with { CanConfirm = false }]);
        await c.AnswerAsync(id, updated.Request, true);
        await c.ObserveAsync([Connected(id)]);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        Assert.IsEmpty(folder.GetFiles());
        Assert.IsEmpty(sessions);
        await c.RetryAsync(id);
        await Accept(c);
        Assert.HasCount(1, sessions);
        await c.ShutdownAsync();
    }

    [TestMethod]
    public async Task CriticalFreeSpaceRefusesNewFilesAndFinalizesExistingRecording()
    {
        long free = 1;
        var session = new Session();
        var c = new RecordingCoordinator(() => session, store, Settings, folder.FullName, availableSpace: _ => free);
        await c.ObserveAsync([Connected(id)]);
        await Accept(c);
        Assert.IsEmpty(folder.GetFiles());
        Assert.AreEqual(RecordingState.Failed, c.Snapshot.Sessions.Single().State);
        free = 240 * DiskGuard.MiB;
        await c.RetryAsync(id);
        await Accept(c);
        Assert.Contains("磁盘空间不足", c.Snapshot.Result!);
        free = 0;
        await c.ObserveAsync([Connected(id)]);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        Assert.AreEqual(1, session.Stops);
        Assert.IsTrue(session.Disposed);
        Assert.IsTrue(store.List(folder.FullName, []).Single().Playable);
        var mp3 = new RecordingOptions { Audio = AudioFormat.Mp3 };
        Assert.IsGreaterThan(DiskGuard.Reserve(mp3, false, TimeSpan.Zero), DiskGuard.Reserve(mp3, false, TimeSpan.FromHours(2)));
        Assert.IsGreaterThan(DiskGuard.BytesPerSecond(mp3, false), DiskGuard.BytesPerSecond(mp3, true));
    }

    [TestMethod]
    public async Task DeclineDisconnectAndOldResponsesCannotStartCapture()
    {
        var c = Create();
        await c.ObserveAsync([Connected(id)]);
        var first = c.Snapshot.Sessions.Single();
        await c.ObserveAsync([Connected(id)]);
        Assert.AreEqual(first.Request, c.Snapshot.Sessions.Single().Request);
        Assert.IsEmpty(folder.GetFiles());
        Assert.IsEmpty(sessions);
        await c.AnswerAsync(id, first.Request, false);
        await c.ObserveAsync([Connected(id)]);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        await c.RetryAsync(id);
        await c.AnswerAsync(id, first.Request, true);
        var retry = c.Snapshot.Sessions.Single();
        await c.ConfigureAsync(Settings with { AutoRecordEnabled = false });
        await c.AnswerAsync(id, retry.Request, true);
        await c.ConfigureAsync(Settings);
        var last = c.Snapshot.Sessions.Single();
        await c.ObserveAsync([new(default, CallPhase.Idle, null)]);
        await c.AnswerAsync(id, last.Request, true);
        Assert.IsEmpty(folder.GetFiles());
        Assert.IsEmpty(sessions);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task AutomaticTranscriptionOnlyReceivesEnabledValidatedRecordings(bool enabled, bool interrupted)
    {
        var database = new LibraryDatabase(Path.Combine(folder.FullName, "data"));
        var session = new Session { DiskFull = interrupted };
        var c = new RecordingCoordinator(() => session, new RecordingStore(database), Settings with { Ai = new() { AutoTranscribe = enabled } });
        var saved = new List<(Guid, string)>();
        c.RecordingSaved += (owner, file) => saved.Add((owner, file));
        var notifications = new List<bool>();
        c.RecordingFinished += (success, _) => notifications.Add(success);
        await c.ObserveAsync([Connected(id)]);
        await Accept(c);
        Assert.IsEmpty(saved);
        Assert.IsEmpty(notifications);
        await c.StopAsync(id);
        Assert.AreEqual(!interrupted, notifications.Single());
        if (enabled && !interrupted)
        {
            var record = database.Query().Single();
            Assert.AreEqual((record.RecordingId, record.Path), saved.Single());
            Assert.DoesNotContain(record.Name, c.Snapshot.Result!);
        }
        else Assert.IsEmpty(saved);
    }

    [TestMethod]
    public async Task ParallelPlatformsKeepSeparateConsentFilesAndLibraryRecords()
    {
        var db = new LibraryDatabase(Path.Combine(folder.FullName, "data"));
        var settings = Settings with { Sources = new() { QQ = true } };
        var c = new RecordingCoordinator(() =>
        {
            var session = new Session();
            sessions.Add(session);
            return session;
        }, new RecordingStore(db), settings);
        var qq = id with { Source = CallSource.QQ, RootProcessId = 77 };
        var weixinCall = Connected(id) with { Details = new(1, 42, false, "同名") };
        var qqCall = Connected(qq) with { Details = new(2, 77, false, "同名") };
        await c.ObserveAsync([weixinCall, qqCall]);
        long first = c.Snapshot.Sessions.Single(s => s.Id == id).Request;
        await c.AnswerAsync(qq, first, true);
        Assert.IsEmpty(sessions);
        await c.AnswerAsync(id, first, true);
        Assert.AreEqual(42, sessions.Single().Pid);
        await Accept(c);
        Assert.AreEqual(77, sessions[1].Pid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.ConfigureAsync(Settings));
        await c.StopAsync(qq);
        await c.ObserveAsync([weixinCall]);
        Assert.AreEqual(1, sessions[1].Stops);
        Assert.AreEqual(0, sessions[0].Stops);
        Assert.AreEqual(RecordingState.Recording, c.Snapshot.Sessions.Single().State);
        await c.ShutdownAsync();
        var files = db.Query().ToDictionary(f => f.Source!);
        Assert.AreNotEqual(files["微信"].RecordingId, files["QQ"].RecordingId);
        Assert.AreNotEqual(files["微信"].Path, files["QQ"].Path);
        Assert.IsTrue(files.Values.All(f => f.Contact == "同名" && File.Exists(f.Path)));
    }

    [TestMethod]
    public async Task IgnoreIsSourceScopedAndLosingPeerIdentityRequiresConsent()
    {
        var rule = new IgnoreRule(CallSource.QQ, "12345678", "小林");
        var enabled = Settings with { Sources = new() { QQ = true, Rules = [rule] } };
        var c = Create(enabled);
        var qq = id with { Source = CallSource.QQ, RootProcessId = 77 };
        var peer = new CallDetails(7, 77, false, rule.Label, rule.ContactId);
        var known = Connected(qq) with { Details = peer };
        await c.ObserveAsync([known]);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        await c.ObserveAsync([known with { Details = peer with { ContactId = null } }]);
        var request = c.Snapshot.Sessions.Single();
        Assert.AreEqual(RecordingState.AwaitingConfirmation, request.State);
        await c.AnswerAsync(qq, request.Request, false);
        await c.ObserveAsync([known]);
        await c.ObserveAsync([known with { Details = peer with { ContactId = "22334455" } }]);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        await c.RetryAsync(qq);
        var old = c.Snapshot.Sessions.Single().Request;
        await c.ConfigureAsync(Settings);
        await c.ObserveAsync([known]);
        await c.AnswerAsync(qq, old, true);
        Assert.IsEmpty(c.Snapshot.Sessions);
        Assert.IsEmpty(sessions);
        Assert.IsEmpty(folder.GetFiles());
    }

    [TestMethod]
    public async Task ReplacedQqWindowRevokesVideoConsentAndClearsPreviousPeer()
    {
        var c = Create(Settings with { Sources = new() { QQ = true } });
        var qq = id with { Source = CallSource.QQ };
        await c.ObserveAsync([Connected(qq) with { Details = new(7, 42, true, "小林", "12345678") }]);
        var first = c.Snapshot.Sessions.Single();
        await c.ObserveAsync([Connected(qq) with { Details = new(8, 42, false, null) }]);
        var second = c.Snapshot.Sessions.Single();
        Assert.AreNotEqual(first.Request, second.Request);
        Assert.IsNull(second.Details!.Contact);
        await c.AnswerAsync(qq, first.Request, true, true);
        Assert.AreEqual(RecordingState.AwaitingConfirmation, c.Snapshot.Sessions.Single().State);
        await c.AnswerAsync(qq, second.Request, true, true);
        Assert.AreEqual(RecordingState.Failed, c.Snapshot.Sessions.Single().State);
        Assert.IsEmpty(folder.GetFiles());
    }

    [TestMethod]
    public async Task VerifiedWeixinAudioReplacementKeepsCaptureAndCanResumeOnTheNewWindow()
    {
        var c = Create();
        var machine = new CallStateMachine();
        var ready = new CallObservation(42, id.RootStartedUtc, 7, true, true, true, true, false, false, true) { WindowPid = 51 };
        Task Feed(int ms, CallObservation signal) => c.ObserveAsync([machine.Status(machine.Observe(signal, TimeSpan.FromMilliseconds(ms)), signal,
            signal.DurationReady ? new(signal.CallWindow, signal.WindowPid, false, "小林", "wxid_example") : null)]);
        await Feed(0, ready);
        await Feed(500, ready);
        await Accept(c);
        var first = c.Snapshot.Sessions.Single();
        await Feed(1000, ready with { WindowExists = false, HasDurationControl = false, DurationReady = false });
        await Feed(2999, ready with { CallWindow = 8, WindowPid = 52 });
        var moved = c.Snapshot.Sessions.Single();
        Assert.AreEqual(first.Path, moved.Path);
        Assert.AreEqual(first.Started, moved.Started);
        Assert.AreEqual(52, moved.Details!.WindowPid);
        Assert.AreEqual(0, sessions.Single().Stops);
        await c.TogglePauseAsync(moved);
        await Feed(3500, ready with { CallWindow = 9, WindowPid = 53 });
        var paused = c.Snapshot.Sessions.Single();
        Assert.AreEqual(RecordingState.Paused, paused.State);
        Assert.AreEqual(53, paused.Details!.WindowPid);
        await c.TogglePauseAsync(paused);
        Assert.AreEqual(RecordingState.Recording, c.Snapshot.Sessions.Single().State);
        await c.ShutdownAsync();
        Assert.HasCount(1, folder.GetFiles("*.wav"));
        Assert.IsTrue(sessions.All(s => s.Pid == 42 && s.Stops == 1));
    }

    [TestMethod]
    [DataRow(null, "小林", true)]
    [DataRow("wxid_other", "小林", true)]
    [DataRow("wxid_example", "同名以外", true)]
    [DataRow("wxid_example", "小林", false)]
    public async Task UnverifiedWeixinReplacementNeverInheritsConsent(string? account, string name, bool ready)
    {
        var c = Create();
        var first = Connected(id) with { Details = new(7, 42, false, "小林", "wxid_example") };
        await c.ObserveAsync([first]);
        await Accept(c);
        await c.ObserveAsync([first with { CanConfirm = ready, Details = new(8, 42, false, name, account) }]);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        Assert.AreEqual(1, sessions.Single().Stops);
    }

    [TestMethod]
    public async Task VideoNeverFollowsReplacementEvenForTheSameAccount()
    {
        var video = new Session();
        var c = new RecordingCoordinator(null, store, Settings, folder.FullName, (_, _) => video);
        var first = Connected(id) with { Details = new(7, 42, true, "小林", "wxid_example") };
        await c.ObserveAsync([first]);
        await c.AnswerAsync(id, c.Snapshot.Sessions.Single().Request, true, true);
        await c.ObserveAsync([first with { Details = first.Details! with { Window = 8 } }]);
        Assert.AreEqual(1, video.Stops);
        Assert.IsFalse(c.Snapshot.Sessions.Single().Busy);
    }

    [TestMethod]
    public async Task ActiveCaptureEndsOnPeerChangeAndNeverFollowsTheNewAccount()
    {
        var qq = id with { Source = CallSource.QQ };
        var c = Create(Settings with { Sources = new() { QQ = true } });
        await c.ObserveAsync([Connected(qq) with { Details = new(7, 42, false, "同名", "12345678") }]);
        await Accept(c);
        await c.ObserveAsync([Connected(qq) with { Details = new(7, 42, false, "同名", "87654321") }]);
        Assert.AreEqual(1, sessions.Single().Stops);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
    }

    [TestMethod]
    public async Task SimultaneousCallsRequireSeparateConsent()
    {
        var c = Create();
        var other = id with { RootProcessId = 99 };
        await c.ObserveAsync([Connected(id), Connected(other)]);
        var requests = c.Snapshot.Sessions;
        await c.AnswerAsync(id, requests[1].Request, true);
        Assert.IsEmpty(sessions);
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => c.AnswerAsync(other, requests[1].Request, true)));
        Assert.AreEqual(99, sessions.Single().Pid);
        await c.ShutdownAsync();
        await c.AnswerAsync(id, requests[0].Request, true);
        Assert.AreEqual(1, sessions.Single().Stops);
    }

    [TestMethod]
    public async Task OnlyConfirmedTreeStartsAndGraceEndsOnce()
    {
        var c = Create();
        var machine = new CallStateMachine();
        var root = new ProcessRoot(42, DateTime.UnixEpoch);
        var other = new CallStatus(new(53, DateTime.UnixEpoch), CallPhase.Pending, null);
        int ticks = 0;
        Task Feed(CallObservation sample) => c.ObserveAsync([other, new(root, machine.Observe(sample, TimeSpan.FromMilliseconds(500 * ticks++)), machine.ActiveCall)]);
        var dial = new CallObservation(42, root.StartedUtc, 3, true, true, false, false, false, false, true);
        var ready = dial with { HasDurationControl = true, DurationReady = true };
        var chat = dial with { WindowExists = false };
        await Feed(chat); await Feed(dial); await Feed(chat); await Feed(ready);
        Assert.IsEmpty(sessions);
        await Feed(ready); await Feed(ready with { CallWindow = 4 });
        await Accept(c);
        await Feed(dial with { IsHidden = true }); await Feed(dial with { IsMinimized = true });
        await Feed(chat with { ReadSucceeded = false }); await Feed(ready);
        Assert.AreEqual(42, sessions.Single().Pid);
        Assert.AreEqual(0, sessions[0].Stops);
        for (int i = 0; i < 6; i++) await Feed(chat);
        Assert.AreEqual(1, sessions.Single().Stops);
        await Feed(ready); await Feed(ready);
        await Accept(c);
        await Feed(chat with { RootExists = false });
        Assert.HasCount(2, sessions);
        Assert.AreEqual(1, sessions[1].Stops);
        Assert.IsTrue(sessions.All(s => s.Disposed));
    }

    [TestMethod]
    public async Task ConcurrentSamplingSuppressionToggleAndReusedPid()
    {
        var c = Create();
        var status = Connected(id);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => c.ObserveAsync([status, status]))));
        await Accept(c);
        await c.StopAsync(id); await c.ObserveAsync([status]);
        Assert.AreEqual(1, sessions.Single().Stops);
        Assert.AreEqual(RecordingState.Suppressed, c.Snapshot.Sessions.Single().State);
        await c.RetryAsync(id); await c.RetryAsync(id);
        await Accept(c);
        Assert.HasCount(2, sessions);
        await c.ConfigureAsync(Settings with { AutoRecordEnabled = false });
        await c.ObserveAsync([status]);
        Assert.AreEqual(1, sessions[1].Stops);
        await c.ConfigureAsync(Settings);
        await Accept(c);
        await c.ObserveAsync([Connected(id with { RootStartedUtc = DateTime.UnixEpoch.AddHours(1) })]);
        await Accept(c);
        await c.RetryAsync(id);
        await c.ShutdownAsync(); await c.ShutdownAsync();
        Assert.HasCount(4, sessions.Select(s => s.Path).Distinct().ToArray());
        Assert.IsTrue(sessions.All(s => s.Stops == 1 && s.Disposed));
    }

    [TestMethod]
    public async Task FailedStartAndWriteStayFailedUntilExplicitRetry()
    {
        var c = Create(Settings with { MicrophoneDeviceId = "denied" });
        await c.ObserveAsync([Connected(id)]); await c.ObserveAsync([Connected(id)]);
        await Accept(c);
        Assert.IsTrue(sessions.Single().Disposed);
        Assert.IsEmpty(folder.GetFiles());
        Assert.Contains("麦克风访问被拒绝", c.Snapshot.Sessions.Single().Error!);
        await c.ConfigureAsync(Settings); await c.RetryAsync(id);
        await Accept(c);
        sessions[1].DiskFull = true;
        await c.StopAsync(id); await c.ObserveAsync([Connected(id)]);
        Assert.AreEqual(RecordingState.Failed, c.Snapshot.Sessions.Single().State);
        Assert.AreEqual("中断", store.List(folder.FullName, []).Single().Status);
        await c.RetryAsync(id);
        await Accept(c);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Changed += s => { if (s.Sessions.Single().Error == "设备已移除") signal.TrySetResult(); };
        sessions[2].LoseDevice();
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.HasCount(3, sessions.Select(s => s.Path).Distinct().ToArray());
        Assert.IsTrue(sessions.All(s => s.Disposed));
    }

    [TestMethod]
    public async Task UnwritableDirectoryNeverFallsBackAndCorruptWavIsKept()
    {
        var file = Path.Combine(folder.FullName, "broken.wav");
        File.WriteAllText(file, "damaged");
        var c = Create(Settings with { OutputDirectory = file });
        await c.ObserveAsync([Connected(id)]);
        await Accept(c);
        Assert.AreEqual(RecordingState.Failed, c.Snapshot.Sessions.Single().State);
        Assert.IsEmpty(sessions);
        await c.ConfigureAsync(Settings); await c.RetryAsync(id); await Accept(c); await c.StopAsync(id);
        var rows = store.List(folder.FullName, []);
        Assert.AreEqual("不可读取", rows.Single(r => !r.Playable).Status);
        Assert.AreEqual("damaged", File.ReadAllText(file));
        Assert.MatchesRegex(@"^\d{8}_未知联系人\.wav$", rows.Single(r => r.Playable).Name);
    }

    [TestMethod]
    public void LibraryDurationAndSizeDoNotWrapAtDayOrGigabyteBoundaries()
    {
        Assert.AreEqual("25:02:03", RecordingFile.FormatDuration(new TimeSpan(1, 1, 2, 3)));
        Assert.AreEqual($"{2d:F2} GB", RecordingFile.FormatSize(2L << 30));
    }

    [TestMethod]
    public async Task UnrelatedEditsCannotOverrideWindowsHelloAndFailedSavesKeepLiveState()
    {
        string path = Path.Combine(folder.FullName, "settings.json");
        var stale = Settings;
        var recorder = Create(stale);
        await recorder.SetHelloAsync(true, path);
        await recorder.ConfigureAsync(stale with { English = true }, path);
        Assert.IsTrue(recorder.Snapshot.Settings.RequireHello);
        Assert.IsTrue(AppSettings.Load(path, out _).RequireHello);
        using (File.OpenRead(path))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recorder.SetHelloAsync(false, path));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recorder.ConfigureAsync(stale, path));
        }
        Assert.IsTrue(recorder.Snapshot.Settings.RequireHello);
        Assert.IsTrue(recorder.Snapshot.Settings.English);
        var previouslyLocked = recorder.Snapshot.Settings;
        await recorder.SetHelloAsync(false, path);
        await recorder.ConfigureAsync(previouslyLocked, path);
        Assert.IsFalse(recorder.Snapshot.Settings.RequireHello);
        Assert.IsFalse(AppSettings.Load(path, out _).RequireHello);
    }

    [TestMethod]
    public void SettingsAreReplacedOnlyAfterEditing()
    {
        var path = Path.Combine(folder.FullName, "settings.json");
        Assert.IsTrue(AppSettings.Load(path, out var warning).AutoRecordEnabled);
        Assert.IsNull(warning);
        File.WriteAllText(path, "{");
        Assert.AreEqual(new AppSettings(), AppSettings.Load(path, out warning));
        Assert.IsNotNull(warning);
        Assert.AreEqual("{", File.ReadAllText(path));
        var settings = Settings with { AutoRecordEnabled = false, MicrophoneDeviceId = "mic" };
        settings.Save(path);
        Assert.AreEqual(settings, AppSettings.Load(path, out warning));
        Assert.IsNull(warning);
        Assert.HasCount(1, folder.GetFiles());
    }
}
