using System.Windows.Automation;

namespace CallJot.Detection;

// Experimental selectors. Only inspect an exact call title in a DingTalk.exe process.
internal static class DingTalkWindow
{
    private static readonly string[] Calls = ["钉钉语音通话", "钉钉视频通话"];
    private static readonly string[] Meetings = ["钉钉会议", "钉钉语音会议", "钉钉视频会议"];

    private static bool WindowClass(string cls) => cls is "Chrome_WidgetWin_1" or "StandardFrame_DingTalk";
    internal static bool Candidate(string cls, string title) => WindowClass(cls) && (Calls.Contains(title) || Meetings.Contains(title));

    // Match names in UIA, so participant labels, chat text and personalized titles never enter the sample.
    private static class Fields
    {
        private static Condition Names(string[] names) => new OrCondition(Array.ConvertAll(names,
            name => (Condition)new PropertyCondition(AutomationElement.NameProperty, name)));
        private static Condition Id(string id) => new PropertyCondition(AutomationElement.AutomationIdProperty, id);
        internal static readonly Condition Titles = Names([.. Calls, .. Meetings]);
        private static readonly Condition Text = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
        private static readonly Condition Actions = new AndCondition(
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox)),
            Names(MeetingSignals.DingTalkActions));
        private static readonly Condition Labels = new AndCondition(Text, new OrCondition(Names(MeetingSignals.DingTalkStatus),
            Id("call-duration"), Id("call-timer"), Id("meeting-duration"), Id("meeting-timer")));
        internal static readonly Condition Visible = new AndCondition(new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new OrCondition(Actions, Labels));
        internal static readonly CacheRequest Cache = CreateCache();

        private static CacheRequest CreateCache()
        {
            var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.AutomationIdProperty);
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.IsEnabledProperty);
            return cache;
        }
    }

    internal static WindowEvidence? Inspect(AutomationElement window, string cls, int pid, bool visible)
    {
        if (!WindowClass(cls)) return null;
        using var cache = Fields.Cache.Activate();
        var candidate = window.FindFirst(TreeScope.Element, Fields.Titles);
        if (candidate == null) return null;
        var title = candidate.Cached.Name;
        if (!Candidate(cls, title)) return null;
        if (!visible || window.Current.IsOffscreen) return new(true, false, false, cls);
        bool direct = Calls.Contains(title);
        var signals = new MeetingSignals(direct);
        var owned = new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, pid), Fields.Visible);
        foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, owned))
        {
            var item = element.Cached;
            signals.AddDingTalk(item.ControlType == ControlType.Text, item.AutomationId, item.Name, item.IsEnabled);
        }
        return signals.Read(cls);
    }
}
