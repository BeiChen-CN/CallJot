using CallJot.Detection;

namespace CallJot.Tests;

// Synthetic observations exercise the decision rules, not a particular QQ NT release.
[TestClass]
public class QqAdapterTests
{
    private const string Electron = "Chrome_WidgetWin_1";

    [TestMethod]
    [DataRow("QQ")]
    [DataRow("小林 - QQ")]
    [DataRow("QQ语音通话记录")]
    [DataRow("QQ 群视频通话")]
    [DataRow("QQ多人通话")]
    [DataRow("QQ视频通话 - 小林")]
    public void ChatAndGroupTitlesDoNotQualifyForInspection(string title) =>
        Assert.IsFalse(QqAdapter.IsCallWindow(Electron, title));

    [TestMethod]
    [DataRow("语音通话")]
    [DataRow("视频通话")]
    [DataRow("音视频通话")]
    [DataRow("QQ语音通话")]
    [DataRow("QQ 视频通话")]
    public void RequiresBothClassAndExactCallTitle(string title)
    {
        Assert.IsTrue(QqAdapter.IsCallWindow(Electron, title));
        Assert.IsFalse(QqAdapter.IsCallWindow("ChatWindow", title));
    }

    [TestMethod]
    public void MatchesObservedQqNt9938VoiceCallControls()
    {
        Assert.IsTrue(QqAdapter.IsCallWindow(Electron, "语音通话"));
        var controls = new QqCallControls();
        controls.AddAction("关闭麦克风");
        controls.AddAction("开启视频");
        controls.AddAction("屏幕共享");
        controls.AddAction("退出通话");
        controls.AddText("", "02:08");
        var evidence = controls.Evidence(Electron)!;
        Assert.IsTrue(evidence.Ready);
        Assert.IsTrue(evidence.HasTimer);
        Assert.IsFalse(evidence.Video);
        Assert.AreEqual(QqEvidence.Voice, evidence.Evidence);
    }

    [TestMethod]
    public void MatchesObservedQqNt9938VideoCallControls()
    {
        Assert.IsTrue(QqAdapter.IsCallWindow(Electron, "视频通话"));
        var controls = new QqCallControls();
        controls.AddAction("开启麦克风");
        controls.AddAction("关闭视频");
        controls.AddAction("屏幕共享");
        controls.AddAction("切换至宫格模式");
        controls.AddAction("退出通话");
        controls.AddText("", "00:56");
        var evidence = controls.Evidence(Electron)!;
        Assert.IsTrue(evidence.Ready);
        Assert.IsTrue(evidence.HasTimer);
        Assert.IsTrue(evidence.Video);
        Assert.AreEqual(QqEvidence.Video, evidence.Evidence);
    }

    [TestMethod]
    [DataRow("00:01", true)]
    [DataRow("59:59", true)]
    [DataRow("01:00:00", true)]
    [DataRow("00:00", false)]
    [DataRow("00:00:00", false)]
    [DataRow("00:60", false)]
    [DataRow("01:60:10", false)]
    [DataRow("1:01", false)]
    [DataRow("０１:２０", false)]
    [DataRow("03-04", false)]
    [DataRow("未接来电 00:04", false)]
    [DataRow("00:12:34:56", false)]
    public void RequiresAnElapsedDuration(string timer, bool accepted) =>
        Assert.AreEqual(accepted, QqCallControls.IsElapsed(timer));

    [TestMethod]
    public void DisabledAndUnrelatedControlsCannotCompleteTheEvidence()
    {
        var controls = new QqCallControls();
        controls.AddText("call-duration", "00:32", enabled: false);
        controls.AddText("message-time", "11:24");
        controls.AddAction("挂断");
        controls.AddAction("静音");
        Assert.IsFalse(controls.Evidence(Electron)!.Ready);
        controls.AddText("", "00:32");
        Assert.IsTrue(controls.Evidence(Electron)!.Ready);

        controls = new();
        controls.AddText("", "11:24");
        controls.AddAction("结束通话");
        Assert.IsFalse(controls.Evidence(Electron)!.Ready);
        controls = new();
        controls.AddText("call-duration", "00:32");
        controls.AddAction("挂断", enabled: false);
        Assert.IsFalse(controls.Evidence(Electron)!.Ready);
    }

