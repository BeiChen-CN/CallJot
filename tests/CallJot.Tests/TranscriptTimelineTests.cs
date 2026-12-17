using CallJot.Playback;
using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public class TranscriptTimelineTests
{
    private static readonly TranscriptVersion Draft = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch,
        "sample", "", [new(1000, 8000, "我确认，确认。", SpeechChannel.Remote, TimingPrecision.Segment),
        new(5000, 5100, "停一下", SpeechChannel.Remote, TimingPrecision.Segment),
        new(1500, 2100, "确认 AI", SpeechChannel.Microphone, TimingPrecision.Segment)]);

    [TestMethod]
    public void SeeksHighlightEveryOverlappingChannelAndClearInGaps()
    {
        var view = new TranscriptTimeline(Draft, "小林");
        var active = new List<int>();
        foreach (var (ms, indices) in new (long, int[])[] { (999, []), (1000, [0]), (1500, [1, 0]), (2100, [0]), (5020, [2, 0]), (8000, []), (2000, [1, 0]) })
        {
            view.ActiveAt(ms, active);
            CollectionAssert.AreEqual(indices, active);
        }
        Assert.AreEqual("小林", view.Rows[0].Speaker);
        Assert.AreEqual("我方", view.Rows[1].Speaker);
    }

    [TestMethod]
    public void CitationsDisambiguateRepeatedQuotesEvenWhenChannelsStartTogetherOrLackTiming()
    {
        var remote = Draft.Lines[0];
        var local = remote with { Id = Guid.NewGuid(), Channel = SpeechChannel.Microphone };
        var legacy = remote with { Id = Guid.NewGuid(), Precision = TimingPrecision.Unknown, StartMs = 0, EndMs = 0 };
        var view = new TranscriptTimeline(Draft with { Lines = [remote, local, legacy] }, null);
        var matches = view.Find("确认");
        Assert.AreEqual(4, view.Locate(matches, local.Id, remote.StartMs));
        Assert.AreEqual(2, view.Locate(matches, null, remote.StartMs));
        Assert.AreEqual(0, view.Locate(matches, legacy.Id, null));
        Assert.AreEqual(-1, view.Locate(matches, Guid.NewGuid(), remote.StartMs));
        Assert.AreEqual(-1, view.Locate(view.Find("不存在"), null, null));
    }

    [TestMethod]
    public void AllOccurrencesHaveStableOffsetsAndLegacyLinesDoNotInventTimes()
    {
        var view = new TranscriptTimeline(Draft, "小林");
        var hits = view.Find("确认");
        CollectionAssert.AreEqual(new[] { (0, 1), (0, 4), (1, 0) }, hits.Select(h => (h.Index, h.Offset)).ToArray());
        Assert.AreEqual(3, view.Find("ai").Single().Offset);
        Assert.IsEmpty(view.Find(""));
        Assert.IsEmpty(view.Find("未命中"));
        var legacy = new TranscriptTimeline(Draft with { Lines = [], Text = "一行\r\n第二行" }, null);
        Assert.AreEqual(1, legacy.Find("第二行").Single().Index);
        Assert.IsTrue(legacy.Rows.All(r => r.Line.Precision == TimingPrecision.Unknown));
        var active = new List<int>();
        legacy.ActiveAt(0, active);
        Assert.IsEmpty(active);
    }
}
