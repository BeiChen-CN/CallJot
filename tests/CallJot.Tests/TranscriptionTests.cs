using NAudio.Wave;
using CallJot.Transcription;

namespace CallJot.Tests;

[TestClass]
public class TranscriptionTests
{
    [TestMethod]
    public void ChineseTranscriptKeepsTimestampsAndLatinText()
    {
        Assert.AreEqual("[00:00:03] 会议时间 AI", LocalTranscriber.Simplify("[00:00:03] 會議時間 AI"));
    }

    [TestMethod]
    public async Task CancelBeforeOpeningDoesNotReadTheFile()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => new LocalTranscriber().TranscribeAsync(
            "missing.wav", new Progress<int>(), new CancellationToken(true)));
    }

    [TestMethod]
    public async Task EmptyWavIsRejectedAndMonoSilenceHasNoTranscript()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(temp.FullName, "silence.wav");
            var speech = new LocalTranscriber();
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1))) { }
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => speech.TranscribeAsync(path, new Progress<int>(), default));
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
                writer.Write(new byte[32000]);
            Assert.AreEqual(string.Empty, await speech.TranscribeAsync(path, new Progress<int>(), default));
        }
        finally { temp.Delete(true); }
    }
}
