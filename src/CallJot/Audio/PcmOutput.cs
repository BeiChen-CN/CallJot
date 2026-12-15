using NAudio.Wave;

namespace CallJot.Audio;

internal sealed class PcmOutput(Stream stream, bool splitChannels = false) : IDisposable
{
    private readonly float gain = splitChannels ? 1f : .5f;
    private readonly WaveFileWriter writer = new(stream, new WaveFormat(48000, 16, 2));
    public long SamplesWritten { get; private set; }

    public void Write(float[] buffer, int count)
    {
        for (int i = 0; i < count; i++) buffer[i] = Math.Clamp(buffer[i] * gain, -1f, 1f);
        writer.WriteSamples(buffer, 0, count);
        SamplesWritten += count;
    }

    public void Dispose()
    {
        try { writer.Dispose(); }
        finally { stream.Dispose(); }
    }
}
