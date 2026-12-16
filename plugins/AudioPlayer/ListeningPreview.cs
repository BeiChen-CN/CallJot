using NAudio.Wave;

namespace CallJot.Playback;

internal static class ListeningPreview
{
    internal static MemoryStream Render(string path, TimeSpan start, bool split, bool balance, bool clean, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using WaveStream reader = Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path) : Audio.OpusStream.IsOpus(path) ? new Audio.OpusStream(path) : new MediaFoundationReader(path, new() { SingleReaderObject = true });
        var input = reader.ToSampleProvider();
        int channels = input.WaveFormat.Channels, rate = input.WaveFormat.SampleRate;
        if (channels is < 1 or > 2 || rate is < 8000 or > 192000) throw new InvalidDataException("暂不支持该音频格式");
        reader.CurrentTime = start;
        int block = rate / 50 * channels;
        float[] samples = new float[block];
        float[] smoothed = [1, 1];
        var output = new MemoryStream();
        try
        {
            using (var writer = new WaveFileWriter(output, new WaveFormat(rate, 16, channels)))
            {
                for (int frame = 0; frame < 1500; frame++)
                {
                    token.ThrowIfCancellationRequested();
                    int n = input.Read(samples);
                    if (n == 0) break;
                    Process(samples.AsSpan(0, n), channels, split, balance, clean, smoothed);
                    writer.WriteSamples(samples, 0, n);
                }
            }
            output.Position = 0;
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    internal static void Process(Span<float> data, int channels, bool split, bool balance, bool clean, Span<float> gain)
    {
        if (!balance && !clean) return;
        if (clean && split && channels == 2)
        {
            double x = 0, y = 0, xy = 0;
            for (int i = 0; i < data.Length; i += 2)
            {
                x += data[i] * data[i];
                y += data[i+1] * data[i+1];
                xy += data[i] * data[i+1];
            }
            if (x > .001 && xy > 0 && xy * xy > .8 * x * y && y < x)
            {
                float echo = (float)(.85 * xy / x);
                for (int i = 0; i < data.Length; i += 2) data[i+1] -= echo * data[i];
            }
        }
        for (int c = 0; c < channels; c++)
        {
            double energy = 0;
            float peak = 0;
            for (int i = c; i < data.Length; i += channels)
            {
                energy += data[i] * data[i];
                peak = Math.Max(peak, Math.Abs(data[i]));
            }
            float rms = (float)Math.Sqrt(energy * channels / data.Length);
            float target = balance && rms > .012f ? Math.Clamp(.13f / rms, .25f, 3f) : 1;
            gain[c] += (target - gain[c]) * (target < gain[c] ? .4f : .08f);
            float level = gain[c];
            if (clean && (rms < .008f || peak > 9 * rms)) level *= .28f;
            for (int i = c; i < data.Length; i += channels) data[i] = Math.Clamp(data[i] * level, -.98f, .98f);
        }
    }
}
