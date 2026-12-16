using CallJot.Audio;

namespace CallJot.Tests;

[TestClass]
public class CaptionBufferTests
{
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
        Assert.AreEqual(1, source.Dropped);
        Assert.AreEqual(.3f, reader.Current[0], .0001f);
        Assert.AreEqual(.3f, reader.Current[^1], .0001f);
        var pending = reader.MoveNextAsync().AsTask();
        Assert.IsFalse(pending.IsCompleted);
        timeout.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
    }
}
