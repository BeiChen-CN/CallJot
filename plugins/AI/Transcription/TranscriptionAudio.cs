using System.Runtime.InteropServices;
using CallJot.Plugins;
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

    internal static ISampleProvider SpeechSamples(AudioFileReader reader, SpeechChannel channel = SpeechChannel.Mixed)
    {
        var channels = reader.WaveFormat.Channels;
        ISampleProvider mono = reader;
        if (channel != SpeechChannel.Mixed)
        {
            if (channels != 2) throw new InvalidDataException("分轨录音需要双声道音频，请检查文件与分轨信息。");
            var weights = new float[2, 1];
            weights[channel == SpeechChannel.Remote ? 0 : 1, 0] = 1;
            mono = new ChannelMixerSampleProvider(reader, weights);
        }
        else if (channels == 2) mono = reader.ToMono();
        else if (channels > 2)
        {
            var weights = new float[channels, 1];
            for (int i = 0; i < channels; i++) weights[i, 0] = 1f / channels;
            mono = new ChannelMixerSampleProvider(reader, weights);
        }
        return mono.WaveFormat.SampleRate == SampleRate ? mono : new WdlResamplingSampleProvider(mono, SampleRate);
    }
}
