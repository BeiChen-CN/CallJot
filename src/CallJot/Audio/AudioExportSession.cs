using System.Runtime.InteropServices;
using CallJot.Settings;
using Concentus;
using NAudio.Wave;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace CallJot.Audio;

internal static class AudioExportSession
{
    internal static void Encode(string input, string path, RecordingOptions options)
    {
        using var source = File.OpenRead(input);
        using var wave = new WaveFileReader(source);
        int rate = options.Bitrate * 1000;
        if (options.Audio is AudioFormat.Flac or AudioFormat.Opus)
        {
            if (wave.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, BitsPerSample: 16, Channels: 2, SampleRate: 48000 }
                || wave.Length <= 0 || wave.Length % 4 != 0)
                throw new InvalidDataException("原始音轨必须为完整的 48 kHz、16 位双声道 PCM。");
            if (!Path.GetExtension(path).Equals(options.Extension(false), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("录音格式与文件扩展名不一致。", nameof(path));
            // Keep unverified output with the source segments, outside the recording library.
            string temporary = Path.Combine(Path.GetDirectoryName(input)!, Guid.NewGuid().ToString("N") + options.Extension(false));
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    if (options.Audio == AudioFormat.Flac)
                    {
                        source.Position = 0;
                        EncodeFlac(source, output, options.OutputSampleRate);
                    }
                    else new OggOpusWriter(output).Encode(wave, rate);
                }
                CheckDecoder(temporary, options);
                if (new FileInfo(path) is { Exists: true, Length: > 0 }) throw new IOException("目标文件已包含录音，未覆盖。");
                File.Move(temporary, path, true);
            }
            catch (OpusException error)
            {
                throw new InvalidDataException($"Opus 编码失败，原始 WAV 已保留。{error.Message}", error);
            }
            finally { File.Delete(temporary); }
            return;
        }

        using var converter = wave.WaveFormat.SampleRate == options.SampleRate ? null : new MediaFoundationResampler(wave, options.SampleRate);
        var pcm = (IWaveProvider?)converter ?? wave;
        switch (options.Audio)
        {
            case AudioFormat.Mp3: MediaFoundationEncoder.EncodeToMp3(pcm, path, rate); break;
            case AudioFormat.M4a: MediaFoundationEncoder.EncodeToAac(pcm, path, rate); break;
            case AudioFormat.Wav: WaveFileWriter.CreateWaveFile(path, pcm); break;
            default: throw new ArgumentOutOfRangeException(nameof(options.Audio));
        }
    }

    private static void EncodeFlac(Stream input, Stream output, int sampleRate)
    {
        try
        {
            using var source = input.AsRandomAccessStream();
            using var destination = output.AsRandomAccessStream();
            var profile = MediaEncodingProfile.CreateFlac(AudioEncodingQuality.High);
            profile.Audio = AudioEncodingProperties.CreateFlac((uint)sampleRate, 2, 16);
            var operation = new MediaTranscoder().PrepareStreamTranscodeAsync(source, destination, profile).AsTask().GetAwaiter().GetResult();
            if (!operation.CanTranscode) throw new NotSupportedException($"Windows FLAC 编码不可用（{operation.FailureReason}），原始 WAV 已保留。");
            operation.TranscodeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException($"Windows FLAC 编码失败，请检查媒体功能。原始 WAV 已保留。{error.Message}", error);
        }
    }

    // Verify the same decoder used by the player and transcription before publishing.
    private static void CheckDecoder(string file, RecordingOptions options)
    {
        try
        {
            using WaveStream reader = options.Audio == AudioFormat.Opus ? new OpusStream(file) : new MediaFoundationReader(file, new() { SingleReaderObject = true });
            if (reader.WaveFormat.Channels != 2 || reader.WaveFormat.SampleRate != options.OutputSampleRate ||
                reader.TotalTime <= TimeSpan.Zero || reader.Read(stackalloc byte[4096]) == 0)
                throw new InvalidDataException("音轨为空或声道、采样率不符。");
        }
        catch (Exception error) when (error is COMException or NotSupportedException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            string hint = options.Audio == AudioFormat.Opus ? "请检查 Ogg Opus 文件" : "请检查 Windows FLAC 解码器";
            throw new InvalidDataException($"无法解码录音，{hint}。原始 WAV 已保留。{error.Message}", error);
        }
    }
}
