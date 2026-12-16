using System.Text.Json;
using CallJot.Detection;
using CallJot.Diagnostics;
using CallJot.Settings;

namespace CallJot.Tests;

[TestClass]
public class DingTalkTests
{
    private const string WindowClass = "Chrome_WidgetWin_1";

    [TestMethod]
    public void OnlyAnOptedInExactProcessCanMatchAlongsideOtherApps()
    {
        var existing = JsonSerializer.Deserialize<SourceSettings>("""{"Feishu":true}""")!;
        Assert.IsNull(existing.MatchImage("DingTalk.exe"));
        var enabled = existing with { DingTalk = true };
        Assert.AreNotEqual(existing, enabled);
        var restored = JsonSerializer.Deserialize<SourceSettings>(JsonSerializer.Serialize(enabled))!;
        Assert.AreEqual(enabled, restored);
        Assert.AreEqual("微信、飞书、钉钉", restored.Labels);
        Assert.AreEqual(CallSource.DingTalk, restored.MatchImage("DINGTALK.EXE"));
        Assert.AreEqual(CallSource.Feishu, restored.MatchImage("Feishu.exe"));
        Assert.AreEqual(CallSource.Weixin, restored.MatchImage("Weixin.exe"));
        Assert.IsNull(restored.MatchImage("DingTalkHelper.exe"));
        Assert.IsNull(restored.MatchImage("OtherDingTalk.exe"));
        Assert.IsNull(restored.MatchImage("QQ.exe"));
        Assert.IsTrue(ContactProfile.Valid([new() { Source = "钉钉", Name = "手工标签" }]));
        Assert.IsFalse(new IgnoreRule(CallSource.DingTalk, "123456", "手工标签").IsValid);
    }

    [TestMethod]
    public void WindowMustBeAStandaloneDingTalkCallOrMeeting()
    {
        Assert.IsTrue(MeetingAdapter.Candidate(CallSource.DingTalk, WindowClass, "钉钉语音通话"));
        Assert.IsTrue(MeetingAdapter.Candidate(CallSource.DingTalk, WindowClass, "钉钉视频通话"));
        Assert.IsTrue(MeetingAdapter.Candidate(CallSource.DingTalk, "StandardFrame_DingTalk", "钉钉会议"));
        foreach (var title in new[] { "钉钉", "会议", "钉钉会议预览", "钉钉会议 - 示例", "钉钉共享屏幕", "共享工具栏", "飞书视频会议" })
            Assert.IsFalse(MeetingAdapter.Candidate(CallSource.DingTalk, WindowClass, title), title);
        Assert.IsFalse(MeetingAdapter.Candidate(CallSource.DingTalk, "ChatWindow", "钉钉会议"));
        Assert.IsFalse(MeetingAdapter.Candidate(CallSource.Feishu, WindowClass, "钉钉会议"));
    }

    [TestMethod]
    [DataRow(true, "call-timer", "meeting-timer", "挂断", "离开会议")]
    [DataRow(false, "meeting-duration", "call-duration", "退出会议", "结束通话")]
    public void RequiresSeparateEnabledTimerMicrophoneAndMatchingExit(bool direct, string timer, string wrongTimer, string exit, string wrongExit)
    {
        var s = new MeetingSignals(direct);
        s.AddDingTalk(true, timer, "00:09", false);
        s.AddDingTalk(true, wrongTimer, "00:09", true);
        s.AddDingTalk(true, "", "12:30", true);
        s.AddDingTalk(true, timer, "00:00", true);
        s.AddDingTalk(true, timer, "00:60", true);
        s.AddDingTalk(false, "", "静音", false);
        s.AddDingTalk(false, "", exit, false);
        s.AddDingTalk(true, "", "解除静音", true);
        s.AddDingTalk(true, "", exit, true);
        s.AddDingTalk(false, "", "解除静音", true);
        s.AddDingTalk(false, "", exit, true);
        Assert.IsFalse(s.Read(WindowClass).Ready);
        s.AddDingTalk(true, timer, "00:09", true);
        Assert.IsTrue(s.Read(WindowClass).Ready);
        s.AddDingTalk(false, "", wrongExit, true);
        Assert.IsFalse(s.Read(WindowClass).Ready);

        var partial = new MeetingSignals(direct);
        partial.AddDingTalk(true, timer, "01:20:30", true);
        partial.AddDingTalk(false, "", "停止共享", true);
        partial.AddDingTalk(false, "", "静音", false);
        partial.AddDingTalk(false, "", exit, true);
        Assert.IsFalse(partial.Read(WindowClass).Ready);
        var noExit = new MeetingSignals(direct);
        noExit.AddDingTalk(true, timer, "00:09", true);
        noExit.AddDingTalk(false, "", "开启麦克风", true);
        noExit.AddDingTalk(false, "", exit, false);
        Assert.IsFalse(noExit.Read(WindowClass).Ready);
    }

