using System.Globalization;

namespace CallJot.Plugins;

internal sealed class VideoReview(TimeSpan duration)
{
    private static readonly TimeSpan MinimumLoop = TimeSpan.FromMilliseconds(250);
    internal TimeSpan Duration { get; } = duration;
    internal TimeSpan? A { get; private set; }
    internal TimeSpan? B { get; private set; }

    internal bool SetStart(TimeSpan position)
    {
        if (position < TimeSpan.Zero || position > Duration - MinimumLoop) return false;
        A = position;
        B = null;
        return true;
    }

    internal bool SetEnd(TimeSpan position)
    {
        if (A is not { } start || position > Duration || position < start + MinimumLoop) return false;
        B = position;
        return true;
    }

    internal void Clear() => A = B = null;

    // A direct seek can leave a loop. Relative skips stay inside it, even for short clips.
    internal TimeSpan Seek(TimeSpan target)
    {
        target = Clamp(target, TimeSpan.Zero, Duration);
        if (B is { } end && (target < A || target >= end)) Clear();
        return target;
    }

    internal TimeSpan Skip(TimeSpan position, TimeSpan delta) => B is { } end
        ? Clamp(position + delta, A!.Value, end - TimeSpan.FromMilliseconds(1))
        : Clamp(position + delta, TimeSpan.Zero, Duration);

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;

    internal static string Timestamp(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");

    // Accept seconds, minutes:seconds or hours:minutes:seconds, with up to three fractional digits.
    internal bool TryParse(string text, out TimeSpan position)
    {
        position = TimeSpan.Zero;
        string[] fields = text.Trim().Replace('：', ':').Split(':');
        if (fields.Length > 3) return false;
        string[] seconds = fields[^1].Split('.');
        if (seconds.Length > 2 || seconds.Length == 2 && seconds[1].Length is < 1 or > 3) return false;
        fields[^1] = seconds[0];
        long total = 0;
        for (int index = 0; index < fields.Length; index++)
        {
            if (!long.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out long value) ||
                value > Duration.TotalSeconds || index > 0 && value >= 60) return false;
            total = total * 60 + value;
            if (total > Duration.TotalSeconds) return false;
        }
        int fraction = 0;
        if (seconds.Length == 2 && !int.TryParse(seconds[1].PadRight(3, '0'), NumberStyles.None,
                CultureInfo.InvariantCulture, out fraction)) return false;
        long milliseconds = total * 1000 + fraction;
        if (milliseconds > Duration.Ticks / TimeSpan.TicksPerMillisecond) return false;
        position = TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond);
        return true;
    }
}
