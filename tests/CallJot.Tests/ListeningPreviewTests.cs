using CallJot.Playback;
using NAudio.Wave;

namespace CallJot.Tests;

[TestClass]
public class ListeningPreviewTests
{
    [TestMethod]
    public void NoiseGateReducesSteadyNoiseAndImpulsesAndBypassPreservesSpeech()
    {
        foreach (var sample in new[] { Enumerable.Repeat(.004f, 960).ToArray(), new float[960] })
        {
            if (sample[0] == 0) sample[50] = .9f;
            var before = sample.ToArray();
            ListeningPreview.Process(sample, 1, false, false, false, [1f]);
            CollectionAssert.AreEqual(before, sample);
            ListeningPreview.Process(sample, 1, false, false, true, [1f]);
            Assert.IsLessThan(before.Max() / 2, sample.Max());
        }
    }

    [TestMethod]
    public void OnlySplitSignalsSuppressCorrelatedMicrophoneLeakage()
    {
        var audio = Enumerable.Range(0, 960).SelectMany(i => new[] { .2f, .1f }).ToArray();
        ListeningPreview.Process(audio, 2, false, false, true, [1f, 1f]);
        Assert.AreEqual(.1f, audio[1]);
        ListeningPreview.Process(audio, 2, true, false, true, [1f, 1f]);
        Assert.AreEqual(.2f, audio[0]);
        Assert.IsLessThan(.025f, audio[1]);
    }

    [TestMethod]
    public void BalanceLimitsAmplificationAndPreviewDoesNotOverwriteOriginal()
    {
        float[] gain = [1];
        for (int i = 0; i < 100; i++) ListeningPreview.Process([.02f], 1, false, true, false, gain);
        Assert.IsTrue(gain[0] is > 2 and <= 3);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
                writer.WriteSamples(Enumerable.Repeat(.03f, 16000).ToArray(), 0, 16000);
            var before = File.ReadAllBytes(path);
            using var preview = ListeningPreview.Render(path, TimeSpan.FromMilliseconds(500), false, true, false, default);
            using var reader = new WaveFileReader(preview);
            Assert.AreEqual(16000L, reader.Length);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }
}
