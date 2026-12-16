using CallJot.Settings;
using CallJot.Video;
using NAudio.Wave;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace CallJot.Storage;

internal static class ClipExport
{
    internal static async Task SaveAsync(RecordingFile file, TimeSpan from, TimeSpan until, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NetworkPolicy.RequireLocal(file.Path);
        NetworkPolicy.RequireLocal(target);
        if (!file.Playable || from < TimeSpan.Zero || until > file.Length || until - from < TimeSpan.FromMilliseconds(250))
            throw new ArgumentException("请选择至少 0.25 秒的有效 A/B 区间。");
        if (File.Exists(target)) throw new IOException("目标已存在，请使用其他名称。");
        string extension = file.IsVideo ? ".mp4" : ".wav";
        if (!Path.GetExtension(target).Equals(extension, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("导出扩展名不正确");
        string temp = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.clip{extension}");
        using var input = File.OpenRead(file.Path);
        if (input.Length != file.Bytes || File.GetLastWriteTimeUtc(file.Path).Ticks != file.ModifiedTicks) throw new IOException("源文件已变化，请刷新后重试。");
        try
        {
            TimeSpan duration;
            if (file.IsVideo)
            {
                var media = await StorageFile.GetFileFromPathAsync(file.Path).AsTask(token);
                var clip = await MediaClip.CreateFromFileAsync(media).AsTask(token);
                var settings = clip.GetVideoEncodingProperties();
                clip.TrimTimeFromStart = from;
                clip.TrimTimeFromEnd = clip.OriginalDuration > until ? clip.OriginalDuration - until : TimeSpan.Zero;
                var composition = new MediaComposition();
                composition.Clips.Add(clip);
                var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
                profile.Video.Width = settings.Width;
                profile.Video.Height = settings.Height;
                if (settings.FrameRate.Denominator > 0 && settings.FrameRate.Numerator > 0)
                {
                    profile.Video.FrameRate.Numerator = settings.FrameRate.Numerator;
                    profile.Video.FrameRate.Denominator = settings.FrameRate.Denominator;
                }
                File.Open(temp, FileMode.CreateNew).Dispose();
                var output = await StorageFile.GetFileFromPathAsync(temp).AsTask(token);
                var error = await composition.RenderToFileAsync(output, MediaTrimmingPreference.Precise, profile).AsTask(token);
                if (error != TranscodeFailureReason.None) throw new IOException($"视频导出失败 · {error}");
                duration = await MovieTools.ValidateAsync(temp, token);
            }
            else
            {
                using WaveStream reader = Audio.OpusStream.IsOpus(file.Path) ? new Audio.OpusStream(file.Path) : new AudioFileReader(file.Path);
                var samples = reader.ToSampleProvider();
                int channels = reader.WaveFormat.Channels, rate = reader.WaveFormat.SampleRate;
                reader.CurrentTime = from;
                long remaining = (long)Math.Round((until - from).TotalSeconds * rate) * channels;
                if (remaining > (uint.MaxValue - 128) / 2) throw new InvalidOperationException("片段超过 WAV 容量，请缩短区间。");
                using (var writer = new WaveFileWriter(temp, new WaveFormat(rate, 16, channels)))
                {
                    var buffer = new float[4096 * channels];
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int read = samples.Read(buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length)));
                        if (read == 0) break;
                        writer.WriteSamples(buffer, 0, read);
                        remaining -= read;
                    }
                }
                using var check = new WaveFileReader(temp);
                duration = check.TotalTime;
            }
            token.ThrowIfCancellationRequested();
            if (Math.Abs((duration - (until - from)).TotalMilliseconds) > (file.IsVideo ? 200 : 25))
                throw new InvalidDataException("导出时长偏差过大，未保存片段。");
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }
}
