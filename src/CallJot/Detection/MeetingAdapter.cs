using System.Windows.Automation;

namespace CallJot.Detection;

internal sealed class MeetingAdapter(CallSource source) : ICallAdapter
{
    public CallSource Source => source;
    internal static bool Candidate(CallSource source, string cls, string title) => source switch
    {
        CallSource.TencentMeeting => cls.StartsWith("Qt", StringComparison.Ordinal) && cls.EndsWith("QWindowIcon", StringComparison.Ordinal) &&
            title is "腾讯会议" or "腾讯会议 - 会议中",
        CallSource.Feishu => cls == "Chrome_WidgetWin_1" && title is "飞书会议" or "飞书视频会议" or "飞书语音通话" or "飞书视频通话",
        _ => false
    };

    public WindowEvidence? Inspect(AutomationElement window, int pid, bool visible)
    {
        var cls = window.Current.ClassName;
        var title = window.Current.Name;
        if (!Candidate(source, cls, title)) return null;
        if (!visible) return new(true, false, false, cls);
        var signals = new MeetingSignals(source == CallSource.Feishu && title.EndsWith("通话", StringComparison.Ordinal));
        var condition = new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)));
        foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, condition))
        {
            var current = element.Current;
            if (current.IsEnabled) signals.Add(current.ControlType == ControlType.Text, current.AutomationId, current.Name);
        }
        return signals.Read(cls);
    }

    public CallDetails ReadDetails(AutomationElement window, CallObservation observed, WindowEvidence evidence) =>
        new(observed.CallWindow, observed.WindowPid, evidence.Video, null);
}

internal sealed class MeetingSignals(bool direct)
{
    private bool elapsed, mic, hangup, leave, camera, ended, preview;
    internal void Add(bool text, string id, string name)
    {
        name = name.Trim();
        if (text)
        {
            ended |= name is "会议已结束" or "已离开会议" or "通话已结束" or "对方已挂断";
            preview |= name is "等待主持人入会" or "正在加入会议" or "正在呼叫" or "等待对方接听";
            if (id is "meeting-duration" or "meeting-timer" or "call-duration" or "call-timer") elapsed |= QqCallControls.IsElapsed(name);
            return;
        }
        mic |= name is "静音" or "解除静音" or "取消静音" or "开启麦克风" or "关闭麦克风";
        hangup |= name is "挂断" or "结束通话";
        leave |= name is "离开会议" or "退出会议" or "结束会议";
        camera |= name is "关闭摄像头" or "停止视频" or "切换为语音通话";
        preview |= name is "加入会议" or "进入会议" or "接听" or "拒绝";
    }

    internal WindowEvidence Read(string cls)
    {
        bool ambiguous = preview || hangup && leave || (direct ? leave : hangup);
        bool ready = !ambiguous && !ended && elapsed && mic && (direct ? hangup : leave);
        return new(true, ready, ready, cls, ready && camera, Evidence: ended || ambiguous ? QqEvidence.Inactive : QqEvidence.None);
    }
}
