using CallJot.Settings;
using NAudio.CoreAudioApi;
using Windows.Devices.Enumeration;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace CallJot.Devices;

internal readonly record struct DeviceCheck(string Text, bool Available = true);

internal sealed record DeviceChecks(DeviceCheck Input, DeviceCheck Permission, DeviceCheck ProcessAudio,
    DeviceCheck AudioEncoder, DeviceCheck VideoEncoder, DeviceCheck Storage)
{
    internal bool CanTry => Input.Available && Permission.Available && ProcessAudio.Available;

    internal static async Task<DeviceChecks> InspectAsync(AppSettings settings)
    {
        var input = Inspect(() => Microphone(settings.MicrophoneDeviceId));
        var permission = Inspect(() => Access(DeviceAccessInformation.CreateFromDeviceClass(DeviceClass.AudioCapture).CurrentStatus));
        var process = Inspect(ProcessSupport);
        var storage = Inspect(() => CheckDirectory(settings.OutputDirectory));
        var audio = await EncoderAsync(settings.Recording.Audio.ToString().ToUpperInvariant());
        var video = await EncoderAsync(settings.Recording.Video.ToString().ToUpperInvariant());
        return new(input, permission, process, audio, video, storage);
    }

    private static DeviceCheck Inspect(Func<DeviceCheck> check)
    {
        try { return check(); }
        catch (Exception error) { return new("检查失败 · " + error.Message, false); }
    }

    private static DeviceCheck Microphone(string? id)
    {
        using var devices = new MMDeviceEnumerator();
        if (id == null && !devices.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
            return new("未找到系统默认输入，请连接麦克风", false);
        using var device = id == null ? devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) : devices.GetDevice(id);
        if (device.DataFlow != DataFlow.Capture || device.State != DeviceState.Active)
            return new($"{device.FriendlyName} 不可用，请重新选择", false);
        return new(id == null ? "系统默认 · " + device.FriendlyName : device.FriendlyName);
    }

    internal static DeviceCheck Access(DeviceAccessStatus status) => status switch
    {
        DeviceAccessStatus.Allowed => new("已允许使用麦克风"),
        DeviceAccessStatus.DeniedByUser => new("已拒绝，请在 Windows 设置中允许桌面应用使用麦克风", false),
        DeviceAccessStatus.DeniedBySystem => new("系统已禁止访问麦克风", false),
        _ => new("系统未明确权限，开始试录时再确认")
    };

    private static DeviceCheck ProcessSupport()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return new("系统不支持进程音频采集", false);
        using var devices = new MMDeviceEnumerator();
        return devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            ? new("系统支持，试录时验证本应用声音")
            : new("系统支持，缺少播放设备，无法试录", false);
    }

    internal static DeviceCheck CheckDirectory(string directory)
    {
        if (NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(directory))
            return new("离线模式下请使用本机目录", false);
        Directory.CreateDirectory(directory);
        using var probe = new FileStream(Path.Combine(directory, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        probe.Flush();
        return new("可写 · " + directory);
    }

    private static async Task<DeviceCheck> EncoderAsync(string format)
    {
        if (format == "WAV") return new("WAV · 内置 PCM");
        if (format == "OPUS") return new("Opus · 内置编码与解码");
        try
        {
            var query = new CodecQuery();
            async Task<bool> Has(CodecKind kind, string subtype) =>
                (await query.FindAllAsync(kind, CodecCategory.Encoder, subtype)).Count > 0;

            bool available = format switch
            {
                "MP3" => await Has(CodecKind.Audio, CodecSubtypes.AudioFormatMP3),
                "M4A" => await Has(CodecKind.Audio, CodecSubtypes.AudioFormatAac),
                "FLAC" => await Has(CodecKind.Audio, CodecSubtypes.AudioFormatFlac),
                "MP4" => await Has(CodecKind.Video, CodecSubtypes.VideoFormatH264) &&
                         await Has(CodecKind.Audio, CodecSubtypes.AudioFormatAac),
                "WMV" => await Has(CodecKind.Video, CodecSubtypes.VideoFormatWmv3) &&
                         await Has(CodecKind.Audio, MediaEncodingProfile.CreateWmv(VideoEncodingQuality.HD720p).Audio.Subtype == MediaEncodingSubtypes.Wma9
                             ? CodecSubtypes.AudioFormatWMAudioV9 : CodecSubtypes.AudioFormatWMAudioV8),
                _ => false
            };
            return new(format + (available ? " · 已安装" : " · 缺少编码器"), available);
        }
        catch (Exception error) { return new($"{format} · 检查失败 · {error.Message}", false); }
    }
}
