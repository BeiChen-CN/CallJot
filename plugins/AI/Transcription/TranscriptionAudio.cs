using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CallJot.Transcription;

internal static class TranscriptionAudio
{
    internal const int SampleRate = 16_000;

    internal static AudioFileReader Open(string path)
    {
        // AudioFileReader uses Media Foundation's audio stream for compressed media and video.
        try { return new AudioFileReader(path); }
        catch (COMException error)
        {
            throw new InvalidDataException("无法读取音轨，请检查文件是否包含音频及系统解码器是否可用。", error);
        }
    }

    internal static long EstimatedSamples(AudioFileReader reader) =>
        reader.Length / reader.WaveFormat.BlockAlign * SampleRate / reader.WaveFormat.SampleRate;

    internal static ISampleProvider SpeechSamples(AudioFileReader reader)
    {
        var channels = reader.WaveFormat.Channels;
        ISampleProvider mono = reader;
        if (channels == 2) mono = reader.ToMono();
        else if (channels > 2)
        {
            var weights = new float[channels, 1];
            for (int i = 0; i < channels; i++) weights[i, 0] = 1f / channels;
            mono = new ChannelMixerSampleProvider(reader, weights);
        }
        return mono.WaveFormat.SampleRate == SampleRate ? mono : new WdlResamplingSampleProvider(mono, SampleRate);
    }

    internal static void Extract(string path, Stream destination, IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        progress?.Report(0);
        using var reader = Open(path);
        var source = SpeechSamples(reader);
        var estimated = EstimatedSamples(reader);
        var samples = new float[8192];
        long total = 0;
        int percent = 0;
        using (var writer = new WaveFileWriter(destination, new WaveFormat(SampleRate, 16, 1), null))
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = source.Read(samples.AsSpan());
                if (count == 0) break;
                writer.WriteSamples(samples, 0, count);
                total += count;
                if (estimated <= 0) continue;
                int next = (int)Math.Min(99, total * 100 / estimated);
                if (next > percent) progress?.Report(percent = next);
            }
        }
        if (total == 0) throw new InvalidDataException("文件中没有可读取的音频。");
        destination.Position = 0;
        progress?.Report(100);
    }
}
