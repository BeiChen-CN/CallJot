using NAudio.Wave;

namespace CallJot.Audio;

internal sealed record PcmSegments(long Frames, Func<long, string> Next);

internal sealed class PcmOutput(Stream stream, bool splitChannels = false, PcmSegments? segments = null) : IDisposable
{
    private readonly float gain = splitChannels ? 1f : .5f;
    private readonly long limit = segments == null ? long.MaxValue : segments.Frames * 2;
    private long fileSamples;
    private Stream current = stream;
    private WaveFileWriter? writer = new(stream, new WaveFormat(48000, 16, 2));
    public long SamplesWritten { get; private set; }

    public void Write(float[] buffer, int count)
    {
        for (int i = 0; i < count; i++) buffer[i] = Math.Clamp(buffer[i] * gain, -1f, 1f);
        int offset = 0;
        while (offset < count)
        {
            // Open the successor only once its first frame arrives, including mid-packet cuts.
            if (fileSamples == limit)
            {
                CloseFile();
                current = new FileStream(segments!.Next(fileSamples / 2), FileMode.Open, FileAccess.Write, FileShare.Read);
                writer = new WaveFileWriter(current, new WaveFormat(48000, 16, 2));
                fileSamples = 0;
            }
            int take = (int)Math.Min(count - offset, limit - fileSamples);
            writer!.WriteSamples(buffer, offset, take);
            offset += take;
            fileSamples += take;
            SamplesWritten += take;
        }
    }

    private void CloseFile()
    {
        var closing = writer;
        writer = null;
        try { closing?.Dispose(); }
        finally { current.Dispose(); }
    }

    public void Dispose() => CloseFile();
}
