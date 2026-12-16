using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace CallJot.Video;

// Consume the mixed WAV as it is written. Both streams use the same 48 kHz sample count as their clock.
internal sealed class LiveMovie(WindowFrames frames, int width, int height, int fps, Action<Exception> fail,
    long startFrame = 0, long limit = long.MaxValue)
{
    private const int Rate = 48000, Block = 4, Packet = Rate / 50;
    private readonly SemaphoreSlim audioGate = new(1), videoGate = new(1);
    private FileStream pcm = null!;
    private long start, audioPosition, videoIndex;
    private volatile bool ended, aborted;

    internal void EndAudio() => ended = true;
    internal long WrittenFrames => audioPosition;
    internal double OutputSkewMs => Volatile.Read(ref videoIndex) * 1000d / fps - Volatile.Read(ref audioPosition) * 1000d / Rate;

    internal static MediaEncodingProfile Profile(string path, int width, int height, int fps, Settings.VideoQuality quality = Settings.VideoQuality.Balanced)
    {
        bool wmv = Path.GetExtension(path).Equals(".wmv", StringComparison.OrdinalIgnoreCase);
        if (!wmv && !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("视频仅支持 MP4 或 WMV");
        if (width <= 0 || height <= 0 || (width | height) % 2 != 0 || fps <= 0)
            throw new ArgumentException("视频宽高须为正偶数，帧率须为正数");
        var profile = wmv ? MediaEncodingProfile.CreateWmv(VideoEncodingQuality.HD720p)
            : MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
        profile.Video.Width = (uint)width;
        profile.Video.Height = (uint)height;
        profile.Video.FrameRate.Numerator = (uint)fps;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = Settings.RecordingOptions.TargetBitrate(width, height, fps, quality);
        if (!wmv) profile.Audio = AudioEncodingProperties.CreateAac(Rate, 2, 128000);
        return profile;
    }

    internal async Task EncodeAsync(string wav, string path, MediaEncodingProfile profile, TaskCompletionSource ready, CancellationToken token)
    {
        using var input = new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        pcm = input;
        var deadline = Environment.TickCount64 + 5000;
        while (pcm.Length < Packet * Block)
        {
            if (ended || Environment.TickCount64 >= deadline) throw new IOException("未收到录音数据");
            await Task.Delay(10, token);
        }
        // RIFF and data sizes are placeholders until CallAudioSession closes the writer.
        using (var header = new BinaryReader(pcm, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            pcm.Position = 12;
            while (header.ReadUInt32() != 0x61746164) // data
            {
                long length = header.ReadUInt32();
                pcm.Seek(length + (length & 1), SeekOrigin.Current);
            }
            start = pcm.Position += 4 + startFrame * Block;
        }
        var video = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)width, (uint)height);
        video.FrameRate.Numerator = (uint)fps;
        video.FrameRate.Denominator = 1;
        var audio = AudioEncodingProperties.CreatePcm(Rate, 2, 16);
        var source = new MediaStreamSource(new VideoStreamDescriptor(video), new AudioStreamDescriptor(audio))
        {
            BufferTime = TimeSpan.Zero
        };
        source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += Requested;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
            if (stream.Size != 0) throw new IOException("视频文件已存在");
            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            var result = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile).AsTask(token);
            if (!result.CanTranscode)
            {
                frames.Meter.Encoder = $"硬件加速准备失败（{result.FailureReason}），已关闭硬件加速重试";
                transcoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
                result = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile).AsTask(token);
                if (!result.CanTranscode) throw new IOException($"无法初始化视频编码器（{result.FailureReason}）");
            }
            else frames.Meter.Encoder = "已请求硬件加速 · 系统未报告实际编码设备";
            var writing = result.TranscodeAsync();
            ready.TrySetResult();
            await writing;
            if ((!ended && audioPosition < limit) || audioPosition == 0 || videoIndex == 0 || stream.Size == 0)
                throw new IOException("视频编码意外中断");
        }
        finally
        {
            source.SampleRequested -= Requested;
            aborted = true;
            // A failed transcode can return while an asynchronous sample request is still in progress.
            await audioGate.WaitAsync();
            audioGate.Release();
            await videoGate.WaitAsync();
            videoGate.Release();
        }
    }

    private async void Requested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        var request = args.Request;
        var deferral = request.GetDeferral();
        bool video = request.StreamDescriptor is VideoStreamDescriptor;
        var gate = video ? videoGate : audioGate;
        await gate.WaitAsync();
        try
        {
            if (!aborted) request.Sample = video ? await VideoAsync() : await AudioAsync();
        }
        catch (Exception ex)
        {
            if (!aborted) fail(ex);
            aborted = true;
        }
        finally
        {
            gate.Release();
            try { deferral.Complete(); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException)
            {
                if (!aborted) fail(ex);
            }
        }
    }

    private async Task<long> AvailableAsync(long minimum)
    {
        while (!aborted)
        {
            bool done = ended;
            long count = Math.Min(limit, (pcm.Length - start) / Block);
            if (done || count >= minimum || count >= limit) return count;
            await Task.Delay(5);
        }
        return 0;
    }

    private static TimeSpan Timestamp(long position, int rate) => TimeSpan.FromTicks(position * TimeSpan.TicksPerSecond / rate);

    private async Task<MediaStreamSample?> AudioAsync()
    {
        long available = await AvailableAsync(audioPosition + Packet);
        int count = (int)Math.Min(Packet, available - audioPosition);
        if (count <= 0) return null;
        var data = new byte[count * Block];
        pcm.ReadExactly(data);
        var sample = MediaStreamSample.CreateFromBuffer(data.AsBuffer(), Timestamp(audioPosition, Rate));
        audioPosition += count;
        sample.Duration = Timestamp(audioPosition, Rate) - sample.Timestamp;
        return sample;
    }

    private async Task<MediaStreamSample?> VideoAsync()
    {
        long next = videoIndex * Rate / fps;
        long available = await AvailableAsync(next + 1);
        if (available <= next) return null;
        // Keep a constant frame cadence, even when a static window has no new frames.
        var time = Timestamp(videoIndex++, fps);
        return await frames.SampleAsync(time, Timestamp(videoIndex, fps) - time);
    }
}
