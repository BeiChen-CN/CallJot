using CallJot.Settings;
using NAudio.Wave;

namespace CallJot.Audio;

internal static class AudioExportSession
{
    internal static void Encode(string input, string path, RecordingOptions options)
    {
        using var wave = new WaveFileReader(input);
        using var converter = wave.WaveFormat.SampleRate == options.SampleRate ? null : new MediaFoundationResampler(wave, options.SampleRate);
        var pcm = (IWaveProvider?)converter ?? wave;
        int rate = options.Bitrate * 1000;
        switch (options.Audio)
        {
            case AudioFormat.Mp3: MediaFoundationEncoder.EncodeToMp3(pcm, path, rate); break;
            case AudioFormat.M4a: MediaFoundationEncoder.EncodeToAac(pcm, path, rate); break;
            default: WaveFileWriter.CreateWaveFile(path, pcm); break;
        }
    }
}
