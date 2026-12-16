using System.Runtime.InteropServices;
using CallJot.Plugins;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CallJot.Transcription;

internal static class TranscriptionAudio
{
    internal const int SampleRate = 16_000;

    internal static WaveStream Open(string path)
    {
        // AudioFileReader uses Media Foundation's audio stream for compressed media and video.
        try { return Audio.OpusStream.IsOpus(path) ? new Audio.OpusStream(path) : new AudioFileReader(path); }
        catch (COMException error)
        {
            throw new InvalidDataException("无法读取音轨，请检查文件是否包含音频及系统解码器是否可用。", error);
        }
    }

    internal static long EstimatedSamples(WaveStream reader) =>
        reader.Length / reader.WaveFormat.BlockAlign * SampleRate / reader.WaveFormat.SampleRate;

    internal static ISampleProvider SpeechSamples(WaveStream reader, SpeechChannel channel = SpeechChannel.Mixed,
        bool normalize = false, bool denoise = false)
    {
        var channels = reader.WaveFormat.Channels;
        ISampleProvider mono = reader as ISampleProvider ?? reader.ToSampleProvider();
        if (channel != SpeechChannel.Mixed)
        {
            if (channels != 2) throw new InvalidDataException("分轨录音需要双声道音频，请检查文件与分轨信息。");
            var weights = new float[2, 1];
            weights[channel == SpeechChannel.Remote ? 0 : 1, 0] = 1;
            mono = new ChannelMixerSampleProvider(mono, weights);
        }
        else if (channels == 2) mono = mono.ToMono();
        else if (channels > 2)
        {
            var weights = new float[channels, 1];
            for (int i = 0; i < channels; i++) weights[i, 0] = 1f / channels;
            mono = new ChannelMixerSampleProvider(mono, weights);
        }
        if (mono.WaveFormat.SampleRate != SampleRate) mono = new WdlResamplingSampleProvider(mono, SampleRate);
        return normalize || denoise ? new SpeechFilter(mono, normalize, denoise) : mono;
    }

    private sealed class SpeechFilter(ISampleProvider source, bool balance, bool reduceNoise) : ISampleProvider
    {
        private float last, filtered, power, gain = 1;
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(Span<float> buffer)
        {
            int count = source.Read(buffer);
            foreach (ref float sample in buffer[..count])
            {
                if (reduceNoise)
                {
                    filtered = .97f * (filtered + sample - last);
                    last = sample;
                    sample = filtered;
                }
                if (balance)
                {
                    power += .001f * (sample * sample - power);
                    float target = power < .000004f ? 1 : Math.Clamp(.13f / MathF.Sqrt(power), .3f, 3f);
                    gain += (target < gain ? .002f : .0002f) * (target - gain);
                    sample *= gain;
                }
                sample = Math.Clamp(sample, -1f, 1f);
            }
            return count;
        }
    }
}
