using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CallJot.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<AudioFormat>))]
internal enum AudioFormat { Wav, Mp3, M4a, Flac, Opus }
[JsonConverter(typeof(JsonStringEnumConverter<VideoFormat>))]
internal enum VideoFormat { Mp4, Wmv }

internal enum VideoQuality { SpaceSaver, Balanced, High, Original }

internal sealed record RecordingOptions
{
    public AudioFormat Audio { get; init; }
    public VideoFormat Video { get; init; }
    public int SampleRate { get; init; } = 48000;
    internal int OutputSampleRate => Audio == AudioFormat.Opus ? 48000 : SampleRate;
    public int SegmentMinutes { get; init; }
    public int SegmentMiB { get; init; }
    public bool SplitChannels { get; init; }
    public bool KeepVideoAudio { get; init; }
    public int VoiceGain { get; init; } = 100;
    public int MicGain { get; init; } = 100;
    public int Bitrate { get; init; } = 128;
    public int FrameRate { get; init; } = 30;
    public VideoQuality Quality { get; init; } = VideoQuality.Balanced;
    internal uint VideoBitrate => TargetBitrate(Width, Height, FrameRate, Quality);
    internal static uint TargetBitrate(int width, int height, int fps, VideoQuality quality)
    {
        int divisor = quality switch { VideoQuality.SpaceSaver => 12, VideoQuality.Balanced => 6,
            VideoQuality.High => 4, VideoQuality.Original => 2, _ => throw new ArgumentOutOfRangeException(nameof(quality)) };
        return (uint)Math.Clamp((long)width * height * fps / divisor, 300000, 32000000);
    }
    public int SkewThresholdMs { get; init; } = 500;
    public int Height { get; init; } = 720;
    public string Template { get; init; } = DefaultName;
    internal const string DefaultName = "{日期}_{联系人}";
    internal int Width => Height * 16 / 9;
    internal bool Valid => Enum.IsDefined(Audio) && Enum.IsDefined(Video) && SampleRate is 44100 or 48000 &&
        SegmentMinutes is 0 or 5 or 15 or 30 or 60 && SegmentMiB is 0 or 100 or 250 or 500 or 1000 &&
        Enum.IsDefined(Quality) && VoiceGain is >= 0 and <= 200 && MicGain is >= 0 and <= 200 &&
        Bitrate is 96 or 128 or 192 && FrameRate is 15 or 24 or 30 && Height is 360 or 540 or 720 or 1080 && SkewThresholdMs is 250 or 500 or 1000 &&
        !string.IsNullOrWhiteSpace(Template) && Template.Length <= 96 && Template.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !Regex.IsMatch(Regex.Replace(Template, @"\{(日期|时间|联系人|类型|年|月|日)\}", ""), "[{}]");
    internal string Extension(bool video) => "." + (video ? Video.ToString() : Audio.ToString()).ToLowerInvariant();

    internal string FileStem(DateTime when, string? contact, bool video)
    {
        string Local(string pattern) => when.ToString(pattern, CultureInfo.InvariantCulture);
        string name = Regex.Replace(Template, @"\{([^{}]+)\}", match => match.Groups[1].Value switch
        {
            "联系人" => string.IsNullOrWhiteSpace(contact) ? "未知联系人" : contact.Trim(),
            "日期" => Local("yyyyMMdd"), "时间" => Local("HHmmss"),
            "年" => Local("yyyy"), "月" => Local("MM"), "日" => Local("dd"),
            "类型" => video ? "视频" : "音频", _ => throw new ArgumentException("文件名模板无效")
        });
        var stem = new StringBuilder();
        foreach (var c in name)
        {
            if (stem.Length >= 120 && !char.IsLowSurrogate(c)) break;
            stem.Append(char.IsControl(c) || "<>:\"/\\|?*".Contains(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format ? '_' : c);
        }
        name = stem.ToString().Trim(' ', '.');
        if (name.Length == 0) name = Local("yyyyMMdd_HHmmss");
        if (Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]) *(\.|$)", RegexOptions.IgnoreCase)) name = "_" + name;
        return name;
    }
}
