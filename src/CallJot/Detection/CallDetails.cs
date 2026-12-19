using System.Windows.Automation;

namespace CallJot.Detection;

internal enum ContactConfidence { Unknown, Suggested, Verified }

internal sealed record CallDetails(nint Window, int WindowPid, bool IsVideo, string? Contact, string? ContactId = null,
    ContactConfidence Confidence = ContactConfidence.Unknown)
{
    internal bool IsVerified => Confidence == ContactConfidence.Verified && !string.IsNullOrEmpty(ContactId);
    internal bool IsSuggested => Confidence == ContactConfidence.Suggested && !string.IsNullOrEmpty(Contact) && string.IsNullOrEmpty(ContactId);
    public override string ToString() => $"HWND=0x{Window:X} PID={WindowPid} IsVideo={IsVideo} Confidence={Confidence}";
}

internal sealed class CallDetailsReader(DetectionRules rules)
{
    private static readonly PropertyCondition Visible = new(AutomationElement.IsOffscreenProperty, false);
    private static readonly CacheRequest Structure = CreateCache();
    private CallDetails? last;
    private TimeSpan nextRead;
    internal void Reset() => last = null;

    private static CacheRequest CreateCache()
    {
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        return cache;
    }

    // The element is the winning visible VOIPWindow with a ready timer, never a tray or chat window.
    internal CallDetails Read(CallObservation observation, AutomationElement window, TimeSpan now)
    {
        var hwnd = observation.CallWindow;
        var pid = observation.WindowPid;
        if (last?.Window != hwnd || last.WindowPid != pid) last = null;
        if (last != null && now < nextRead) return last;
        nextRead = now + TimeSpan.FromSeconds(2);
        try
        {
            var controls = new CallControls(rules);
            string? account = null;
            bool conflict = false;
            using var cache = Structure.Activate();
            foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, Visible))
            {
                var info = element.Cached;
                if (info.ProcessId != pid) continue;
                controls.AddView(info.ClassName);
                // Names are fetched only for the identified caller field and call actions.
                if (CallControls.IsCallerField(info.AutomationId, rules)) controls.AddCaller(element.Current.Name);
                else if (info.AutomationId is "voip_caller_id" or "voip_caller_wxid")
                {
                    string key = element.Current.Name.Trim();
                    if (!CallSource.Weixin.ValidAccount(key) || account != null && account != key) conflict = true;
                    else account = key;
                }
                else if (!controls.IsVideo && (info.ControlType == ControlType.Button || info.ControlType == ControlType.CheckBox))
                    controls.AddAction(element.Current.Name);
            }
            var verifiedId = conflict || controls.Contact == null ? null : account;
            var confidence = verifiedId != null ? ContactConfidence.Verified
                : controls.Contact != null ? ContactConfidence.Suggested : ContactConfidence.Unknown;
            return last = new(hwnd, pid, controls.IsVideo, controls.Contact, verifiedId, confidence);
        }
        catch (Exception e) when (CallDetector.IsAccessError(e))
        {
            // Optional labels can disappear during a refresh. The timer observation remains valid.
            return last = new(hwnd, pid, false, null);
        }
    }
}

internal struct CallControls(DetectionRules? rules)
{
    private readonly DetectionRules Rules => rules ?? DetectionRules.BuiltIn;
    private string? caller;
    private bool ambiguous;
    internal bool IsVideo { get; private set; }
    internal readonly string? Contact => ambiguous ? null : caller;

    internal static bool IsCallerField(string id, DetectionRules? rules = null) => (rules ?? DetectionRules.BuiltIn).IsCallerField(id);

    internal void AddCaller(string name)
    {
        if (name.Any(char.IsControl)) return;
        name = name.Trim();
        if (name.Length is 0 or > 64 || name.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) ||
            name.All(c => char.IsDigit(c) || c is ':' or '：' or '-' or ' ' or '+') ||
            name is "微信" or "Weixin" or "WeChat" or "微信音视频通话" or "语音通话" or "视频通话" or "通话中") return;
        if (caller == null) caller = name;
        else if (caller != name) ambiguous = true;
    }

    internal void AddView(string className) => IsVideo |= Rules.IsVideoView(className);

    // The shared window title mentions both modes. Only an active video action is evidence.
    internal void AddAction(string label) => IsVideo |= Rules.IsVideoAction(label);
}
