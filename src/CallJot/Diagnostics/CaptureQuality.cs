using System.Text;
using CallJot.Settings;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CallJot.Diagnostics;

// One WASAPI stream per counter. Positions count frames, including silent frames, not bytes or samples.
internal sealed class AudioFrameMeter(WaveFormat format)
{
    private readonly Lock gate = new();
    private long? expected, missing;
    private long received, discontinuities, unknown;
    internal double BufferMilliseconds { get; set; }

    internal void Packet(long position, int bytes, AudioClientBufferFlags flags)
    {
        int frames = bytes / format.BlockAlign;
        if (frames == 0) return;
        lock (gate)
        {
            // WASAPI may flag the very first packet. There is no preceding packet to lose.
            if (received != 0 && (flags & AudioClientBufferFlags.DataDiscontinuity) != 0) discontinuities++;
            received += frames;
            if ((flags & AudioClientBufferFlags.TimestampError) != 0 || position < 0 || position > long.MaxValue - frames)
            {
                expected = null;
                unknown++;
                return;
            }
            if (expected is long next)
            {
                if (position >= next) missing = (missing ?? 0) + (position - next);
                else unknown++; // Endpoint reroute, reset or a driver with a stationary clock.
            }
            expected = position + frames;
        }
    }

    internal (long Received, long? Missing, long Discontinuities, long Unknown) Snapshot()
    {
        lock (gate) return (received, missing, discontinuities, unknown);
    }

    internal string Describe()
    {
        var value = Snapshot();
        string gap = value.Missing is long frames ? $"缺口 {frames} 帧" : value.Unknown > 0 ? "缺口不支持统计" : "帧位置样本不足";
        string uncertain = value.Unknown > 0 ? $" · 位置异常 {value.Unknown} 次" : "";
        string buffer = BufferMilliseconds > 0 ? $" · 缓冲 {BufferMilliseconds:0.#} ms" : "";
        string encoding = format.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat => "Float", WaveFormatEncoding.Pcm => "PCM", _ => "位深 "
        };
        string status = value.Received == 0 ? "未收到音频帧" : $"{gap} · 中断 {value.Discontinuities} 次{uncertain}";
        return $"{status} · {format.SampleRate} Hz {encoding}{format.BitsPerSample} × {format.Channels}{buffer}";
    }
}

// Count samples submitted from the same WGC picture. Equal pixels in new captures do not count.
internal sealed class VideoFrameMeter
{
    private bool fresh;
    internal volatile string Encoder = "正在准备视频编码器";
    private long samples, repeated;
    internal void NewPicture() => fresh = true;
    internal void Sample()
    {
        Interlocked.Increment(ref samples);
        if (!fresh) Interlocked.Increment(ref repeated);
        fresh = false;
    }

    internal (long Repeated, long Samples) Snapshot() => (Volatile.Read(ref repeated), Volatile.Read(ref samples));
}

internal sealed class CaptureQuality
{
    // Only numeric counters and an allowlisted target profile survive capture. Never retain streams or devices.
    private static readonly List<CaptureQuality> Active = [];
    private static CaptureQuality? latest;
    private AudioFrameMeter? process, microphone;
    private VideoFrameMeter? video;
    private bool selected, split;
    private string? localDevice;
    private string? healthStatus;
    internal QualitySample Read(long time, float mic, float remote, bool minimized, double skew, bool processAlive)
    {
        var frames = video?.Snapshot() ?? default;
        return new(time, microphone?.Snapshot().Received ?? 0, process?.Snapshot().Received ?? 0, mic, remote,
            video != null, minimized, frames.Samples - frames.Repeated, skew, processAlive);
    }

    internal void Report(RecordingHealth value, CaptureAlert alert, TimeSpan offset)
    {
        string warning = alert == CaptureAlert.None ? "" : $" · {alert.Detail()}";
        healthStatus = video == null ? warning : $"音画输出偏差 {value.Skew:+0;-0;0} ms · 当前持续 {value.SkewDuration} ms · 最长 {value.PeakSkewDuration} ms · 峰值 {value.PeakSkew:+0;-0;0} ms @ {(offset + TimeSpan.FromMilliseconds(value.PeakAt)):c}{warning}";
    }

