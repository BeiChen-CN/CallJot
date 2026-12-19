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
        CallSource.DingTalk => DingTalkWindow.Candidate(cls, title),
        CallSource.Discord or CallSource.Teams => new ConferenceWindow(source).Candidate(cls, title),
        _ => false
    };

    public WindowEvidence? Inspect(AutomationElement window, int pid, bool visible)
    {
        var cls = window.Current.ClassName;
        if (source == CallSource.DingTalk) return DingTalkWindow.Inspect(window, cls, pid, visible);
        if (source is CallSource.Discord or CallSource.Teams) return new ConferenceWindow(source).Inspect(window, cls, pid, visible);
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
            signals.Add(current.ControlType == ControlType.Text, current.AutomationId, current.Name, current.IsEnabled);
        }
        return signals.Read(cls);
    }

    public CallDetails ReadDetails(AutomationElement window, CallObservation observed, WindowEvidence evidence) =>
        new(observed.CallWindow, observed.WindowPid, evidence.Video, null);
}

internal sealed class MeetingSignals(bool direct)
{
    private static readonly string[] Microphone = ["静音", "解除静音", "取消静音", "开启麦克风", "关闭麦克风"];
    private static readonly string[] HangUp = ["挂断", "结束通话"];
    private static readonly string[] Leave = ["离开会议", "退出会议", "结束会议"];
    private static readonly string[] Camera = ["关闭摄像头", "停止视频", "切换为语音通话"];
    private static readonly string[] Pending = ["加入会议", "进入会议", "接听", "拒绝"];
    private static readonly string[] Inactive = ["会议已结束", "已离开会议", "通话已结束", "对方已挂断",
        "等待主持人入会", "正在加入会议", "正在呼叫", "等待对方接听"];
    private static readonly string[] CameraOff = ["开启摄像头", "打开摄像头", "开启视频", "切换为视频通话", "切换到视频通话"];
    private static readonly string[] DingTalkPending = [.. Pending, "拒接", "取消呼叫", "重新拨打", "重新入会", "立即入会"];
    internal static readonly string[] DingTalkActions = [.. DingTalkPending, .. Microphone, .. HangUp, .. Leave, .. Camera, .. CameraOff,
        "打开麦克风", "切换到语音通话"];
    internal static readonly string[] DingTalkStatus = [.. Inactive, "会议结束", "已退出会议", "通话结束", "已挂断", "对方已拒绝", "无人接听",
        "已取消", "等待入会", "等待会议开始", "入会前预览", "会议预览", "入会预览", "来电", "呼叫中", "等待接听", "连接中", "共享工具栏", "共享工具条",
        "正在呼叫…", "正在呼叫...", "等待对方接听…", "等待对方接听...", "正在加入会议…", "正在加入会议..."];

    private bool elapsed, mic, hangup, leave, camera, cameraOff, inactive;

    internal void AddDingTalk(bool text, string id, string name, bool enabled)
    {
        if (text)
        {
            inactive |= DingTalkStatus.Contains(name);
            if (enabled && (direct ? id is "call-duration" or "call-timer" : id is "meeting-duration" or "meeting-timer"))
                elapsed |= QqCallControls.IsElapsed(name.AsSpan().Trim());
            return;
        }
        inactive |= DingTalkPending.Contains(name);
        if (!enabled) return;
        cameraOff |= CameraOff.Contains(name);
        mic |= name == "打开麦克风";
        camera |= name == "切换到语音通话";
        AddAction(name);
    }

    internal void Add(bool text, string id, string name, bool enabled = true)
    {
        name = name.Trim();
        if (text)
        {
            inactive |= Inactive.Contains(name) || name is "共享工具栏" or "共享工具条" or "入会前预览" or "会议预览";
            if (enabled && (direct ? id is "call-duration" or "call-timer" : id is "meeting-duration" or "meeting-timer"))
                elapsed |= QqCallControls.IsElapsed(name);
            return;
        }
        inactive |= Pending.Contains(name) || name is "拒接" or "取消呼叫" or "重新入会" or "立即入会";
        if (!enabled) return;
        cameraOff |= CameraOff.Contains(name);
        AddAction(name);
    }

    private void AddAction(string name)
    {
        mic |= Microphone.Contains(name);
        hangup |= HangUp.Contains(name);
        leave |= Leave.Contains(name);
        camera |= Camera.Contains(name);
    }

    internal WindowEvidence Read(string cls)
    {
        bool blocked = inactive || (direct ? leave : hangup);
        bool ready = !blocked && elapsed && mic && (direct ? hangup : leave);
        return new(true, ready, ready, cls, ready && camera && !cameraOff, Evidence: blocked ? QqEvidence.Inactive : QqEvidence.None);
    }
}
