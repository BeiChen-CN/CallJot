using CallJot.Detection;
using CallJot.Settings;

namespace CallJot.Tests;

[TestClass]
public class MeetingAdapterTests
{
    [TestMethod]
    public void MeetingWindowsExcludeChatSharingAndUnrelatedClients()
    {
        Assert.IsTrue(MeetingAdapter.Candidate(CallSource.TencentMeeting, "Qt5152QWindowIcon", "腾讯会议"));
        Assert.IsFalse(MeetingAdapter.Candidate(CallSource.TencentMeeting, "Qt5152QWindowIcon", "正在共享屏幕"));
        Assert.IsTrue(MeetingAdapter.Candidate(CallSource.Feishu, "Chrome_WidgetWin_1", "飞书视频通话"));
        Assert.IsFalse(MeetingAdapter.Candidate(CallSource.Feishu, "Chrome_WidgetWin_1", "飞书"));
        Assert.IsFalse(MeetingAdapter.Candidate(CallSource.QQ, "Chrome_WidgetWin_1", "飞书会议"));
        Assert.IsFalse(new SourceSettings().Enabled(CallSource.Feishu));
        Assert.IsFalse(new SourceSettings().Enabled(CallSource.TencentMeeting));
    }

    [TestMethod]
    [DataRow(true, "挂断", "静音", "通话已结束")]
    [DataRow(false, "离开会议", "解除静音", "已离开会议")]
    [DataRow(false, "结束会议", "关闭麦克风", "会议已结束")]
    public void TimerMicrophoneAndMatchingExitRequired(bool direct, string exit, string mic, string ended)
    {
        var s = new MeetingSignals(direct);
        s.Add(false, "", mic);
        s.Add(false, "", exit);
        s.Add(true, "", "12:35");
        Assert.IsFalse(s.Read("window").Ready);
        s.Add(true, direct ? "call-duration" : "meeting-timer", "00:05");
        Assert.IsTrue(s.Read("window").Ready);
        s.Add(false, "", "共享屏幕");
        Assert.IsFalse(s.Read("window").Video);
        s.Add(false, "", "停止视频");
        Assert.IsTrue(s.Read("window").Video);
        s.Add(true, "", ended);
        Assert.IsFalse(s.Read("window").Ready);
        Assert.AreEqual(QqEvidence.Inactive, s.Read("window").Evidence);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OtherPageTimersAndDisabledControlsCannotConfirmCalls(bool direct)
    {
        var signals = new MeetingSignals(direct);
        signals.Add(false, "", "静音");
        signals.Add(false, "", direct ? "挂断" : "离开会议");
        signals.Add(true, direct ? "meeting-duration" : "call-duration", "00:25");
        Assert.IsFalse(signals.Read("window").Ready);
        signals.Add(true, direct ? "call-timer" : "meeting-timer", "00:25", false);
        Assert.IsFalse(signals.Read("window").Ready);
        signals.Add(true, direct ? "call-timer" : "meeting-timer", "00:26");
        signals.Add(false, "", "停止视频");
        signals.Add(false, "", "开启视频", false);
        Assert.IsTrue(signals.Read("window").Video);
        signals.Add(false, "", "开启视频");
        Assert.IsTrue(signals.Read("window").Ready);
        Assert.IsFalse(signals.Read("window").Video);
    }

    [TestMethod]
    [DataRow(true, "会议已结束")]
    [DataRow(true, "共享工具条")]
    [DataRow(true, "入会前预览")]
    [DataRow(false, "立即入会")]
    [DataRow(false, "重新入会")]
    public void VisibleNegativeSignalsOverrideStaleControlsEvenWhenDisabled(bool text, string value)
    {
        var signals = new MeetingSignals(false);
        signals.Add(false, "", "静音");
        signals.Add(false, "", "离开会议");
        signals.Add(true, "meeting-duration", "00:34");
        signals.Add(text, "", value, false);
        var state = signals.Read("window");
        Assert.IsFalse(state.Ready);
        Assert.AreEqual(QqEvidence.Inactive, state.Evidence);
    }

    [TestMethod]
    public void ConflictingDirectAndMeetingActionsRejectCapture()
    {
        var s = new MeetingSignals(true);
        s.Add(true, "call-duration", "00:08");
        foreach (var button in new[] { "静音", "挂断", "离开会议" }) s.Add(false, "", button);
        Assert.IsFalse(s.Read("window").Ready);
    }
}
