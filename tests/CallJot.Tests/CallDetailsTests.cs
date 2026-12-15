using CallJot.Detection;

namespace CallJot.Tests;

[TestClass]
public class CallDetailsTests
{
    [TestMethod]
    public void SharedTitleAndVideoInvitationsAreNotEvidenceOfActiveVideo()
    {
        var controls = new CallControls();
        controls.AddAction("微信音视频通话 ");
        controls.AddAction("Weixin Voice & Video Calls");
        controls.AddAction("切换到视频通话");
        controls.AddAction("开启摄像头");
        controls.AddAction("Switch to Video Call");
        controls.AddAction("视频通话");
        controls.AddCaller("关闭摄像头");
        Assert.IsFalse(controls.IsVideo);
    }

    [TestMethod]
    public void OnlyTheVideoStreamViewIdentifiesVideoWithoutToolbarActions()
    {
        var controls = new CallControls();
        controls.AddView("mmui::VOIPVideoSourceWindow");
        controls.AddView("mmui::VOIPWindow");
        controls.AddView("mmui::P2PVOIPToolBarView");
        Assert.IsFalse(controls.IsVideo);
        controls.AddView("mmui::VOIPVideoStreamView");
        controls.AddView("mmui::VOIPDurationTextView");
        Assert.IsTrue(controls.IsVideo);
    }

    [TestMethod]
    [DataRow("关闭摄像头")]
    [DataRow("切换为语音通话")]
    [DataRow(" Turn off camera ")]
    [DataRow("Switch to Voice Call")]
    public void ActiveVideoActionsSurviveUnrelatedToolbarButtons(string label)
    {
        var controls = new CallControls();
        controls.AddAction(label);
        controls.AddAction("挂断");
        Assert.IsTrue(controls.IsVideo);
    }

    [TestMethod]
    public void OnlyTheSpecificCallerFieldCanIdentifyAContact()
    {
        Assert.IsTrue(CallControls.IsCallerField("voip_caller_name"));
        Assert.IsTrue(CallControls.IsCallerField("voip_caller_view.voip_caller_name"));
        Assert.IsFalse(CallControls.IsCallerField("voip_caller_tips"));
        Assert.IsFalse(CallControls.IsCallerField("voip_caller_name.status"));
        Assert.IsFalse(CallControls.IsCallerField("other_voip_caller_name"));
        Assert.IsFalse(CallControls.IsCallerField("display_name"));
    }

    [TestMethod]
    public void DuplicateNamesAreAllowedButMultiplePeopleAreAmbiguous()
    {
        var controls = new CallControls();
        controls.AddCaller("  小林 L.  ");
        controls.AddCaller("小林 L.");
        Assert.AreEqual("小林 L.", controls.Contact);
        controls.AddCaller("小陈");
        controls.AddCaller("小林 L.");
        Assert.IsNull(controls.Contact);
    }

    [TestMethod]
    [DataRow("00:38")]
    [DataRow("微信音视频通话 ")]
    [DataRow("WXID_abc123")]
    [DataRow("123456789")]
    [DataRow("小陈\r\n正在通话")]
    public void RejectsTimersIdentifiersAndStatusText(string name)
    {
        var controls = new CallControls();
        controls.AddCaller(name);
        Assert.IsNull(controls.Contact);
    }

    [TestMethod]
    public void FormattingCallStatusDoesNotLeakTheContact()
    {
        var status = new CallStatus(new(42, DateTime.UnixEpoch), CallPhase.Connected,
            new(42, DateTime.UnixEpoch, 1), Details: new(7, 53, true, "测试联系人"));
        Assert.IsFalse(status.ToString().Contains("测试联系人", StringComparison.Ordinal));
    }
}
