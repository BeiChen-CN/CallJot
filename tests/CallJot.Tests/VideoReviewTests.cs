using CallJot.Plugins;

namespace CallJot.Tests;

[TestClass]
public class VideoReviewTests
{
    [TestMethod]
    public void SubtitlesKeepOverlapsAfterSeekingAndRejectBadInput()
    {
        var track = SubtitleTrack.Parse("WEBVTT\r\n\r\n00:00.250 --> 00:02.350 align:center\r\n<b>第一句</b>\r\n\r\n2\r\n00:00:01,500 --> 00:00:03,000\r\nA &amp; B"u8.ToArray());
        Assert.AreEqual("第一句\nA & B", track.At(1500));
        Assert.AreEqual("A & B", track.At(2350));
        Assert.AreEqual("", track.At(3000));
        Assert.AreEqual("第一句", track.At(250));
        Assert.AreEqual("", track.At(-1));
        Assert.ThrowsExactly<InvalidDataException>(() => SubtitleTrack.Parse([0xff, 0xfe]));
        Assert.ThrowsExactly<InvalidDataException>(() => SubtitleTrack.Parse("00:05.000 --> 00:04.000\nx"u8.ToArray()));
    }
    [TestMethod]
    [DataRow("3661.023", 3661023)]
    [DataRow("61:01.02", 3661020)]
    [DataRow(" 1：01：01.1 ", 3661100)]
    [DataRow("00:00.001", 1)]
    [DataRow("0", 0)]
    public void PreciseSeekAcceptsEquivalentFormats(string input, int milliseconds)
    {
        var review = new VideoReview(TimeSpan.FromMilliseconds(3661100));
        Assert.IsTrue(review.TryParse(input, out var target));
        Assert.AreEqual(TimeSpan.FromMilliseconds(milliseconds), target);
    }

    [TestMethod]
    [DataRow("3661.101")]
    [DataRow("00:60:00")]
    [DataRow("00:60")]
    [DataRow("60:60")]
    [DataRow("1::2")]
    [DataRow("1.0001")]
    [DataRow("-1")]
    [DataRow("1.")]
    [DataRow("NaN")]
    [DataRow("9223372036854775807:59:59")]
    public void InvalidInputCannotWrapOrSeekPastEnd(string input)
    {
        var review = new VideoReview(TimeSpan.FromMilliseconds(3661100));
        Assert.IsFalse(review.TryParse(input, out _));
    }

    [TestMethod]
    public void LongRecordingsKeepTotalHoursAndMilliseconds()
    {
        var time = TimeSpan.FromHours(28) + TimeSpan.FromMilliseconds(123);
        var stamp = VideoReview.Timestamp(time);
        Assert.AreEqual("28:00:00.123", stamp);
        Assert.IsTrue(new VideoReview(time).TryParse(stamp, out var parsed));
        Assert.AreEqual(time, parsed);
    }

    [TestMethod]
    public void MinimumLengthLoopCanEndAtDurationAndInvalidEditsPreserveIt()
    {
        var end = TimeSpan.FromSeconds(2);
        var start = end - TimeSpan.FromMilliseconds(250);
        var review = new VideoReview(end);
        Assert.IsFalse(review.SetEnd(end));
        Assert.IsTrue(review.SetStart(start));
        Assert.IsFalse(review.SetEnd(end - TimeSpan.FromTicks(1)));
        Assert.IsTrue(review.SetEnd(end));
        Assert.IsFalse(review.SetStart(start + TimeSpan.FromTicks(1)));
        Assert.IsFalse(review.SetEnd(end + TimeSpan.FromTicks(1)));
        Assert.AreEqual(start, review.A);
        Assert.AreEqual(end, review.B);
        Assert.IsTrue(review.SetStart(TimeSpan.Zero));
        Assert.IsNull(review.B);
    }

    [TestMethod]
    public void SkipsRespectActiveRegionAndExplicitSeeksCanLeaveIt()
    {
        var review = new VideoReview(TimeSpan.FromSeconds(20));
        TimeSpan start = TimeSpan.FromSeconds(3), end = TimeSpan.FromSeconds(5), skip = TimeSpan.FromSeconds(10);
        review.SetStart(start);
        Assert.AreEqual(TimeSpan.Zero, review.Skip(start, -skip));
        review.SetEnd(end);
        Assert.AreEqual(start, review.Skip(start, -skip));
        Assert.AreEqual(end - TimeSpan.FromMilliseconds(1), review.Skip(start, skip));
        Assert.AreEqual(start, review.Seek(start));
        Assert.AreEqual(end, review.B);
        Assert.AreEqual(end, review.Seek(end));
        Assert.IsNull(review.A);
        Assert.IsNull(review.B);
        Assert.AreEqual(review.Duration, review.Seek(TimeSpan.MaxValue));
    }
}
