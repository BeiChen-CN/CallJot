using System.Windows.Automation;

namespace CallJot.Detection;

internal enum QqEvidence { None, Inactive, NoHangUp, NoTimer, Voice, Video, OtherPage }

internal sealed class QqAdapter(QqRules? rules = null) : ICallAdapter
{
    public CallSource Source => CallSource.QQ;
    private readonly QqRules rules = rules ?? QqRules.Load();
    private QqRules.Profile ActiveProfile => rules.Select(QqRules.RunningVersion());

    internal static bool IsCallWindow(string className, string title) => IsCallWindow(className, title, QqRules.DefaultProfile);

    internal static bool IsCallWindow(string className, string title, QqRules.Profile profile) =>
        profile.WindowClasses.Contains(className, StringComparer.Ordinal) &&
        profile.CallTitles.Contains(title.Trim(), StringComparer.Ordinal);

    private static PropertyCondition Field(string id) => new(AutomationElement.AutomationIdProperty, id);
    private static readonly Condition VisibleControls = new AndCondition(
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new OrCondition(Field(""), Field("call-duration"), Field("call-timer"), Field("call-status"),
                    Field("call-peer-name"), Field("call-peer-uin")))));
    private static readonly Condition DocumentWake = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);
    private static readonly CacheRequest Fields = CreateCache();

    private static CacheRequest CreateCache()
    {
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        return cache;
    }

    public WindowEvidence? Inspect(AutomationElement window, int pid, bool visible)
    {
        var profile = ActiveProfile;
        var cls = window.Current.ClassName;
        if (!IsCallWindow(cls, window.Current.Name, profile)) return null;
        if (!visible) return new(true, false, false, cls);

        var controls = new QqCallControls(profile);
        var owned = new AndCondition(VisibleControls, new PropertyCondition(AutomationElement.ProcessIdProperty, pid));
        using var cache = Fields.Activate();
        var elements = window.FindAll(TreeScope.Descendants, owned);
        if (elements.Count == 0)
        {
            // Electron/Chromium lazily activates its accessibility tree on first read.
            _ = window.FindFirst(TreeScope.Descendants, DocumentWake);
            elements = window.FindAll(TreeScope.Descendants, owned);
        }
        bool sawAvatar = false;
        foreach (AutomationElement element in elements)
        {
            var item = element.Cached;
            if (item.ControlType == ControlType.Text) controls.AddText(item.AutomationId, item.Name, item.IsEnabled);
            else controls.AddAction(item.Name, item.IsEnabled, item.ClassName);
        }
        if (controls.Contact == null && profile.AvatarContainerClasses.Length > 0)
        {
            var avatarCond = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
            foreach (AutomationElement grp in window.FindAll(TreeScope.Descendants, avatarCond))
            {
                if (!profile.AvatarContainerClasses.Any(c => grp.Cached.ClassName.Contains(c, StringComparison.Ordinal))) continue;
                sawAvatar = true;
                var next = TreeWalker.ControlViewWalker.GetNextSibling(grp);
                if (next?.Current.ControlType == ControlType.Text && !next.Current.IsOffscreen)
                    controls.AddSuggestedContact(next.Current.Name);
                break;
            }
            if (!sawAvatar) controls.ClearSuggested();
        }
        return controls.Evidence(cls);
    }

    public CallDetails ReadDetails(AutomationElement window, CallObservation observed, WindowEvidence evidence) =>
        new(observed.CallWindow, observed.WindowPid, evidence.Video, evidence.Contact, evidence.ContactId, evidence.Confidence);
}

// One visible window, one sample. No contact or video state survives a window replacement.
internal struct QqCallControls
{
    private readonly QqRules.Profile? profile;
    private QqRules.Profile Rules => profile ?? QqRules.DefaultProfile;
    private bool hangUp, microphone, elapsed, anonymousTime, inactive, group, video, switchToVideo;
    private string? contact, uin, suggested;
    private bool ambiguous, suggestedAmbiguous;

    internal QqCallControls(QqRules.Profile? profile = null) : this() => this.profile = profile;
    internal readonly string? Contact => ambiguous ? null : contact;

    internal void ClearSuggested() => suggested = null;

