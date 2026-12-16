using CallJot.Settings;

namespace CallJot.Recording;

internal static class DiskGuard
{
    internal const long MiB = 1024L * 1024;
    internal static long BytesPerSecond(RecordingOptions profile, bool video)
    {
        const int raw = 48000 * 2 * sizeof(short);
        if (video)
        {
            long estimate = profile.VideoBitrate / 8;
            return raw + Math.Max(estimate, 512 * 1024) + 32000;
        }
        return profile.Audio switch
        {
            AudioFormat.Wav => raw + (profile.SampleRate == 48000 ? 0 : profile.SampleRate * 4),
            // Incompressible input can cost the full PCM size plus FLAC frame overhead.
            AudioFormat.Flac => raw + profile.SampleRate * 4 + 4096,
            AudioFormat.Opus => raw + 125 * profile.Bitrate + 1024,
            _ => raw + 125 * profile.Bitrate
        };
    }

    internal static long Available(string directory)
    {
        if (NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(directory))
            throw new IOException("完全离线模式下请选择本机保存目录");
        var folder = new DirectoryInfo(directory);
        while (!folder.Exists && folder.Parent != null) folder = folder.Parent;
        if (!GetDiskFreeSpaceExW(folder.FullName, out long bytes, out _, out _))
            throw new IOException("无法检查保存目录剩余空间，请检查权限和磁盘。");
        return bytes;
    }

    // Hold back room to finalize the encoder, including any outstanding conversion of PCM.
    internal static long Reserve(RecordingOptions profile, bool video, TimeSpan elapsed)
    {
        long extra = (long)(elapsed.TotalSeconds * BytesPerSecond(profile, video));
        return 64 * MiB + BytesPerSecond(profile, video) * 10 + extra;
    }
    internal static bool Low(RecordingOptions profile, bool video, TimeSpan elapsed, long free) =>
        free <= Reserve(profile, video, elapsed) + Math.Max(256 * MiB, BytesPerSecond(profile, video) * 120);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out long available, out long total, out long free);
}
