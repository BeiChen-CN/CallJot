using CallJot.Settings;

namespace CallJot.Recording;

internal static class SegmentPolicy
{
    internal const int Rate = 48000;
    internal const int FrameBytes = 2 * sizeof(short);
    // NAudio 3 emits a standard 16-byte fmt chunk for stereo PCM16.
    internal const int HeaderBytes = 44;

    internal static long AudioFrames(RecordingOptions options)
    {
        long limit = options.SegmentMinutes * 60L * Rate;
        if (options.SegmentMiB == 0) return limit;
        long frames = (options.SegmentMiB * DiskGuard.MiB - HeaderBytes) / FrameBytes;
        return limit == 0 ? frames : Math.Min(frames, limit);
    }

    internal static TimeSpan VideoInterval(RecordingOptions options, TimeSpan recoveryInterval)
    {
        // The encoder buffers output. Budget whole seconds of video, mux overhead and the live PCM track.
        long seconds = options.SegmentMinutes * 60L;
        if (options.SegmentMiB > 0)
        {
            long bySize = options.SegmentMiB * DiskGuard.MiB / DiskGuard.BytesPerSecond(options, true);
            seconds = seconds == 0 ? bySize : Math.Min(seconds, bySize);
        }
        return seconds == 0 ? recoveryInterval : TimeSpan.FromSeconds(seconds);
    }
}