    internal void AddSuggestedContact(string name)
    {
        var text = name.Trim();
        if (text.Length is 0 or > 48 || name.Any(char.IsControl) ||
            text.All(c => char.IsDigit(c) || c is ':' or '：' or '-' or ' ' or '+') ||
            IsElapsed(text) ||
            Rules.CallTitles.Contains(text, StringComparer.Ordinal) ||
            Rules.HangUpActions.Contains(text, StringComparer.Ordinal) ||
            Rules.MicrophoneActions.Contains(text, StringComparer.Ordinal) ||
            Rules.VideoActions.Contains(text, StringComparer.Ordinal) ||
            Rules.SwitchToVideoActions.Contains(text, StringComparer.Ordinal) ||
            Rules.GroupTexts.Contains(text, StringComparer.Ordinal) ||
            Rules.InactiveTexts.Contains(text, StringComparer.Ordinal) ||
            text is "QQ" or "通话中" or "屏幕共享" or "宫格模式") return;
        if (suggested == null) suggested = text;
        else if (suggested != text) suggestedAmbiguous = true;
    }

    internal readonly WindowEvidence? Evidence(string className)
    {
        if (group) return null;
        // A bare mm:ss can also be a clock. Require an independent in-call control for anonymous text.
        if (inactive || !hangUp || !(elapsed || (anonymousTime && microphone)))
            return new(true, false, false, className, Evidence: inactive ? QqEvidence.Inactive :
                !hangUp ? QqEvidence.NoHangUp : QqEvidence.NoTimer);
        bool activeVideo = video && !switchToVideo;
        string? verifiedContact = ambiguous ? null : contact;
        string? verifiedUin = ambiguous ? null : uin;
        if (verifiedContact != null && verifiedUin != null)
            return new(true, true, true, className, activeVideo, verifiedContact, verifiedUin,
                activeVideo ? QqEvidence.Video : QqEvidence.Voice, ContactConfidence.Verified);
        if (verifiedContact != null)
            return new(true, true, true, className, activeVideo, verifiedContact, null,
                activeVideo ? QqEvidence.Video : QqEvidence.Voice, ContactConfidence.Suggested);
        string? hint = suggestedAmbiguous ? null : suggested;
        return new(true, true, true, className, activeVideo, hint, null,
            activeVideo ? QqEvidence.Video : QqEvidence.Voice,
            hint != null ? ContactConfidence.Suggested : ContactConfidence.Unknown);
    }

    internal void AddAction(string name, bool enabled = true, string? className = null)
    {
        var label = name.Trim();
        group |= Rules.GroupActions.Contains(label, StringComparer.Ordinal);
        inactive |= Rules.InactiveActions.Contains(label, StringComparer.Ordinal);
        if (!enabled) return;
        bool classHangUp = className != null && Rules.HangUpClasses.Any(c => className.Contains(c, StringComparison.Ordinal));
        hangUp |= classHangUp || Rules.HangUpActions.Contains(label, StringComparer.Ordinal);
        microphone |= Rules.MicrophoneActions.Contains(label, StringComparer.Ordinal);
        video |= Rules.VideoActions.Contains(label, StringComparer.Ordinal);
        switchToVideo |= Rules.SwitchToVideoActions.Contains(label, StringComparer.Ordinal);
    }

    internal void AddText(string id, string name, bool enabled = true)
    {
        var text = name.Trim();
        if (id is "call-peer-name" or "call-peer-uin")
        {
            if (!enabled) return;
            if (id == "call-peer-uin")
            {
                // Only an explicit peer account field can supply an identity for reminder policy.
                if (!CallSource.QQ.ValidAccount(text) || (uin != null && uin != text)) ambiguous = true;
                else uin = text;
            }
            else if (text.Length is > 0 and <= 64 && !name.Any(char.IsControl) &&
                !text.All(c => char.IsDigit(c) || c is ':' or '：' or '-' or ' ' or '+') &&
                text is not ("QQ" or "通话中" or "语音通话" or "视频通话") && !text.StartsWith("QQ号", StringComparison.Ordinal))
            {
                if (contact != null && contact != text) ambiguous = true;
                else contact = text;
            }
            return;
        }

        group |= Rules.GroupTexts.Contains(text, StringComparer.Ordinal);
        inactive |= Rules.InactiveTexts.Contains(text.AsSpan().TrimEnd(".…").ToString(), StringComparer.Ordinal);
        if (!enabled) return;
        if (id is "call-duration" or "call-timer") elapsed |= IsElapsed(text);
        else if (id.Length == 0) anonymousTime |= IsElapsed(text);
    }

    internal static bool IsElapsed(ReadOnlySpan<char> value)
    {
        // Reject static pre-connect 00:00, partial matches, non-ASCII digits and invalid mm/ss.
        if (value.Length is not (5 or 8)) return false;
        var nonzero = false;
        for (int i = 0; i < value.Length; i++)
        {
            if (i % 3 == 2)
            {
                if (value[i] != ':') return false;
                continue;
            }
            if (!char.IsAsciiDigit(value[i])) return false;
            nonzero |= value[i] != '0';
        }
        return nonzero && value[^5] <= '5' && value[^2] <= '5';
    }
}
