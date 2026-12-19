using CallJot.Plugins;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class SherpaAsrEngineTests
{
    [TestMethod]
    public void ParsesSenseVoiceTokensAndStripsSpecialTags()
    {
        const string json = """
            {"lang":"<|zh|>","emotion":"<|NEUTRAL|>","event":"<|Speech|>",
             "text":"<|zh|><|NEUTRAL|>今天开会。下午三点见。",
             "tokens":["<|zh|>","今天","开会","。","下午","三点","见","。"],
             "timestamps":[0.1,0.2,0.6,0.9,2.4,2.8,3.2,3.5]}
            """;
        var lines = SherpaAsrEngine.ParseOutput(json, SpeechChannel.Remote, 1000, 10000, SherpaAsrModel.SenseVoiceSmall);
        Assert.HasCount(2, lines);
        Assert.AreEqual("今天开会。", lines[0].Text);
        Assert.AreEqual(TimingPrecision.Segment, lines[0].Precision);
        Assert.AreEqual(SpeechChannel.Remote, lines[0].Channel);
        Assert.AreEqual(1200, lines[0].StartMs);
        Assert.AreEqual("下午三点见。", lines[1].Text);
        Assert.IsGreaterThan(lines[0].EndMs, lines[1].StartMs);
    }

    [TestMethod]
    public void FallsBackToChunkPrecisionWhenTimestampsAreAbsent()
    {
        const string json = """{"text":"今天下午三点在北京开会","tokens":[],"timestamps":[]}""";
        var lines = SherpaAsrEngine.ParseOutput(json, SpeechChannel.Mixed, 500, 8000, SherpaAsrModel.ParaformerChuan);
        Assert.HasCount(1, lines);
        Assert.AreEqual("今天下午三点在北京开会", lines[0].Text);
        Assert.AreEqual(TimingPrecision.Chunk, lines[0].Precision);
        Assert.AreEqual(500, lines[0].StartMs);
        Assert.AreEqual(8000, lines[0].EndMs);
    }

    [TestMethod]
    public void ImportsVerifiesAndRejectsTamperedRuntimeAndModel()
    {
        var data = Directory.CreateTempSubdirectory();
        var runtimeSrc = Directory.CreateTempSubdirectory();
        var modelSrc = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(runtimeSrc.FullName, "sherpa-onnx-offline.exe"), "exe-fixture");
            File.WriteAllText(Path.Combine(modelSrc.FullName, "model.int8.onnx"), "onnx-fixture");
            File.WriteAllText(Path.Combine(modelSrc.FullName, "tokens.txt"), "a 0\nb 1\n");

            var engine = new SherpaAsrEngine(data.FullName);
            engine.Select(SherpaAsrModel.SenseVoiceSmall);
            Assert.IsNull(engine.Negotiate(SpeechFeatures.Cancellation));

            engine.ImportRuntime(runtimeSrc.FullName);
            engine.ImportModel(SherpaAsrModel.SenseVoiceSmall, modelSrc.FullName);

            var cap = engine.Negotiate(SpeechFeatures.Cancellation | SpeechFeatures.SplitChannels);
            Assert.IsNotNull(cap);
            Assert.AreEqual("SenseVoiceSmall", cap.Model);
            Assert.IsFalse(cap.Supports(SpeechFeatures.EnglishTranslation));
            Assert.IsFalse(cap.Supports(SpeechFeatures.Captions));

            var paths = engine.VerifyPaths(SherpaAsrModel.SenseVoiceSmall);
            Assert.IsTrue(File.Exists(paths.ExePath));
            Assert.IsTrue(File.Exists(paths.ModelPath));
            Assert.IsTrue(File.Exists(paths.TokensPath));

            // Tampering with model weights must be rejected.
            File.WriteAllText(paths.ModelPath, "tampered");
            Assert.ThrowsExactly<InvalidDataException>(() => engine.VerifyPaths(SherpaAsrModel.SenseVoiceSmall));

            engine.RemoveModel(SherpaAsrModel.SenseVoiceSmall);
            Assert.IsNull(engine.Active);
            Assert.IsFalse(engine.ModelInstalled(SherpaAsrModel.SenseVoiceSmall));
        }
        finally
        {
            data.Delete(true);
            runtimeSrc.Delete(true);
            modelSrc.Delete(true);
        }
    }
}
