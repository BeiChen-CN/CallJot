using System.Security.Cryptography;
using CallJot.Storage;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class ModelBenchmarkTests
{
    [TestMethod]
    public void RatesUseRecordingDurationAndWallTimeSeparately()
    {
        var text = ModelBenchmark.Compare(null, new string[] { "会议", "开始" }, default);
        var report = new ModelBenchmark.Report(WhisperModel.Base, "CPU", null, TimeSpan.FromSeconds(12),
            TimeSpan.FromSeconds(2), 1024, false, 2, text);
        Assert.AreEqual(1d / 6, report.RealTimeFactor, 1e-10);
        Assert.AreEqual(6d, report.Speed);
        Assert.AreEqual(2d, report.CharactersPerSecond);
        Assert.IsNull(text.ErrorRate);
    }

    [TestMethod]
    public void ComparisonCountsUnicodeCharactersAcrossSegmentsWithoutPunctuationOrCase()
    {
        var result = ModelBenchmark.Compare("甲，𠀀 b。\n丁", new string[] { "甲𠀀", " B 丙！" }, default);
        Assert.AreEqual(4, result.Characters);
        Assert.AreEqual(.25, result.ErrorRate);
        Assert.AreEqual(2d, ModelBenchmark.Compare("甲", new string[] { "甲乙丙" }, default).ErrorRate);
        Assert.AreEqual(1d, ModelBenchmark.Compare("甲乙", new string[] {  }, default).ErrorRate);
        Assert.IsNull(ModelBenchmark.Compare(" ，。", new string[] { "甲" }, default).ErrorRate);
    }

    [TestMethod]
    public void OversizedTextSkipsDistanceWithoutReportingAPrefixScoreOrLosingThroughput()
    {
        string limit = new('甲', ModelBenchmark.ComparisonLimit);
        var longResult = ModelBenchmark.Compare("甲", new string[] { limit, "乙" }, default);
        Assert.IsTrue(longResult.TooLong);
        Assert.IsNull(longResult.ErrorRate);
        Assert.AreEqual(ModelBenchmark.ComparisonLimit + 1, longResult.Characters);
        var longReference = ModelBenchmark.Compare(limit + "乙", new string[] { "甲" }, default);
        Assert.IsTrue(longReference.TooLong);
        Assert.IsNull(longReference.ErrorRate);
        Assert.IsNotNull(ModelBenchmark.Compare("甲", new string[] { limit }, default).ErrorRate);
    }

    [TestMethod]
    public async Task RecordingDefersFileAccessAndCancellationReleasesTheWait()
    {
        var control = new TranscriptionControl();
        control.Set(recording: true);
        using var cancellation = new CancellationTokenSource();
        var library = new ModelLibrary("", "");
        var file = new RecordingFile("missing.wav", TimeSpan.FromSeconds(1), 1, "已保存");
        var pending = ModelBenchmark.RunAsync(library, WhisperModel.Base, file, null, control,
            new Progress<long>(), new Progress<int>(), cancellation.Token);
        Assert.IsFalse(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
    }

    [TestMethod]
    public async Task BenchmarkRechecksDigestEvenWhenAReplacementHasTheSameSizeAndTimestamp()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            byte[] bytes = [1, 2, 3];
            var model = WhisperModel.Base with { Bytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
            var library = new ModelLibrary(root.FullName, root.FullName);
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root.FullName, "Models")).FullName, model.FileName);
            File.WriteAllBytes(path, bytes);
            var original = File.GetLastWriteTimeUtc(path);
            await library.VerifiedPathAsync(model, default);
            File.WriteAllBytes(path, [1, 2, 4]);
            File.SetLastWriteTimeUtc(path, original);
            var input = Path.Combine(root.FullName, "sample.wav");
            File.WriteAllBytes(input, bytes);
            var file = new RecordingFile(input, TimeSpan.FromSeconds(1), bytes.Length, "已保存")
                { ModifiedTicks = File.GetLastWriteTimeUtc(input).Ticks };
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ModelBenchmark.RunAsync(library, model, file,
                null, new(), new Progress<long>(), new Progress<int>(), default));
            Assert.IsTrue(library.IsInvalid(model));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(input));
        }
        finally { root.Delete(true); }
    }
}