    private static QqCallControls Connected()
    {
        var controls = new QqCallControls();
        controls.AddText("call-duration", "00:15");
        controls.AddAction("挂断");
        return controls;
    }

    [TestMethod]
    [DataRow("接听", "")]
    [DataRow("拒绝", "")]
    [DataRow("取消呼叫", "等待对方接听…")]
    [DataRow("", "正在呼叫...")]
    [DataRow("", "已取消")]
    [DataRow("", "对方已拒绝")]
    [DataRow("", "未接来电")]
    [DataRow("回拨", "无人接听")]
    [DataRow("", "通话已结束")]
    public void RingingAndEndedScreensOverrideStaleCallControls(string action, string status)
    {
        var controls = Connected();
        controls.AddAction("关闭摄像头");
        controls.AddText("call-peer-name", "小林");
        controls.AddText("call-peer-uin", "12345678");
        controls.AddAction(action);
        controls.AddText("call-status", status);
        var result = controls.Evidence(Electron)!;
        Assert.IsFalse(result.HasTimer);
        Assert.IsFalse(result.Ready);
        Assert.IsFalse(result.Video);
        Assert.IsNull(result.Contact);
        Assert.IsNull(result.ContactId);
    }

    [TestMethod]
    public void GroupIndicatorsExcludeEvenACallWithTimerAndHangUp()
    {
        var controls = Connected();
        controls.AddAction("查看成员");
        Assert.IsNull(controls.Evidence(Electron));
        controls = Connected();
        controls.AddText("", "群语音通话");
        Assert.IsNull(controls.Evidence(Electron));
    }

    [TestMethod]
    public void OnlyAnActiveVideoActionEnablesVideo()
    {
        var controls = Connected();
        controls.AddText("call-peer-name", "关闭摄像头");
        controls.AddAction("视频通话");
        controls.AddAction("打开摄像头");
        controls.AddAction("关闭摄像头", enabled: false);
        Assert.IsFalse(controls.Evidence(Electron)!.Video);
        controls.AddAction("切换为语音通话");
        Assert.IsTrue(controls.Evidence(Electron)!.Video);
        controls.AddAction("切换到视频通话");
        Assert.IsFalse(controls.Evidence(Electron)!.Video);
    }

    [TestMethod]
    public void OnlyExplicitPeerFieldsCanIdentifyTheCaller()
    {
        var controls = Connected();
        controls.AddText("display-name", "小林");
        controls.AddText("self-uin", "12345678");
        controls.AddText("call-peer-name", "12345678");
        controls.AddText("call-peer-name", "小林\n消息");
        Assert.IsNull(controls.Evidence(Electron)!.Contact);
        controls.AddText("call-peer-name", " 小林 ");
        controls.AddText("call-peer-name", "小林");
        Assert.AreEqual("小林", controls.Evidence(Electron)!.Contact);
        Assert.IsNull(controls.Evidence(Electron)!.ContactId);
        controls.AddText("call-peer-uin", "22334455");
        Assert.AreEqual("22334455", controls.Evidence(Electron)!.ContactId);
        controls.AddText("call-peer-name", "小陈");
        Assert.IsNull(controls.Evidence(Electron)!.Contact);
        Assert.IsNull(controls.Evidence(Electron)!.ContactId);
    }

    [TestMethod]
    [DataRow("87654321")]
    [DataRow("01234567")]
    [DataRow("1234")]
    [DataRow("12345678 小林")]
    [DataRow("１２３４５６７８")]
    public void ConflictingOrMalformedPeerIdsLeaveReminderIdentityUnknown(string other)
    {
        var controls = Connected();
        controls.AddText("call-peer-uin", "12345678");
        controls.AddText("call-peer-uin", other);
        controls.AddText("call-peer-uin", "12345678");
        Assert.IsNull(controls.Evidence(Electron)!.ContactId);
    }
}
