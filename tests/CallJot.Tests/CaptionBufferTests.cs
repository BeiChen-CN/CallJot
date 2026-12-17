using CallJot.Audio;

namespace CallJot.Tests;

[TestClass]
public class CaptionBufferTests
{
    private sealed class Display : IProgress<string>
    {
        public string? Text { get; private set; }
        public void Report(string value) => Text = value;
    }

    [TestMethod]
    public async Task SlowTranslationKeepsTheGapWithItsSourceAndCancellationDiscardsBufferedAudio()
    {
        var source = new CaptionBuffer();
        using var timeout = new CancellationTokenSource(2000);
        await using var reader = source.Read(timeout.Token).GetAsyncEnumerator();
        var shown = new Display();
        var captions = source.WithGaps(shown);
        var audio = Enumerable.Repeat(.1f, 288000).ToArray();
        source.Push(audio);
        Assert.IsTrue(await reader.MoveNextAsync());
        for (int i = 0; i < 3; i++) source.Push(audio);
        captions.Report("第一句\nFirst");
        Assert.AreEqual("第一句\nFirst", shown.Text);
        Assert.IsTrue(await reader.MoveNextAsync());
        captions.Report("第四句");
        Assert.AreEqual("[跳过 6 秒] 第四句", shown.Text);
        captions.Report("第四句\nFourth");
        Assert.AreEqual("[跳过 6 秒] 第四句\nFourth", shown.Text);
        source.Push(audio);
        Assert.IsTrue(await reader.MoveNextAsync());
        captions.Report("第五句");
        Assert.AreEqual("第五句", shown.Text);
        source.Push(audio);
        timeout.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
    }

    [TestMethod]
    public async Task CarriesRemainderDropsBacklogAndSkipsDigitalSilence()
    {
        var source = new CaptionBuffer();
        using var timeout = new CancellationTokenSource(2000);
        await using var reader = source.Read(timeout.Token).GetAsyncEnumerator();
        source.Push(Enumerable.Repeat(.15f, 288000).ToArray());
        source.Push([0f, .6f]);
        source.Push(Enumerable.Repeat(.3f, 287998).ToArray());
        source.Push(new float[288000]);
        Assert.IsTrue(await reader.MoveNextAsync());
        Assert.HasCount(48000, reader.Current);
        var shown = new Display();
        var captions = source.WithGaps(shown);
        captions.Report("会议");
        Assert.AreEqual("[跳过 3 秒] 会议", shown.Text);
        Assert.AreEqual(.3f, reader.Current[0], .0001f);
        Assert.AreEqual(.3f, reader.Current[^1], .0001f);
        var pending = reader.MoveNextAsync().AsTask();
        Assert.IsFalse(pending.IsCompleted);
        timeout.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
    }
}