    private static MeetingSignals Active(bool direct)
    {
        var s = new MeetingSignals(direct);
        s.AddDingTalk(true, direct ? "call-duration" : "meeting-timer", "01:20", true);
        s.AddDingTalk(false, "", "关闭麦克风", true);
        s.AddDingTalk(false, "", direct ? "挂断" : "离开会议", true);
        return s;
    }

    [TestMethod]
    [DataRow(true, false, "接听")]
    [DataRow(true, true, "等待对方接听…")]
    [DataRow(false, false, "加入会议")]
    [DataRow(false, true, "入会前预览")]
    [DataRow(false, true, "共享工具栏")]
    [DataRow(false, true, "等待主持人入会")]
    public void IncomingPreviewAndToolbarVetoStaleControls(bool direct, bool text, string label)
    {
        var s = Active(direct);
        s.AddDingTalk(false, "", "关闭摄像头", true);
        s.AddDingTalk(text, "", label, true);
        var evidence = s.Read(WindowClass);
        Assert.IsFalse(evidence.Ready);
        Assert.IsFalse(evidence.Video);
        Assert.AreEqual(QqEvidence.Inactive, evidence.Evidence);
    }

    [TestMethod]
    public void SharingKeepsAnAudioMeetingAndOnlyActiveVideoEnablesCapture()
    {
        var s = Active(false);
        s.AddDingTalk(true, "call-peer-name", "示例昵称", true);
        s.AddDingTalk(true, "call-peer-uin", "12345678", true);
        s.AddDingTalk(false, "", "停止共享", true);
        s.AddDingTalk(false, "", "停止视频", false);
        var audio = s.Read(WindowClass);
        Assert.IsTrue(audio.Ready);
        Assert.IsFalse(audio.Video);
        Assert.IsNull(audio.Contact);
        Assert.IsNull(audio.ContactId);
        s.AddDingTalk(false, "", "关闭摄像头", true);
        Assert.IsTrue(s.Read(WindowClass).Video);
        s.AddDingTalk(false, "", "开启摄像头", true);
        Assert.IsTrue(s.Read(WindowClass).Ready);
        Assert.IsFalse(s.Read(WindowClass).Video);
    }

    [TestMethod]
    [DataRow(true, "对方已挂断")]
    [DataRow(false, "会议已结束")]
    public void MinimizePreservesOnlyAnExistingCallAndExplicitEndDoesNotAffectOtherApps(bool direct, string end)
    {
        var ding = new CallStateMachine();
        var other = new CallStateMachine();
        var s = Active(direct);
        var probe = s.Read(WindowClass);
        var live = new CallObservation(17, DateTime.UnixEpoch, 51, true, true, probe.HasTimer, probe.Ready, false, false, true)
            { Source = CallSource.DingTalk, WindowPid = 18 };
        var minimized = live with { IsMinimized = true, HasDurationControl = false, DurationReady = false };
        var feishu = live with { RootProcessId = 27, WindowPid = 28, CallWindow = 61, Source = CallSource.Feishu };
        Assert.AreEqual(CallPhase.DetectionUnavailable, ding.Observe(minimized, TimeSpan.Zero));
        Assert.AreEqual(CallPhase.Pending, ding.Observe(live, TimeSpan.FromMilliseconds(500)));
        other.Observe(feishu, TimeSpan.FromMilliseconds(500));
        Assert.AreEqual(CallPhase.Connected, ding.Observe(live, TimeSpan.FromSeconds(1)));
        other.Observe(feishu, TimeSpan.FromSeconds(1));
        var original = ding.ActiveCall!;
        Assert.AreEqual(CallSource.DingTalk, original.Source);
        Assert.AreEqual(CallPhase.Connected, ding.Observe(minimized, TimeSpan.FromSeconds(2)));
        Assert.IsFalse(ding.Status(CallPhase.Connected, minimized, new(51, 18, false, null)).CanConfirm);
        Assert.AreEqual(CallPhase.Connected, ding.Observe(live, TimeSpan.FromSeconds(6)));
        Assert.AreEqual(original, ding.ActiveCall);
        s.AddDingTalk(true, "", end, false);
        var ended = s.Read(WindowClass);
        var after = live with { HasDurationControl = ended.HasTimer, DurationReady = ended.Ready, QqEvidence = ended.Evidence };
        var phase = ding.Observe(after, TimeSpan.FromSeconds(7));
        Assert.IsNull(ding.ActiveCall);
        var otherPhase = other.Observe(feishu, TimeSpan.FromSeconds(7));
        var report = new DiagnosticReport();
        report.Record(new(DateTimeOffset.UnixEpoch, [new(ding.Status(phase, after, null), after, WindowClass),
            new(other.Status(otherPhase, feishu, null), feishu, WindowClass)], false, "飞书、钉钉"));
        StringAssert.Contains(report.Summary, "1 路已接通");
        StringAssert.Contains(report.Advice, "钉钉");
        StringAssert.Contains(report.Format(null), "钉钉试验规则");
    }
}
