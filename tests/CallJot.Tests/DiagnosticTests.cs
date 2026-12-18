using CallJot.Detection;
using CallJot.Diagnostics;

namespace CallJot.Tests;

[TestClass]
public class DiagnosticTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly CallObservation Ready = new(42, Start.UtcDateTime, 7, true, true, true, true, false, false, true);

    private static RootSample Observe(CallStateMachine machine, CallObservation observation, int ms)
    {
        var phase = machine.Observe(observation, TimeSpan.FromMilliseconds(ms));
        var root = new ProcessRoot(observation.RootProcessId, observation.RootStartedUtc, observation.Source);
        return new(new(root, phase, machine.ActiveCall, machine.IsStale), observation,
            observation.WindowExists && observation.ReadSucceeded ? CallDetector.WindowClass : null);
    }

    [TestMethod]
    public void VideoTransitionsReachTheStatusPluginWithoutRetainingNamesOrReusingHiddenEvidence()
    {
        var machine = new CallStateMachine();
        var report = new DiagnosticReport();
        var adapter = new Plugins.StatusAdapterPlugin();
        var ready = Ready with { WindowPid = 42 };
        var details = new CallDetails(7, 42, true, "测试联系人", "wxid_sensitive");
        RootSample Capture(CallObservation observation, CallDetails live, int ms)
        {
            var phase = machine.Observe(observation, TimeSpan.FromMilliseconds(ms));
            return RootSample.Redacted(machine.Status(phase, observation, live), observation, CallDetector.WindowClass, machine.Confirmations);
        }
        var pending = Capture(ready, details, 0);
        Assert.IsFalse(pending.Signal.Video);
        Assert.AreEqual("微信 · 接通确认中", adapter.Describe(pending.Signal));
        var video = Capture(ready, details, 500);
        Assert.IsNull(video.Status.Details);
        Assert.AreEqual("微信 · 视频已接通", video.Describe(adapter));
        Assert.IsTrue(report.Record(new(Start, [video], false)));
        Assert.AreEqual("视频已接通", report.Summary);
        Assert.Contains("VideoEvidence=True", report.Format(null));
        var voice = Capture(ready, details with { IsVideo = false }, 1000);
        Assert.IsTrue(report.Record(new(Start.AddSeconds(1), [voice], false)));
        Assert.AreEqual("微信 · 语音已接通", adapter.Describe(voice.Signal));
        var hidden = Capture(ready with { IsHidden = true }, details, 1500);
        Assert.IsFalse(hidden.Signal.Video);
        Assert.IsFalse(hidden.Signal.Connected);
        Assert.AreEqual("微信 · 窗口隐藏", hidden.Describe(adapter));
        var idle = Observe(new(), Ready with { WindowExists = false, CallWindow = 0, HasDurationControl = false, DurationReady = false }, 0);
        Assert.AreEqual("微信 · 未发现通话窗口", idle.Describe(adapter));
        var failed = idle with { Observation = idle.Observation with { ReadSucceeded = false } };
        Assert.AreEqual("微信 · 无法读取", failed.Describe(adapter));
        report.Record(new(Start.AddMilliseconds(1500), [hidden], false));
        string export = report.Format(null);
        Assert.Contains("VideoEvidence=False", export);
        Assert.DoesNotContain("测试联系人", export);
        Assert.DoesNotContain("wxid_sensitive", export);
        Assert.DoesNotContain("PID 42", export);
    }

    [TestMethod]
    public void OpeningDuringConfirmationAndLosingVisibilityPreservesTheRealDetectorPhase()
    {
        var machine = new CallStateMachine();
        var report = new DiagnosticReport();
        report.Record(new(Start, [Observe(machine, Ready, 0)], false));
        Assert.AreEqual("1 / 2", report.Rows[0].Confirmation);
        report.Record(new(Start.AddMilliseconds(500), [Observe(machine, Ready, 500)], false));
        Assert.AreEqual("已确认", report.Rows[0].Confirmation);
        var hidden = Ready with { IsHidden = true, HasDurationControl = false, DurationReady = false };
        report.Record(new(Start.AddSeconds(1), [Observe(machine, hidden, 1000)], false));
        Assert.AreEqual("已隐藏", report.Rows[0].Window);
        Assert.AreEqual("已确认", report.Rows[0].Confirmation);
        report.Record(new(Start.AddSeconds(6), [Observe(machine, hidden, 6000)], false));
        StringAssert.Contains(report.Advice, "恢复微信通话窗口");
        StringAssert.Contains(report.Format(null), "Phase=Connected IsStale=True");
        var missing = hidden with { IsHidden = false, WindowExists = false };
        report.Record(new(Start.AddSeconds(7), [Observe(machine, missing, 7000)], false));
        Assert.AreEqual("结束复核", report.Rows[0].Confirmation);
        report.Record(new(Start.AddSeconds(9), [Observe(machine, missing, 9000)], false));
        Assert.AreEqual("空闲", report.Rows[0].Phase);
    }

    [TestMethod]
    public void ReorderedAndRepeatedSamplesOnlyUpdateTimestampWhileRecycledPidLogsExit()
    {
        var report = new DiagnosticReport();
        var first = Observe(new(), Ready, 0);
        var second = Observe(new(), Ready with { RootProcessId = 75, ReadSucceeded = false }, 0);
        report.Record(new(Start, [first, second], false));
        StringAssert.Contains(report.Advice, "PID 75");
        var history = report.History;
        report.Record(new(Start.AddSeconds(1), [second, first], false));
        Assert.AreEqual(history, report.History);
        Assert.AreEqual(Start.AddSeconds(1), report.Current!.Time);
        var recycled = Observe(new(), Ready with { RootStartedUtc = Start.AddSeconds(2).UtcDateTime }, 0);
        report.Record(new(Start.AddSeconds(2), [recycled, second], false));
        StringAssert.Contains(report.History, "PID 42　微信进程已退出");
        StringAssert.Contains(report.Format(null), "ReadSucceeded=False");
    }

    [TestMethod]
    public void EnumerationFailureNeverLooksLikeWeixinExitedAndHistoryEvictsOldestChanges()
    {
        var report = new DiagnosticReport();
        for (int i = 0; i < 50; i++) report.Record(new(Start.AddSeconds(i), [], i % 2 == 1));
        StringAssert.Contains(report.Summary, "暂不可用");
        var history = report.History.Split(Environment.NewLine);
        Assert.HasCount(40, history);
        StringAssert.StartsWith(history[0], "00:00:49");
        StringAssert.StartsWith(history[^1], "00:00:10");
        report.Record(new(Start.AddSeconds(50), [], false));
        StringAssert.Contains(report.Summary, "未检测到微信");
    }

    [TestMethod]
    public void DisabledSourcesAndQqAreDistinguishableWithoutExportingIdentifiers()
    {
        var report = new DiagnosticReport();
        report.Record(new(Start, [], false, ""));
        Assert.AreEqual("监听已关闭", report.Summary);
        report.Record(new(Start.AddSeconds(1), [], false, "QQ"));
        StringAssert.Contains(report.Summary, "未检测到QQ");
        var qq = Observe(new(), Ready with { Source = CallSource.QQ, IsMinimized = true }, 2000);
        report.Record(new(Start.AddSeconds(2), [qq], false, "QQ"));
        StringAssert.Contains(report.Advice, "恢复QQ通话窗口");
        StringAssert.Contains(report.Format(null), "QQ ·");
        Assert.IsFalse(report.Format(null).Contains("PID 42", StringComparison.Ordinal));
    }

    [TestMethod]
    public void QqDiagnosticsExplainWhichControlIsMissingButNeverExportThePeer()
    {
        var controls = new QqCallControls();
        controls.AddAction("挂断");
        controls.AddText("call-peer-name", "测试昵称");
        controls.AddText("call-peer-uin", "12345678");
        var evidence = controls.Evidence("Chrome_WidgetWin_1")!;
        var sample = Ready with { Source = CallSource.QQ, HasDurationControl = evidence.HasTimer,
            DurationReady = evidence.Ready, QqEvidence = evidence.Evidence };
        var report = new DiagnosticReport();
        report.Record(new(Start, [Observe(new(), sample, 0)], false, "QQ"));
        StringAssert.Contains(report.Advice, "缺少有效计时");
        string exported = report.Format(null);
        StringAssert.Contains(exported, "QqEvidence=NoTimer");
        Assert.IsFalse(exported.Contains("测试昵称", StringComparison.Ordinal));
        Assert.IsFalse(exported.Contains("12345678", StringComparison.Ordinal));
        Assert.AreEqual("call-peer-uin", WindowInspection.ControlId("call-peer-uin"));
        Assert.AreEqual("已省略", WindowInspection.ControlId("call-peer-uin-12345678"));
    }

    [TestMethod]
    public void StructuralIdentifiersRemoveAccountNumbersAndMultilineValues()
    {
        Assert.AreEqual("已省略", WindowInspection.Identifier("wxid_abcdef"));
        Assert.AreEqual("已省略", WindowInspection.ControlId("ExampleName"));
        Assert.AreEqual("voip_button", WindowInspection.ControlId("voip_button"));
        Assert.AreEqual("已省略", WindowInspection.Identifier("123456789"));
        Assert.AreEqual("已省略", WindowInspection.Identifier("voip\r\nName=内容"));
        Assert.AreEqual(CallDetector.DurationClassName, WindowInspection.Identifier(CallDetector.DurationClassName));
    }
}
