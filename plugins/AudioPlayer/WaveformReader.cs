using NAudio.Wave;

namespace CallJot.Playback;

internal static class WaveformReader
{
    internal static double? QuietEnd(float[] first, float[]? second, double length, double position, double threshold, double minimum)
    {
        if (first.Length == 0 || length <= 0 || position < 0 || position >= length) return null;
        double step = length / first.Length;
        int bin = (int)(position / step);
        while (bin < first.Length && first[bin] < threshold && (second == null || second[bin] < threshold)) bin++;
        double end = bin * step;
        return end - position >= minimum ? Math.Max(position, end - .12) : null;
    }
    internal static float[] Read(string path, int bins, CancellationToken token, float[]? right = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bins);
        var extension = Path.GetExtension(path.AsSpan());
        bool compressed = extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase);
        using var file = compressed ? null : File.OpenRead(path);
        try
        {
            token.ThrowIfCancellationRequested();
            using WaveStream reader = file == null
                ? new MediaFoundationReader(path, new() { SingleReaderObject = true })
                : new WaveFileReader(file);
            var format = reader.WaveFormat;
            if (format.SampleRate <= 0 || format.Channels <= 0 || format.BlockAlign <= 0 ||
                format.BlockAlign * 8 != format.BitsPerSample * format.Channels ||
                reader.Length <= 0 || reader.Length % format.BlockAlign != 0)
                throw new InvalidDataException("录音文件为空或音频帧不完整。");

            if (right != null && (right.Length != bins || format.Channels != 2)) throw new InvalidDataException("分轨录音必须含两个声道");
            return ReadPeaks(reader.ToSampleProvider(), reader.Length / format.BlockAlign, bins, compressed, token, right);
        }
        catch (Exception e) when (e is FormatException or EndOfStreamException or System.Runtime.InteropServices.COMException)
        {
            throw new InvalidDataException("无法读取录音文件。", e);
        }
    }

    private static float[] ReadPeaks(ISampleProvider source, long frames, int bins, bool estimatedLength, CancellationToken token, float[]? right)
    {
        int channels = source.WaveFormat.Channels;
        Span<float> buffer = stackalloc float[4096];
        if (channels > buffer.Length) throw new NotSupportedException("录音声道数过多。");
        buffer = buffer[..(buffer.Length / channels * channels)];
        ReadOnlySpan<float> remaining = buffer[..0];
        var peaks = new float[bins];
        long frame = 0;
        for (int bin = 0; bin < bins; bin++)
        {
            token.ThrowIfCancellationRequested();
            // A frame belongs to the bin containing its start time. Round each boundary independently.
            long end = ((bin + 1L) * frames + bins - 1) / bins;
            if (frame == end)
            {
                // A sub-frame bin still covers the preceding frame's audio.
                peaks[bin] = peaks[bin - 1];
                if (right != null) right[bin] = right[bin - 1];
                continue;
            }

            float peak = 0;
            while (frame < end)
            {
                if (remaining.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    int count = source.Read(buffer);
                    // Media Foundation derives length from container duration, which can include encoder padding.
                    if (count == 0 && estimatedLength && frame > 0)
                    {
                        peaks[bin] = MathF.Min(1, peak);
                        return peaks;
                    }
                    if (count == 0 || count % channels != 0) throw new EndOfStreamException();
                    remaining = buffer[..count];
                }

                int take = (int)Math.Min(remaining.Length, (end - frame) * channels);
                for (int i = 0; i < take; i++)
                {
                    float magnitude = MathF.Abs(remaining[i]);
                    if (right != null && (i & 1) != 0)
                    {
                        if (magnitude > right[bin]) right[bin] = Math.Min(1, magnitude);
                    }
                    else if (magnitude > peak) peak = magnitude;
                }
                remaining = remaining[take..];
                frame += take / channels;
            }
            peaks[bin] = MathF.Min(1, peak);
        }
        token.ThrowIfCancellationRequested();
        return peaks;
    }
}
