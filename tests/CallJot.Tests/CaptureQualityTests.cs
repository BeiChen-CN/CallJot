using CallJot.Detection;
using CallJot.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class CaptureQualityTests
{
    [TestMethod]
    public void PositionsCountStereoFramesAndSilentPacketsWithoutDoubleCountingDiscontinuities()
    {
        var meter = new AudioFrameMeter(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        meter.Packet(1000, 100 * 8, AudioClientBufferFlags.DataDiscontinuity);
        Assert.IsNull(meter.Snapshot().Missing);
        meter.Packet(1100, 50 * 8, AudioClientBufferFlags.Silent);
        Assert.AreEqual(0L, meter.Snapshot().Missing);
        meter.Packet(1168, 75 * 8, AudioClientBufferFlags.DataDiscontinuity);
        meter.Packet(1250, 25 * 8, 0);
        Assert.AreEqual((250L, (long?)25L, 1L, 0L), meter.Snapshot());
    }

    [TestMethod]
    public void UnusablePositionsNeverReportZeroLossOrBridgeAcrossInvalidTimestamps()
    {
        var meter = new AudioFrameMeter(new WaveFormat(48000, 16, 1));
        meter.Packet(0, 960, 0);
        meter.Packet(0, 960, 0);
        meter.Packet(1500000, 960, AudioClientBufferFlags.TimestampError | AudioClientBufferFlags.DataDiscontinuity);
        meter.Packet(80000, 960, 0);
        Assert.IsNull(meter.Snapshot().Missing);
        StringAssert.Contains(meter.Describe(), "不支持");
        meter.Packet(80500, 960, 0);
        meter.Packet(0, 960, 0);
        meter.Packet(480, 960, 0);
        Assert.AreEqual((3360L, (long?)20L, 1L, 3L), meter.Snapshot());
    }

    [TestMethod]
    public void OnlyReusingAPreviouslySubmittedPictureCountsAsARepeat()
    {
        var meter = new VideoFrameMeter();
        meter.NewPicture();
        meter.NewPicture();
        meter.Sample();
        meter.Sample();
        meter.Sample();
        meter.NewPicture();
        meter.Sample();
        Assert.AreEqual((2L, 4L), meter.Snapshot());
    }

    [TestMethod]
    public void EncodersUseAllowlistedLabelsEvenIfSubtypeContainsUserText()
    {
        var quality = new CaptureQuality();
        quality.VideoTarget(new(), "h264", "aac", 1280, 720, 30, 4608000);
        StringAssert.Contains(quality.Target, "H.264 + AAC");
        StringAssert.Contains(quality.Target, "4608 kb/s");
        quality.VideoTarget(new(), "secret", @"C:\Private", 1280, 720, 30, 4608000);
        StringAssert.Contains(quality.Target, "不支持");
        Assert.IsFalse(quality.Target.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(quality.Target.Contains("Private", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void TrendsUseElapsedTimeAndCpuCapacityAndEvictOldMeasurements()
    {
        var trend = new ProcessTrend(4);
        trend.Add(TimeSpan.Zero, TimeSpan.FromSeconds(9), 100L << 20);
        StringAssert.Contains(trend.Describe(), "等待下次采样");
        for (int i = 1; i <= 6; i++)
            trend.Add(TimeSpan.FromSeconds(2 * i), TimeSpan.FromSeconds(9 + i * 2), (100L + i) << 20);
        var rendered = trend.Describe();
        StringAssert.Contains(rendered, $"{25d:0.0} → {25d:0.0}");
        StringAssert.Contains(rendered, "101 → 102 → 103 → 104 → 105 → 106");
        Assert.IsFalse(rendered.Contains("100 →", StringComparison.Ordinal));
        trend.Add(TimeSpan.FromSeconds(14), null, null);
        StringAssert.Contains(trend.Describe(), "不支持");
        StringAssert.EndsWith(trend.Describe(), "106 → —");
    }

    [TestMethod]
    public void SharedReportExcludesIdentitiesRawWindowTextAndContactDataEvenFromHistory()
    {
        var report = new DiagnosticReport();
        var time = DateTimeOffset.UnixEpoch;
        var root = new ProcessRoot(934251, time.UtcDateTime);
        var state = new CallStatus(root, CallPhase.Connected, null, Details: new(0xabcdef, 934252, false, @"私密姓名 C:\Users\Secret\通话.wav"));
        var observation = new CallObservation(root.Id, root.StartedUtc, 0xabcdef, true, true, true, true, false, false, true);
        report.Record(new(time, [new(state, observation, "CredentialToken")], false));
        var current = report.Format(null);
        report.Record(new(time.AddSeconds(1), [], false));
        var shared = current + report.Format(null);
        StringAssert.Contains(shared, "Phase=Connected");
        StringAssert.Contains(shared, "微信进程已退出");
        StringAssert.Contains(report.History, "934251");
        foreach (var raw in new[] { "PID", "934251", "934252", "ABCDEF", "1970", "CredentialToken", "私密姓名", "Secret", "通话.wav" })
            Assert.IsFalse(shared.Contains(raw, StringComparison.OrdinalIgnoreCase), raw);
    }
}
