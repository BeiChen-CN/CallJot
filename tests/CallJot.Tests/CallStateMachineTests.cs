using CallJot.Detection;

[assembly: DoNotParallelize]
namespace CallJot.Tests;

[TestClass]
public class CallStateMachineTests
{
    private readonly CallStateMachine machine = new();
    private static readonly CallObservation Ready = new(42, DateTime.UnixEpoch, 7, true, true, true, true, false, false, true);
    private static readonly CallObservation Dial = Ready with { HasDurationControl = false, DurationReady = false };
    private static readonly CallObservation Gone = Dial with { WindowExists = false };
    private CallPhase At(int ms, CallObservation o) => machine.Observe(o, TimeSpan.FromMilliseconds(ms));

    [TestMethod]
    public void ChatRingingDialCancellationAndInterruptedEvidenceNeverConnect()
    {
        Assert.AreEqual(CallPhase.Idle, At(0, Gone));
        Assert.AreEqual(CallPhase.Pending, At(500, Dial));
        Assert.AreEqual(CallPhase.Pending, At(1000, Ready with { DurationReady = false }));
        Assert.AreEqual(CallPhase.Idle, At(1500, Gone));
        Assert.AreEqual(CallPhase.Pending, At(2000, Ready));
        Assert.AreEqual(CallPhase.DetectionUnavailable, At(2500, Ready with { IsHidden = true }));
        Assert.AreEqual(CallPhase.Pending, At(3000, Ready));
        Assert.IsNull(machine.ActiveCall);
    }

    [TestMethod]
    public void RetainsIdentityAcrossMinimizeFailuresAndReplacement()
    {
        At(0, Ready);
        Assert.AreEqual(CallPhase.Connected, At(500, Ready));
        var call = machine.ActiveCall;
        Assert.IsNotNull(call);
        At(1000, Dial with { IsMinimized = true });
        At(4000, Dial with { IsHidden = true });
        At(6000, Dial with { ReadSucceeded = false });
        Assert.IsTrue(machine.IsStale);
        At(6500, Ready);
        Assert.IsFalse(machine.IsStale);
        At(7000, Gone);
        At(8999, Ready with { CallWindow = 8 });
        At(9000, Dial with { CallWindow = 8 });
        At(10999, Dial with { CallWindow = 8 });
        Assert.AreEqual(call, machine.ActiveCall);
        Assert.AreEqual(CallPhase.Pending, At(11000, Dial with { CallWindow = 8 }));
        Assert.IsNull(machine.ActiveCall);
    }

    [TestMethod]
    public void DestructionExitAndRecycledPidEndTheOldCall()
    {
        At(0, Ready); At(500, Ready);
        var old = machine.ActiveCall;
        Assert.AreEqual(CallPhase.Connected, At(1000, Gone));
        Assert.AreEqual(CallPhase.Idle, At(3000, Gone));
        At(3500, Ready); At(4000, Ready);
        Assert.AreNotEqual(old, machine.ActiveCall);
        var reused = Ready with { RootStartedUtc = DateTime.UnixEpoch.AddDays(1) };
        Assert.AreEqual(CallPhase.Pending, At(4500, reused));
        Assert.IsNull(machine.ActiveCall);
        At(5000, reused);
        Assert.AreEqual(reused.RootStartedUtc, machine.ActiveCall!.RootStartedUtc);
        Assert.AreEqual(CallPhase.WeixinUnavailable, At(5500, reused with { RootExists = false, ReadSucceeded = false }));
        Assert.IsNull(machine.ActiveCall);
    }
}
