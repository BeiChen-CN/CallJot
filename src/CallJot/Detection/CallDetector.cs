using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using CallJot.Settings;

namespace CallJot.Detection;

internal readonly record struct RootSample(CallStatus Status, CallObservation Observation, string? WindowClass)
{
    internal int Confirmations { get; init; } = Observation.DurationReady ? 1 : 0;
    internal bool Video { get; private init; }

    internal static RootSample Redacted(CallStatus status, CallObservation observation, string? windowClass, int confirmations) =>
        new(status.Details == null ? status : status with { Details = null }, observation, windowClass)
        {
            Confirmations = confirmations,
            Video = status.CanConfirm && status.ActiveCall != null && status.Details?.IsVideo == true
        };

    internal Plugins.CallSignal Signal => new(Status.Root.Source.Label(),
        Observation.WindowExists && !Observation.IsHidden && !Observation.IsMinimized,
        Observation.ReadSucceeded, Observation.DurationReady, Status.CanConfirm && Status.ActiveCall != null, Video);

    internal string Describe(Plugins.ICallSignalAdapter adapter) => !Observation.WindowExists && Observation.ReadSucceeded
        ? $"{Status.Root.Source.Label()} · 未发现通话窗口" : adapter.Describe(Signal);
}
internal sealed record DetectorSample(DateTimeOffset Time, List<RootSample> Roots, bool EnumerationFailed, string SourceNames = "微信");

internal sealed class CallDetector
{
    internal const string TrayClass = "mmui::VOIPTrayWindow", WindowClass = "mmui::VOIPWindow",
        DurationClassName = "mmui::VOIPDurationTextView";
    private readonly Dictionary<ProcessRoot, (CallStateMachine Machine, ICallAdapter Adapter)> trackers = [];
    private volatile SourceSettings sources = new();
    internal SourceSettings Sources { get => sources; set => sources = value; }
    private readonly Stopwatch clock = Stopwatch.StartNew();
    internal DetectionRules Rules { get; } = DetectionRules.Load();
    internal event Action<DetectorSample>? Sampled;

