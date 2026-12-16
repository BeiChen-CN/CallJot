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
    public void ConflictingDirectAndMeetingActionsRejectCapture()
    {
        var s = new MeetingSignals(true);
        s.Add(true, "call-duration", "00:08");
        foreach (var button in new[] { "静音", "挂断", "离开会议" }) s.Add(false, "", button);
        Assert.IsFalse(s.Read("window").Ready);
    }
}
