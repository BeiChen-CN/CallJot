using System.Runtime.InteropServices;
using NAudio.Wave;
using CallJot.Playback;

namespace CallJot.Tests;

[TestClass]
public class WaveformReaderTests
{
    [TestMethod]
    public void SeparateWaveformsKeepEachVoiceAndNeverSkipSingleSidedSpeech()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 2)))
                writer.WriteSamples(new short[] { 0, 0, 0, 0, 0, 8192, 16384, 0 }, 0, 8);
            var right = new float[4];
            var left = WaveformReader.Read(path, 4, default, right);
            CollectionAssert.AreEqual(new float[] { 0, 0, 0, .5f }, left);
            CollectionAssert.AreEqual(new float[] { 0, 0, .25f, 0 }, right);
            Assert.AreEqual(1.88, WaveformReader.QuietEnd(left, right, 4, 0, .01, 1.5)!.Value, .001);
            Assert.IsNull(WaveformReader.QuietEnd(left, right, 4, 2, .01, .5));
            Assert.IsNull(WaveformReader.QuietEnd(left, right, 4, 1, .01, 1.5));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void StereoPeaksPreserveOppositePhasesAndEitherChannel()
    {
        short[] samples = [16384, -16384, 0, -8192, short.MinValue, 0, 0, 0];
        var peaks = Read(new WaveFormat(48000, 16, 2), MemoryMarshal.AsBytes(samples.AsSpan()), 4);
        CollectionAssert.AreEqual(new float[] { .5f, .25f, 1f, 0f }, peaks);
    }

    [TestMethod]
    public void UnevenBinsKeepFrameTimesAndLastPeakAcrossReads()
    {
        var samples = new float[15001];
        samples[5000] = -.25f;
        samples[5001] = .125f;
        samples[10000] = -.5f;
        samples[^1] = .75f;
        var peaks = Read(WaveFormat.CreateIeeeFloatWaveFormat(44100, 1), MemoryMarshal.AsBytes(samples.AsSpan()), 3);
        CollectionAssert.AreEqual(new float[] { .25f, .5f, .75f }, peaks);
    }

    [TestMethod]
    public void ShortRecordingSpansTheEntireWaveformWithoutArtificialGaps()
    {
        short[] samples = [-4096, 8192];
        var peaks = Read(new WaveFormat(16000, 16, 1), MemoryMarshal.AsBytes(samples.AsSpan()), 6);
        CollectionAssert.AreEqual(new float[] { .125f, .125f, .125f, .25f, .25f, .25f }, peaks);
    }

    [TestMethod]
    public void FloatPeaksIgnoreNaNAndLimitOutOfRangeValues()
    {
        float[] samples = [float.NaN, -.375f, 0, -1.5f];
        var peaks = Read(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), MemoryMarshal.AsBytes(samples.AsSpan()), 2);
        CollectionAssert.AreEqual(new float[] { .375f, 1f }, peaks);
    }

    [TestMethod]
    public void InvalidAndEmptyRecordingsAreRejected()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "not a wave recording");
            Assert.ThrowsExactly<InvalidDataException>(() => WaveformReader.Read(path, 1, default));
            Assert.ThrowsExactly<InvalidDataException>(() => Read(new WaveFormat(16000, 16, 1), [], 1));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void CancellationTakesEffectBeforeOpeningTheFile()
    {
        var token = new CancellationToken(true);
        var error = Assert.ThrowsExactly<OperationCanceledException>(() => WaveformReader.Read("missing.wav", 8, token));
        Assert.AreEqual(token, error.CancellationToken);
    }

    private static float[] Read(WaveFormat format, ReadOnlySpan<byte> samples, int bins)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var writer = new WaveFileWriter(path, format)) writer.Write(samples);
            return WaveformReader.Read(path, bins, default);
        }
        finally { File.Delete(path); }
    }
}
