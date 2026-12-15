using System.Windows.Automation;

namespace CallJot.Detection;

internal enum QqEvidence { None, Inactive, NoHangUp, NoTimer, Voice, Video, OtherPage }

internal sealed class QqAdapter : ICallAdapter
{
    public CallSource Source => CallSource.QQ;

    // Conservative candidates pending validation against an authorized QQ NT call.
    // The Electron class alone also identifies the main window and private chats.
    internal static bool IsCallWindow(string className, string title) => className == "Chrome_WidgetWin_1" &&
        title.Trim() is "QQ语音通话" or "QQ 语音通话" or "QQ视频通话" or "QQ 视频通话" or
            "QQ音视频通话" or "QQ 音视频通话" or "QQ通话" or "QQ 通话";

    private static PropertyCondition Field(string id) => new(AutomationElement.AutomationIdProperty, id);
    private static readonly Condition VisibleControls = new AndCondition(
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new OrCondition(Field(""), Field("call-duration"), Field("call-timer"), Field("call-status"),
                    Field("call-peer-name"), Field("call-peer-uin")))));
    private static readonly CacheRequest Fields = CreateCache();

    private static CacheRequest CreateCache()
    {
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        return cache;
    }

    public WindowEvidence? Inspect(AutomationElement window, int pid, bool visible)
    {
        var cls = window.Current.ClassName;
        if (!IsCallWindow(cls, window.Current.Name)) return null;
        if (!visible) return new(true, false, false, cls);

        var controls = new QqCallControls();
        var owned = new AndCondition(VisibleControls, new PropertyCondition(AutomationElement.ProcessIdProperty, pid));
        using var cache = Fields.Activate();
        foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, owned))
        {
            var item = element.Cached;
            if (item.ControlType == ControlType.Text) controls.AddText(item.AutomationId, item.Name, item.IsEnabled);
            else controls.AddAction(item.Name, item.IsEnabled);
        }
        return controls.Evidence(cls);
    }

    public CallDetails ReadDetails(AutomationElement window, CallObservation observed, WindowEvidence evidence) =>
        new(observed.CallWindow, observed.WindowPid, evidence.Video, evidence.Contact, evidence.ContactId);
}

// One visible window, one sample. No contact or video state survives a window replacement.
internal struct QqCallControls
{
    private bool hangUp, microphone, elapsed, anonymousTime, inactive, group, video, switchToVideo;
    private string? contact, uin;
    private bool ambiguous;

    internal readonly WindowEvidence? Evidence(string className)
    {
        if (group) return null;
        // A bare mm:ss can also be a clock. Require an independent in-call control for anonymous text.
        if (inactive || !hangUp || !(elapsed || (anonymousTime && microphone)))
            return new(true, false, false, className, Evidence: inactive ? QqEvidence.Inactive :
                !hangUp ? QqEvidence.NoHangUp : QqEvidence.NoTimer);
        bool activeVideo = video && !switchToVideo;
        return new(true, true, true, className, activeVideo,
            ambiguous ? null : contact, ambiguous ? null : uin, activeVideo ? QqEvidence.Video : QqEvidence.Voice);
    }

    internal void AddAction(string name, bool enabled = true)
    {
        var label = name.Trim();
        group |= label is "成员列表" or "查看成员" or "群成员" or "全员静音";
        inactive |= label is "接听" or "拒绝" or "拒接" or "取消" or "取消呼叫" or "回拨" or "重新拨打";
        if (!enabled) return;
        hangUp |= label is "挂断" or "结束通话";
        microphone |= label is "静音" or "取消静音" or "关闭麦克风" or "开启麦克风" or "打开麦克风";
        video |= label is "关闭摄像头" or "切换到语音通话" or "切换为语音通话" or "切换到语音";
        switchToVideo |= label is "切换到视频通话" or "切换为视频通话" or "切换到视频";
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

        group |= text is "群通话" or "群语音" or "群视频" or "群语音通话" or "群视频通话" or "多人通话";
        inactive |= text.AsSpan().TrimEnd(".…") is "等待对方接听" or "正在呼叫" or "呼叫中" or "连接中" or
            "未接来电" or "未接听" or "无人接听" or "已取消" or "已拒绝" or "对方已拒绝" or "通话已结束" or "通话结束";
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
