using CallJot.Recording;
using CallJot.Settings;
using NAudio.Wave;

namespace CallJot.Audio;

internal sealed class AudioExportSession(IRecordingSession source, RecordingOptions options) : IRecordingSession
{
    private string destination = "", temp = "";
    private Task? stop;
    public event Action<Exception>? Failed { add => source.Failed += value; remove => source.Failed -= value; }
    public event Action<float, float>? Levels { add => source.Levels += value; remove => source.Levels -= value; }

    public async Task StartAsync(int pid, string? microphone, string path, CancellationToken token)
    {
        destination = path;
        temp = path + "." + Guid.NewGuid().ToString("N") + ".capture";
        using (File.Open(temp, FileMode.CreateNew, FileAccess.Write)) { }
        if (source is CallAudioSession capture) capture.Quality.AudioTarget(options.Audio, options.SampleRate, options.Bitrate);
        await source.StartAsync(pid, microphone, temp, token);
    }
    public Task StopAsync() => stop ??= FinishAsync();
    public async ValueTask DisposeAsync() => await source.DisposeAsync();

    private async Task FinishAsync()
    {
        try
        {
            await source.StopAsync();
            await Task.Run(() => Encode(temp, destination, options));
            File.Delete(temp);
        }
        catch (Exception error)
        {
            if (File.Exists(temp))
            {
                if (new FileInfo(temp).Length <= 46) File.Delete(temp);
                else
                {
                    string recovered = destination + ".recovered.wav";
                    if (File.Exists(recovered)) recovered = temp + ".wav";
                    File.Move(temp, recovered);
                    File.WriteAllText(recovered + ".interrupted", "");
                    throw new IOException($"{error.Message} · 已保留 {Path.GetFileName(recovered)}", error);
                }
            }
            throw;
        }
    }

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
