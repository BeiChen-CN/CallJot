using CallJot.Detection;

namespace CallJot.Tests;

[TestClass]
public class ConsentEvidenceTests
{
    private static readonly CallObservation Ready = new(42, DateTime.UnixEpoch, 7, true, true, true, true, false, false, true)
        { WindowPid = 53 };
    private static readonly CallDetails Window = new(7, 53, false, null);
    private readonly CallStateMachine machine = new();

    private CallStatus Sample(int milliseconds, CallObservation observation, CallDetails? details)
    {
        var phase = machine.Observe(observation, TimeSpan.FromMilliseconds(milliseconds));
        return machine.Status(phase, observation, details);
    }

    [TestMethod]
    public void ConsentRequiresConfirmedConnectionAndMatchingWindowOwner()
    {
        Assert.IsFalse(Sample(0, Ready, Window).CanConfirm);
        var connected = Sample(500, Ready, Window);
        Assert.IsTrue(connected.CanConfirm);
        Assert.IsFalse(Sample(1000, Ready, null).CanConfirm);
        Assert.IsFalse(Sample(1500, Ready, Window with { Window = 8 }).CanConfirm);
        Assert.IsFalse(Sample(2000, Ready, Window with { WindowPid = 42 }).CanConfirm);
        Assert.IsFalse(Sample(2500, Ready with { WindowPid = 0 }, Window with { WindowPid = 0 }).CanConfirm);
        var replacement = Sample(3000, Ready with { CallWindow = 8, WindowPid = 54 }, new(8, 54, true, null));
        Assert.AreEqual(connected.ActiveCall, replacement.ActiveCall);
        Assert.IsTrue(replacement.CanConfirm);
    }

    [TestMethod]
    public void EndGraceKeepsAnExistingCallButImmediatelyInvalidatesConsent()
    {
        Sample(0, Ready, Window);
        var connected = Sample(500, Ready, Window);
        var missing = Ready with { HasDurationControl = false, DurationReady = false };
        var destroyed = missing with { WindowExists = false };
        var noTimer = Sample(1000, missing, Window);
        Assert.IsFalse(noTimer.CanConfirm);
        Assert.IsFalse(noTimer.IsStale);
        Assert.AreEqual(connected.ActiveCall, noTimer.ActiveCall);
        var grace = Sample(2999, destroyed, Window);
        Assert.AreEqual(connected.ActiveCall, grace.ActiveCall);
        Assert.IsFalse(grace.CanConfirm);
        Assert.IsNull(Sample(3000, destroyed, null).ActiveCall);
    }

    [TestMethod]
    public void CachedDetailsCannotAuthorizeHiddenUnreadableOrDisabledControls()
    {
        Sample(0, Ready, Window);
        var connected = Sample(500, Ready, Window);
        Assert.IsFalse(Sample(1000, Ready with { IsMinimized = true }, Window).CanConfirm);
        Assert.IsFalse(Sample(1500, Ready with { IsHidden = true }, Window).CanConfirm);
        Assert.IsFalse(Sample(2000, Ready with { DurationReady = false }, Window).CanConfirm);
        var unreadable = Ready with { ReadSucceeded = false };
        Assert.IsFalse(Sample(2500, unreadable, Window).CanConfirm);
        var stale = Sample(7500, unreadable, Window);
        Assert.IsTrue(stale.IsStale);
        Assert.IsFalse(stale.CanConfirm);
        var recovered = Sample(8000, Ready, Window);
        Assert.AreEqual(connected.ActiveCall, recovered.ActiveCall);
        Assert.IsTrue(recovered.CanConfirm);
        Assert.IsFalse(Sample(8500, Ready with { RootExists = false }, Window).CanConfirm);
    }
}
