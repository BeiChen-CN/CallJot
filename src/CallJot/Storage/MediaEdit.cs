using CallJot.Audio;
using CallJot.Recording;
using CallJot.Settings;
using CallJot.Video;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Windows.Media.Editing;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace CallJot.Storage;

internal sealed record MediaSlice(RecordingFile File, TimeSpan Start, TimeSpan End)
{
    public override string ToString() => $"{File.Name} · {Start.TotalSeconds:0.###}–{End.TotalSeconds:0.###} 秒";
}

internal static class MediaEdit
{
    internal static async Task RenderAsync(IReadOnlyList<MediaSlice> clips, RecordingOptions options, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NetworkPolicy.RequireLocal(target);
        if (clips.Count == 0 || !options.Valid) throw new ArgumentException("请选择有效的录制及输出参数。");
        bool video = clips[0].File.IsVideo;
        string ext = options.Extension(video);
        if (!Path.GetExtension(target).Equals(ext, StringComparison.OrdinalIgnoreCase) || Path.Exists(target)) throw new IOException("目标已存在或扩展名不匹配。");
        var length = TimeSpan.Zero;
        foreach (var clip in clips)
        {
            NetworkPolicy.RequireLocal(clip.File.Path);
            if (clip.File.IsVideo != video || !clip.File.Playable || clip.Start < TimeSpan.Zero || clip.End > clip.File.Length ||
                clip.End - clip.Start < TimeSpan.FromMilliseconds(250)) throw new ArgumentException("请选择同类媒体，每段至少 0.25 秒。");
            length += clip.End - clip.Start;
        }
        var stage = Directory.CreateTempSubdirectory("CallJot-render-");
        string rendered = Path.Combine(stage.FullName, "render" + ext);
        var leases = new List<FileStream>();
        try
        {
            foreach (var slice in clips.DistinctBy(c => c.File.Path))
            {
                var input = File.OpenRead(slice.File.Path);
                leases.Add(input);
                if (input.Length != slice.File.Bytes || File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks != slice.File.ModifiedTicks)
                    throw new IOException("源文件已更改，请刷新资料库后重试。");
            }
            TimeSpan actual;
            if (video)
            {
                var movie = new MediaComposition();
                foreach (var slice in clips)
                {
                    var file = await StorageFile.GetFileFromPathAsync(slice.File.Path).AsTask(token);
                    var clip = await MediaClip.CreateFromFileAsync(file).AsTask(token);
                    if (clip.EmbeddedAudioTracks.Count == 0) throw new InvalidDataException("视频缺少音轨");
                    clip.TrimTimeFromStart = slice.Start;
                    clip.TrimTimeFromEnd = clip.OriginalDuration > slice.End ? clip.OriginalDuration - slice.End : TimeSpan.Zero;
                    movie.Clips.Add(clip);
                }
                var profile = LiveMovie.Profile(rendered, options.Width, options.Height, options.FrameRate, options.Quality);
                File.Create(rendered).Dispose();
                var output = await StorageFile.GetFileFromPathAsync(rendered).AsTask(token);
                var failure = await movie.RenderToFileAsync(output, MediaTrimmingPreference.Precise, profile).AsTask(token);
                if (failure != TranscodeFailureReason.None) throw new IOException("视频转码失败 · " + failure);
                actual = await MovieTools.ValidateAsync(rendered, token);
            }
            else
            {
                string raw = Path.Combine(stage.FullName, "source.wav");
                if (length.TotalSeconds * 192000 > uint.MaxValue - 44) throw new IOException("片段超过 WAV 容量，请缩短区间。");
                using (var writer = new WaveFileWriter(raw, new WaveFormat(48000, 16, 2)))
                {
                    var buffer = new float[16384];
                    foreach (var slice in clips)
                    {
                        token.ThrowIfCancellationRequested();
                        using WaveStream input = OpusStream.IsOpus(slice.File.Path) ? new OpusStream(slice.File.Path) : new AudioFileReader(slice.File.Path);
                        input.CurrentTime = slice.Start;
                        var samples = input as ISampleProvider ?? input.ToSampleProvider();
                        if (samples.WaveFormat.Channels == 1) samples = samples.ToStereo();
                        if (samples.WaveFormat.Channels != 2) throw new InvalidDataException("仅支持单声道或双声道。");
                        if (samples.WaveFormat.SampleRate != 48000) samples = new WdlResamplingSampleProvider(samples, 48000);
                        long remaining = (long)Math.Round((slice.End - slice.Start).TotalSeconds * 48000) * 2;
                        while (remaining > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            int count = samples.Read(buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length)));
                            if (count == 0) break;
                            writer.WriteSamples(buffer, 0, count);
                            remaining -= count;
                        }
                        if (remaining > 4800) throw new InvalidDataException("源音轨不完整。");
                    }
                }
                if (options.Audio == AudioFormat.Wav && options.OutputSampleRate == 48000) rendered = raw;
                else AudioExportSession.Encode(raw, rendered, options);
                actual = SegmentedSession.ValidateAudio(rendered);
            }
            if (Math.Abs((actual - length).TotalSeconds) > (video ? .3 : .1) + .03 * clips.Count) throw new InvalidDataException("成片与预览时长不符。");
            token.ThrowIfCancellationRequested();
            File.Move(rendered, target);
        }
        finally
        {
            foreach (var input in leases) input.Dispose();
            stage.Delete(true);
        }
    }
}