    internal Task RunAsync(Func<CallStatus[], Task> publish, CancellationToken token)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var start = clock.Elapsed;
                    CallStatus[] states;
                    var listener = Sampled;
                    var evidence = listener == null ? null : new List<RootSample>(trackers.Count);
                    bool failed = false;
                    var enabled = sources;
                    try { states = Sample(enabled, evidence); }
                    catch (Exception ex) when (IsAccessError(ex))
                    {
                        failed = true;
                        evidence?.Clear();
                        states = Unavailable(evidence);
                    }
                    listener?.Invoke(new(DateTimeOffset.Now, evidence!, failed || evidence!.Count == 0 && states[0].Phase == CallPhase.DetectionUnavailable, enabled.Labels));
                    publish(states).GetAwaiter().GetResult();
                    var wait = TimeSpan.FromMilliseconds(500) - (clock.Elapsed - start);
                    if (wait > TimeSpan.Zero) token.WaitHandle.WaitOne(wait);
                }
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "CallJot UI Automation" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        return completion.Task;
    }

    private CallStatus Observe((CallStateMachine Machine, ICallAdapter Adapter) tracker,
        CallObservation o, List<RootSample>? evidence, WindowEvidence? probe, AutomationElement? window = null)
    {
        var machine = tracker.Machine;
        o = o with { Source = tracker.Adapter.Source };
        var prior = machine.ActiveCall;
        var phase = machine.Observe(o, clock.Elapsed);
        CallDetails? details = null;
        if (prior != machine.ActiveCall && tracker.Adapter is WeixinAdapter weixin) weixin.Reset();
        if (machine.ActiveCall != null && probe != null && window != null && o.DurationReady && !o.IsMinimized && !o.IsHidden)
            details = tracker.Adapter.ReadDetails(window, o, probe);
        if (details != null && (!IsWindowVisible(o.CallWindow) || IsIconic(o.CallWindow) ||
            GetWindowThreadProcessId(o.CallWindow, out int pid) == 0 || pid != o.WindowPid)) details = null;
        var status = machine.Status(phase, o, details);
        // Diagnostic samples must never contain a contact, even when subscribed mid-call.
        evidence?.Add(RootSample.Redacted(status, o, probe?.ClassName, machine.Confirmations));
        return status;
    }

    private CallStatus[] Unavailable(List<RootSample>? evidence)
    {
        if (trackers.Count == 0) return [new(default, CallPhase.DetectionUnavailable, null, CanConfirm: false)];
        var states = new CallStatus[trackers.Count];
        int i = 0;
        foreach (var (root, tracker) in trackers)
            states[i++] = Observe(tracker, Missing(root, 0, false), evidence, null);
        return states;
    }

    private CallStatus[] Sample(SourceSettings enabled, List<RootSample>? evidence)
    {
        var windows = WindowsByRoot(enabled, out var processRoots, out var inaccessible);
        foreach (var old in trackers.Keys.Where(k => !windows.ContainsKey(k) && inaccessible?.Contains(k.Id) != true).ToArray())
        {
            trackers[old].Machine.Observe(Missing(old, 0, false) with { RootExists = false }, clock.Elapsed);
            trackers.Remove(old);
        }
        var result = new List<CallStatus>(windows.Count);
        if (inaccessible != null)
            foreach (var (root, tracker) in trackers)
                if (inaccessible.Contains(root.Id)) result.Add(Observe(tracker, Missing(root, 0, false), evidence, null));
        if (windows.Count == 0 && result.Count == 0)
            return [new(default, inaccessible == null ? CallPhase.SourceUnavailable : CallPhase.DetectionUnavailable, null, CanConfirm: false)];
        foreach (var (root, handles) in windows)
        {
            if (!trackers.TryGetValue(root, out var tracker))
                trackers[root] = tracker = (new(root.Source == CallSource.Weixin ? Rules : DetectionRules.BuiltIn), CreateAdapter(root.Source, Rules));
            var observation = Inspect(tracker.Adapter, root, handles, processRoots, tracker.Machine.TrackedWindow, out var probe, out var window);
            result.Add(Observe(tracker, observation, evidence, probe, window));
        }
        return result.ToArray();
    }

    private static ICallAdapter CreateAdapter(CallSource source, DetectionRules rules) => source switch
    {
        CallSource.Weixin => new WeixinAdapter(rules),
        CallSource.QQ => new QqAdapter(),
        CallSource.TencentMeeting or CallSource.Feishu or CallSource.DingTalk or CallSource.Discord or CallSource.Teams => new MeetingAdapter(source),
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    // Recheck exactly the requested window before each segment, including after a pause.
    internal static void VerifyTarget(CallIdentity id, CallDetails expected, bool video, DetectionRules rules)
    {
        var enabled = new SourceSettings { Weixin = id.Source == CallSource.Weixin, QQ = id.Source == CallSource.QQ,
            TencentMeeting = id.Source == CallSource.TencentMeeting, Feishu = id.Source == CallSource.Feishu,
            DingTalk = id.Source == CallSource.DingTalk, Discord = id.Source == CallSource.Discord, Teams = id.Source == CallSource.Teams };
        var root = new ProcessRoot(id.RootProcessId, id.RootStartedUtc, id.Source);
        var windows = WindowsByRoot(enabled, out var owners, out _);
        if (windows.TryGetValue(root, out var handles) && handles.Contains(expected.Window))
        {
            var adapter = CreateAdapter(id.Source, rules);
            var observation = Inspect(adapter, root, adapter is MeetingAdapter ? handles : [expected.Window], owners, expected.Window, out var probe, out var window);
            if (window != null && probe != null && observation.CallWindow == expected.Window && observation.WindowPid == expected.WindowPid)
            {
                var live = adapter.ReadDetails(window, observation, probe);
                if ((!video || live.IsVideo) && live.ContactId == expected.ContactId && live.Contact == expected.Contact) return;
            }
        }
        throw new IOException($"{id.Source.Label()}通话窗口或联系人已变化，请重新确认");
    }

    private static CallObservation Missing(ProcessRoot root, nint hwnd, bool success) =>
        new(root.Id, root.StartedUtc, hwnd, true, false, false, false, false, false, success);

    internal static bool IsAccessError(Exception e) => e is ElementNotAvailableException or COMException or
        InvalidOperationException or Win32Exception or UnauthorizedAccessException or ArgumentException or TimeoutException;

    private static CallObservation Inspect(ICallAdapter adapter, ProcessRoot root, List<nint> handles, Dictionary<int, ProcessRoot> processRoots, nint tracked,
        out WindowEvidence? probe, out AutomationElement? readyWindow)
    {
        probe = null;
        readyWindow = null;
        CallObservation? best = null;
        int rank = 0;
        bool failed = false;
        foreach (var hwnd in handles)
        {
            bool hidden = !IsWindowVisible(hwnd), minimized = IsIconic(hwnd);
            try
            {
                var window = AutomationElement.FromHandle(hwnd);
                if (GetWindowThreadProcessId(hwnd, out int pid) == 0 || !processRoots.TryGetValue(pid, out var owner) || owner != root || window.Current.ProcessId != pid) continue;
                var match = adapter.Inspect(window, pid, !hidden && !minimized);
                if (match == null)
                {
                    if (rank < 4 && hwnd == tracked && root.Source != CallSource.Weixin && !hidden && !minimized)
                    {
                        // The same Electron HWND can revert to a non-call page after hang-up.
                        best = Missing(root, hwnd, true) with { WindowExists = true, WindowPid = pid, QqEvidence = QqEvidence.OtherPage };
                        rank = 4;
                        probe = null;
                    }
                    continue;
                }
                bool ready = match.Ready && match.HasTimer && match.CallWindow;
                int score = ready && !hidden && !minimized ? 6 : match.HasTimer ? 5 :
                    hwnd == tracked ? 4 : hidden || minimized ? 1 : match.CallWindow ? 3 : 2;
                if (adapter is MeetingAdapter && score == 6 && rank == 6)
                {
                    probe = null;
                    readyWindow = null;
                    return Missing(root, tracked, false) with { QqEvidence = QqEvidence.OtherPage };
                }
                if (score > rank)
                {
                    best = new(root.Id, root.StartedUtc, hwnd, true, true, match.HasTimer, ready, minimized, hidden, true)
                        { WindowPid = pid, QqEvidence = match.Evidence };
                    probe = match;
                    if (ready && !hidden && !minimized) readyWindow = window;
                    rank = score;
                }
            }
            catch (Exception e) when (IsAccessError(e)) { failed |= hwnd == tracked || !hidden; }
        }
        if (best != null && (tracked == 0 || best.HasDurationControl || best.CallWindow == tracked)) return best;
        if (tracked != 0 && IsWindow(tracked) && handles.Contains(tracked))
        {
            probe = null;
            return Missing(root, tracked, false) with { WindowExists = true, IsHidden = !IsWindowVisible(tracked), IsMinimized = IsIconic(tracked) };
        }
        if (best is { IsHidden: false, IsMinimized: false, ReadSucceeded: true }) return best;
        probe = null;
        return Missing(root, tracked, !failed);
    }

    internal static Dictionary<ProcessRoot, List<nint>> WindowsByRoot(SourceSettings options) => WindowsByRoot(options, out _, out _);

    private static Dictionary<ProcessRoot, List<nint>> WindowsByRoot(SourceSettings options,
        out Dictionary<int, ProcessRoot> processRoots, out HashSet<int>? inaccessible)
    {
        inaccessible = null;
        if (!options.AnyEnabled)
        {
            processRoots = [];
            return [];
        }
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var item = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref item)) throw new Win32Exception();
        var parents = new Dictionary<int, int>();
        var apps = new Dictionary<int, ProcessRoot>();
        do
        {
            parents[item.Pid] = item.Parent;
            if (options.MatchImage(item.Image) is not { } source) continue;
            try
            {
                using var process = Process.GetProcessById(item.Pid);
                apps[item.Pid] = new(item.Pid, process.StartTime.ToUniversalTime(), source);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { /* Exited during snapshot. */ }
            catch (Win32Exception) { (inaccessible ??= []).Add(item.Pid); }
        } while (Process32NextW(snapshot, ref item));
        if (Marshal.GetLastWin32Error() != 18) throw new Win32Exception();
        var roots = processRoots = new Dictionary<int, ProcessRoot>();
        var windows = new Dictionary<ProcessRoot, List<nint>>();
        foreach (var (pid, owner) in apps)
        {
            var root = owner;
            var seen = new HashSet<int> { pid };
            for (int p = pid; parents.TryGetValue(p, out p) && seen.Add(p);)
                if (apps.TryGetValue(p, out var parent) && parent.Source == owner.Source && parent.StartedUtc <= root.StartedUtc) root = parent;
            roots[pid] = root;
            if (!windows.ContainsKey(root)) windows[root] = [];
        }
        if (roots.Count != 0 && !EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out int pid);
            if (roots.TryGetValue(pid, out var root)) windows[root].Add(hwnd);
            return true;
        }, 0)) throw new Win32Exception();
        return windows;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage;
        public int Pid;
        public nuint Heap;
        public uint Module, Threads;
        public int Parent, Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Image;
    }
    private delegate bool EnumCallback(nint hwnd, nint data);
    [DllImport("kernel32", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, int pid);
    [DllImport("kernel32", SetLastError = true, ExactSpelling = true)] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32", SetLastError = true, ExactSpelling = true)] private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("user32", SetLastError = true)] private static extern bool EnumWindows(EnumCallback callback, nint data);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
}
