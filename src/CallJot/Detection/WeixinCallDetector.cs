using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

namespace CallJot.Detection;

internal readonly record struct RootSample(CallStatus Status, CallObservation Observation, string? WindowClass)
{
    internal int Confirmations { get; init; } = Observation.DurationReady ? 1 : 0;
}
internal sealed record DetectorSample(DateTimeOffset Time, List<RootSample> Roots, bool EnumerationFailed);

internal sealed class WeixinCallDetector
{
    internal const string TrayClass = "mmui::VOIPTrayWindow", WindowClass = "mmui::VOIPWindow",
        DurationClassName = "mmui::VOIPDurationTextView";
    private readonly Dictionary<ProcessRoot, (CallStateMachine Machine, CallDetailsReader Reader)> trackers = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();
    internal DetectionRules Rules { get; } = DetectionRules.Load();
    private readonly Condition duration;

    internal WeixinCallDetector()
    {
        var classes = Rules.DurationClasses;
        static Condition Match(string name) => new PropertyCondition(AutomationElement.ClassNameProperty, name);
        duration = classes.Count == 1 ? Match(classes[0]) : new OrCondition(classes.Select(Match).ToArray());
    }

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
                    try { states = Sample(evidence); }
                    catch (Exception ex) when (IsAccessError(ex))
                    {
                        failed = true;
                        evidence?.Clear();
                        states = Unavailable(evidence);
                    }
                    listener?.Invoke(new(DateTimeOffset.Now, evidence!, failed));
                    publish(states).GetAwaiter().GetResult();
                    var wait = TimeSpan.FromMilliseconds(500) - (clock.Elapsed - start);
                    if (wait > TimeSpan.Zero) token.WaitHandle.WaitOne(wait);
                }
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Weixin UI Automation" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        return completion.Task;
    }

    private CallStatus Observe((CallStateMachine Machine, CallDetailsReader Reader) tracker,
        CallObservation o, List<RootSample>? evidence, string? windowClass, AutomationElement? window = null)
    {
        var machine = tracker.Machine;
        var now = clock.Elapsed;
        var phase = machine.Observe(o, now);
        var details = tracker.Reader.Read(machine.ActiveCall, o, window, now);
        if (details != null && (!IsWindowVisible(o.CallWindow) || IsIconic(o.CallWindow) ||
            GetWindowThreadProcessId(o.CallWindow, out int pid) == 0 || pid != o.WindowPid)) details = null;
        var status = machine.Status(phase, o, details);
        // Diagnostic samples must never contain a contact, even when subscribed mid-call.
        evidence?.Add(new(details == null ? status : status with { Details = null }, o, windowClass)
            { Confirmations = machine.Confirmations });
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

    private CallStatus[] Sample(List<RootSample>? evidence)
    {
        var windows = WindowsByRoot(out var processRoots);
        foreach (var old in trackers.Keys.Where(k => !windows.ContainsKey(k)).ToArray())
        {
            trackers[old].Machine.Observe(Missing(old, 0, false) with { RootExists = false }, clock.Elapsed);
            trackers.Remove(old);
        }
        if (windows.Count == 0) return [new(default, CallPhase.WeixinUnavailable, null, CanConfirm: false)];
        var result = new List<CallStatus>();
        foreach (var (root, handles) in windows)
        {
            if (!trackers.TryGetValue(root, out var tracker)) trackers[root] = tracker = (new(Rules), new(Rules));
            var observation = Inspect(root, handles, processRoots, tracker.Machine.TrackedWindow, out var windowClass, out var window);
            result.Add(Observe(tracker, observation, evidence, windowClass, window));
        }
        return result.ToArray();
    }

    private static CallObservation Missing(ProcessRoot root, nint hwnd, bool success) =>
        new(root.Id, root.StartedUtc, hwnd, true, false, false, false, false, false, success);

    internal static bool IsAccessError(Exception e) => e is ElementNotAvailableException or COMException or
        InvalidOperationException or Win32Exception or UnauthorizedAccessException or ArgumentException or TimeoutException;

    private CallObservation Inspect(ProcessRoot root, List<nint> handles, Dictionary<int, ProcessRoot> processRoots, nint tracked,
        out string? windowClass, out AutomationElement? readyWindow)
    {
        windowClass = null;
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
                var cls = window.Current.ClassName;
                bool callWindow = Rules.IsCallWindow(cls);
                if (!callWindow && !Rules.IsTray(cls)) continue;
                var timer = callWindow ? window.FindFirst(TreeScope.Descendants, duration) : null;
                int pid = 0;
                bool ready = timer != null && timer.Current.IsEnabled && !timer.Current.IsOffscreen &&
                    GetWindowThreadProcessId(hwnd, out pid) != 0 && processRoots.TryGetValue(pid, out var owner) &&
                    owner == root && window.Current.ProcessId == pid && timer.Current.ProcessId == pid;
                int score = ready && !hidden && !minimized ? 6 : timer != null ? 5 :
                    hwnd == tracked ? 4 : hidden || minimized ? 1 : callWindow ? 3 : 2;
                if (score > rank)
                {
                    best = new(root.Id, root.StartedUtc, hwnd, true, true, timer != null, ready, minimized, hidden, true)
                        { WindowPid = pid };
                    windowClass = cls;
                    if (ready && !hidden && !minimized) readyWindow = window;
                    rank = score;
                }
            }
            catch (Exception e) when (IsAccessError(e)) { failed |= hwnd == tracked || !hidden; }
        }
        if (best != null && (tracked == 0 || best.HasDurationControl || best.CallWindow == tracked)) return best;
        if (tracked != 0 && IsWindow(tracked) && handles.Contains(tracked))
        {
            windowClass = null;
            return Missing(root, tracked, false) with { WindowExists = true, IsHidden = !IsWindowVisible(tracked), IsMinimized = IsIconic(tracked) };
        }
        if (best is { IsHidden: false, IsMinimized: false, ReadSucceeded: true }) return best;
        windowClass = null;
        return Missing(root, tracked, !failed);
    }

    internal static Dictionary<ProcessRoot, List<nint>> WindowsByRoot() => WindowsByRoot(out _);

    private static Dictionary<ProcessRoot, List<nint>> WindowsByRoot(out Dictionary<int, ProcessRoot> processRoots)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var item = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref item)) throw new Win32Exception();
        var parents = new Dictionary<int, int>();
        var weixin = new Dictionary<int, DateTime>();
        do
        {
            parents[item.Pid] = item.Parent;
            if (!string.Equals(item.Image, "Weixin.exe", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var process = Process.GetProcessById(item.Pid);
                weixin[item.Pid] = process.StartTime.ToUniversalTime();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { /* Exited during snapshot. */ }
        } while (Process32NextW(snapshot, ref item));
        if (Marshal.GetLastWin32Error() != 18) throw new Win32Exception();
        var roots = processRoots = new Dictionary<int, ProcessRoot>();
        var windows = new Dictionary<ProcessRoot, List<nint>>();
        foreach (var (pid, started) in weixin)
        {
            var root = new ProcessRoot(pid, started);
            var seen = new HashSet<int> { pid };
            for (int p = pid; parents.TryGetValue(p, out p) && seen.Add(p);)
                if (weixin.TryGetValue(p, out var time) && time <= root.StartedUtc) root = new(p, time);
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