    internal string Target { get; private set; } = "WAV · PCM16 · 48000 Hz";

    internal void AudioTarget(AudioFormat format, int rate, int kbps)
    {
        Target = format switch
        {
            AudioFormat.Mp3 => $"MP3 · {rate} Hz · {kbps} kb/s",
            AudioFormat.M4a => $"M4A · AAC · {rate} Hz · {kbps} kb/s",
            AudioFormat.Wav => $"WAV · PCM16 · {rate} Hz",
            AudioFormat.Flac => $"FLAC · {rate} Hz",
            AudioFormat.Opus => $"Opus · 48000 Hz · {kbps} kb/s",
            _ => "不支持查询"
        };
    }

    internal void VideoTarget(VideoFrameMeter meter, string videoType, string audioType, int width, int height, int fps, uint bitrate)
    {
        video = meter;
        string picture = videoType.ToUpperInvariant() switch
        {
            "H264" => "H.264", "WMV3" => "WMV3", "WVC1" => "VC-1", _ => "视频编码不支持查询"
        };
        string sound = audioType.ToUpperInvariant() switch
        {
            "AAC" => "AAC", "WMA8" or "WMA9" or "WMAUDIOV8" or "WMAUDIOV9" => "WMA", _ => "音频编码不支持查询"
        };
        Target = $"{picture} + {sound} · {width}×{height} · {fps} fps · 视频 {bitrate / 1000} kb/s";
    }

    internal void ChangeInput(AudioFrameMeter meter, string? name)
    {
        lock (Active)
        {
            microphone = meter;
            selected = true;
            localDevice = name;
        }
    }

    internal void Start(AudioFrameMeter remote, AudioFrameMeter local, bool selectedDevice, string? name, bool splitChannels)
    {
        (process, microphone, selected, split) = (remote, local, selectedDevice, splitChannels);
        if (selected) localDevice = string.IsNullOrWhiteSpace(name) ? "不支持查询设备名称" : name;
        lock (Active) Active.Add(this);
    }

    internal void End()
    {
        lock (Active)
        {
            localDevice = null;
            if (Active.Remove(this)) latest = this;
        }
    }

    // A user can rename an endpoint. Keep the local label out of QualitySnapshot and the last capture.
    internal static string LocalDeviceNames()
    {
        lock (Active)
        {
            if (Active.Count == 0) return "";
            return string.Join("、", Active.Select(s => s.localDevice).OfType<string>().Distinct());
        }
    }

    internal static string Describe()
    {
        CaptureQuality[] sessions;
        lock (Active)
        {
            if (Active.Count == 0) return latest == null ? "暂无采集数据 · 录制后显示音频丢帧与视频重复帧" : "最近一次采集\n" + latest.DescribeSession();
            sessions = Active.ToArray();
        }
        if (sessions.Length == 1) return "正在采集\n" + sessions[0].DescribeSession();
        var text = new StringBuilder();
        for (int i = 0; i < sessions.Length; i++)
        {
            if (i > 0) text.AppendLine();
            text.AppendLine($"正在采集 · 第 {i + 1} 路").Append(sessions[i].DescribeSession());
        }
        return text.ToString();
    }

    private string DescribeSession()
    {
        var text = new StringBuilder();
        text.Append("通话进程回环 · ").AppendLine(process!.Describe());
        text.Append(selected ? "指定麦克风 · " : "系统默认麦克风 · ").AppendLine(microphone!.Describe());
        if (video != null)
        {
            text.AppendLine(video.Encoder);
            var frames = video.Snapshot();
            text.AppendLine(frames.Samples == 0 ? "WGC · 暂无视频帧" : $"WGC · 重复帧 {frames.Repeated} / {frames.Samples}");
        }
        if (!string.IsNullOrEmpty(healthStatus)) text.AppendLine(healthStatus);
        return text.Append("目标编码 · ").Append(Target).Append(split ? " · 左右分轨" : " · 混音").ToString();
    }
}
