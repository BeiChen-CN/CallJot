using CallJot.Diagnostics;
using System.Runtime.InteropServices;

namespace CallJot.Tests;

[TestClass]
public class RecordingHealthTests
{
    private static QualitySample Good(long now) => new(now, now * 48, now * 48, .12f, .26f, true, false, now / 33);

    [TestMethod]
    public void QuietPacketsAreNotFailuresAndDoNotSpam()
    {
        var health = new RecordingHealth();
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(29800) with { Mic = 0 }, 500));
        Assert.AreEqual(CaptureAlert.MicQuiet, health.Evaluate(Good(30000) with { Mic = 0 }, 500));
        health.Evaluate(Good(35000) with { Mic = 0 }, 500);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(35500) with { Mic = 0 }, 500));
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(60000) with { Mic = 0 }, 500));
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(61000), 500));
        Assert.AreEqual(CaptureAlert.RemoteQuiet, health.Evaluate(Good(107000) with { Remote = 0 }, 500));
        health.Evaluate(Good(108000), 500);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(108500), 500));
    }

    [TestMethod]
    public void FrameLossHasHigherPriorityThanSilenceAndClearsAfterRecovery()
    {
        var health = new RecordingHealth();
        health.Evaluate(Good(1000), 500);
        Assert.AreEqual(CaptureAlert.NoMicFrames, health.Evaluate(Good(8000) with { LocalFrames = 48000, Mic = 0 }, 500));
        health.Evaluate(Good(8500), 500);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(9000), 500));
        Assert.AreEqual(CaptureAlert.NoRemoteFrames, health.Evaluate(Good(26000) with { RemoteFrames = 432000, Remote = 0 }, 500));
        health.Evaluate(Good(26500) with { RemoteProcessAlive = false }, 500);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(27000) with { RemoteProcessAlive = false }, 500));
        Assert.Contains("权限", AlertText.Failure(new UnauthorizedAccessException()));
        Assert.Contains("断开", AlertText.Failure(new COMException("", unchecked((int)0x88890004))));
    }

    [TestMethod]
    public void StalePictureAndMinimizeAreVideoOnlyAndStaticNewFramesRemainHealthy()
    {
        var health = new RecordingHealth();
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(8000), 500));
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(18000), 500));
        Assert.AreEqual(CaptureAlert.PictureStalled, health.Evaluate(Good(25500) with { NewPictures = 545 }, 500));
        health.Evaluate(Good(26000) with { Minimized = true }, 500);
        Assert.AreEqual(CaptureAlert.Minimized, health.Evaluate(Good(27000) with { Minimized = true }, 500));
        health.Evaluate(Good(27500), 500);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(28000), 500));
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(45000) with { Minimized = true, Video = false }, 500));
    }

    [TestMethod]
    public void OnlySustainedMuxLagCrossingUserThresholdTriggersWarning()
    {
        var health = new RecordingHealth();
        health.Evaluate(Good(3000) with { SkewMs = 450 }, 500);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(6000) with { SkewMs = -480 }, 250));
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(8999) with { SkewMs = -480 }, 250));
        Assert.AreEqual(CaptureAlert.Sync, health.Evaluate(Good(9000) with { SkewMs = -590 }, 250));
        Assert.AreEqual(9000L, health.PeakAt);
        Assert.AreEqual(3000L, health.PeakSkewDuration);
        health.Evaluate(Good(9500), 250);
        Assert.AreEqual(CaptureAlert.None, health.Evaluate(Good(10000), 250));
        Assert.AreEqual(0L, health.SkewDuration);
        Assert.AreEqual(-590d, health.PeakSkew);
    }
}
