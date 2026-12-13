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
        var root = new ProcessRoot(observation.RootProcessId, observation.RootStartedUtc);
        return new(new(root, phase, machine.ActiveCall, machine.IsStale), observation,
            observation.WindowExists && observation.ReadSucceeded ? WeixinCallDetector.WindowClass : null);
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
    public void StructuralIdentifiersRemoveAccountNumbersAndMultilineValues()
    {
        Assert.AreEqual("已省略", WindowInspection.Identifier("wxid_abcdef"));
        Assert.AreEqual("已省略", WindowInspection.ControlId("ExampleName"));
        Assert.AreEqual("voip_button", WindowInspection.ControlId("voip_button"));
        Assert.AreEqual("已省略", WindowInspection.Identifier("123456789"));
        Assert.AreEqual("已省略", WindowInspection.Identifier("voip\r\nName=内容"));
        Assert.AreEqual(WeixinCallDetector.DurationClassName, WindowInspection.Identifier(WeixinCallDetector.DurationClassName));
    }
}
