using System.Windows.Automation;

namespace CallJot.Detection;

internal sealed class ConferenceWindow(CallSource source)
{
    internal bool Candidate(string cls, string title) => cls == "Chrome_WidgetWin_1" && source switch
    {
        CallSource.Discord => title is "Discord Popout" or "Discord Call" or "Discord 通话",
        CallSource.Teams => title is "Microsoft Teams Meeting" or "Microsoft Teams 会议" or "Meeting | Microsoft Teams",
        _ => false
    };
    private bool timer, exit, microphone, video, videoOff, inactive;
    private static readonly string[] StateLabels = ["Join now", "Join call", "Connecting", "Ringing", "Call ended", "Meeting ended", "Decline", "正在连接", "已结束", "立即加入", "接听", "拒绝"];
    internal void Observe(string id, string name, bool text)
    {
        if (StateLabels.Contains(name)) { inactive = true; return; }
        bool discord = source == CallSource.Discord;
        if (text)
        {
            if (discord ? id is "call-duration" or "voice-call-duration" : id is "meeting-time" or "call-timer")
                timer |= QqCallControls.IsElapsed(name);
            return;
        }
        exit |= discord ? name is "Disconnect" or "断开连接" : name is "Leave" or "离开" or "Hang up" or "挂断";
        microphone |= name is "Mute" or "Unmute" or "静音" or "取消静音" or "解除静音";
        video |= discord ? name is "Turn Off Camera" or "关闭摄像头" : name is "Turn camera off" or "关闭摄像头";
        videoOff |= name is "Turn On Camera" or "Turn camera on" or "开启摄像头";
    }
    internal WindowEvidence Read(string cls)
    {
        bool ready = !inactive && timer && exit && microphone;
        return new(true, ready, ready, cls, ready && video && !videoOff, Evidence: inactive ? QqEvidence.Inactive : QqEvidence.None);
    }
    internal WindowEvidence? Inspect(AutomationElement window, string cls, int pid, bool visible)
    {
        if (!Candidate(cls, window.Current.Name)) return null;
        if (!visible) return new(true, false, false, cls);
        var condition = new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false), new PropertyCondition(AutomationElement.IsEnabledProperty, true),
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "call-duration"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "voice-call-duration"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "meeting-time"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "call-timer"),
                new OrCondition(StateLabels.Select(label => (Condition)new PropertyCondition(AutomationElement.NameProperty, label)).ToArray())));
        foreach (AutomationElement element in window.FindAll(TreeScope.Descendants, condition))
        {
            var current = element.Current;
            Observe(current.AutomationId, current.Name, current.ControlType == ControlType.Text);
        }
        return Read(cls);
    }
}
