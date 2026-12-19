using CallJot.Plugins;
using CallJot.Storage;
using NAudio.Dsp;

namespace CallJot.Transcription;

// Anonymous, per-recording clusters. Features never leave the operation or identify a person.
internal static class SpeakerGroups
{
    private sealed record Cluster(string Label, float[] Center);
    private const int MaxGroups = 8;
    private const double MatchDistance = .08, SeparateDistance = .20;
    private static readonly float[] Window = Enumerable.Range(0, 512).Select(i => (float)FastFourierTransform.HammingWindow(i, 512)).ToArray();

    private static double Distance(float[] a, float[] b)
    {
        double dot = 0;
        for (int i = 0; i < a.Length; i++) dot += (double)a[i] * b[i];
        return Math.Clamp(1.0 - dot, 0.0, 2.0);
    }

    private static void UpdateCenter(float[] center, float[] sample, float weight)
    {
        float normSq = 0;
        for (int i = 0; i < center.Length; i++)
        {
            center[i] = center[i] * (1f - weight) + sample[i] * weight;
            normSq += center[i] * center[i];
        }
        float norm = MathF.Sqrt(normSq);
        if (norm > .00001f)
            for (int i = 0; i < center.Length; i++) center[i] /= norm;
    }

    internal static Dictionary<Guid, string> Analyze(RecordingFile file, TranscriptVersion version, CancellationToken token)
    {
        TranscriptQueue.VerifyFile(file);
        if (file.MediaId != version.MediaId || file.RecordingId != version.RecordingId) throw new InvalidDataException("录制已变化");
        if (Settings.NetworkPolicy.IsNetworkPath(file.Path)) throw new IOException("说话人分组仅支持本机文件。");
        using var source = TranscriptionAudio.Open(file.Path);
        var result = new Dictionary<Guid, string>();
        var groups = new List<Cluster>();
        var uncertain = new List<(Guid Id, float[] Center)>(MaxGroups);
        var frame = new Complex[Window.Length];
        var ordered = version.Lines.OrderBy(l => l.StartMs).ToArray();
        long latest = -1;
        float[] samples = new float[16000 * 6];
        for (int i = 0; i < ordered.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = ordered[i];
            var overlaps = line.StartMs < latest || i + 1 < ordered.Length && ordered[i+1].StartMs < line.EndMs;
            latest = Math.Max(line.EndMs, latest);
            if (line.DisplayName != null || line.Channel == SpeechChannel.Microphone) continue;
            result[line.Id] = "未知";
            if (line.Precision != TimingPrecision.Segment || overlaps || line.EndMs - line.StartMs < 1000 || line.EndMs > file.Length?.TotalMilliseconds) continue;
            source.CurrentTime = TimeSpan.FromMilliseconds(line.StartMs);
            var mono = TranscriptionAudio.SpeechSamples(source, line.Channel);
            int n = 0, size = (int)Math.Min(samples.Length, (line.EndMs - line.StartMs) * 16);
            while (n < size)
            {
                int read = mono.Read(samples.AsSpan(n, size - n));
                if (read == 0) break;
                n += read;
            }
            var spectrum = Features(samples.AsSpan(0, n), frame);
            if (spectrum == null) continue;
            double distance = double.MaxValue;
            Cluster? best = null;
            foreach (var group in groups)
            {
                double error = Distance(spectrum, group.Center);
                if (error < distance) { best = group; distance = error; }
            }
            if (distance <= MatchDistance && best != null)
            {
                if (distance <= MatchDistance * .6) UpdateCenter(best.Center, spectrum, .2f);
                result[line.Id] = best.Label;
                continue;
            }
            if (groups.Count >= MaxGroups) continue;
            // A borderline segment stays unknown unless another non-overlapping segment is
            // much closer to it than to any established cluster. Keep only bounded, call-local evidence.
            int peer = -1;
            double closest = MatchDistance / 3;
            for (int j = 0; j < uncertain.Count; j++)
            {
                double error = Distance(spectrum, uncertain[j].Center);
                if (error < closest) { peer = j; closest = error; }
            }
            if (peer < 0 && distance <= SeparateDistance)
            {
                if (uncertain.Count == MaxGroups) uncertain.RemoveAt(0);
                uncertain.Add((line.Id, spectrum));
                continue;
            }
            var groupLabel = $"说话人 {groups.Count + 1}";
            if (peer >= 0)
            {
                var previous = uncertain[peer];
                result[previous.Id] = groupLabel;
                for (int j = 0; j < spectrum.Length; j++) spectrum[j] = (spectrum[j] + previous.Center[j]) * .5f;
                uncertain.RemoveAt(peer);
            }
            groups.Add(new(groupLabel, spectrum));
            result[line.Id] = groupLabel;
        }
        return result;
    }

    private static float[]? Features(ReadOnlySpan<float> samples, Complex[] frame)
    {
        int size = frame.Length;
        var bins = new float[28];
        int voiced = 0;
        for (int start = 0; start + size <= samples.Length; start += 256)
        {
            double power = 0;
            for (int i = 0; i < size; i++)
            {
                float sample = samples[start + i];
                power += sample * sample;
                frame[i].X = sample * Window[i];
                frame[i].Y = 0;
            }
            if (power < .0001 * size) continue;
            FastFourierTransform.FFT(true, 9, frame);
            voiced++;
            for (int i = 3; i < 171; i++)
            {
                float amplitude = MathF.Sqrt(frame[i].X * frame[i].X + frame[i].Y * frame[i].Y);
                float normalized = amplitude / (float)Math.Sqrt(power);
                bins[(i - 3) / 6] += MathF.Log(1f + normalized * 10f);
            }
        }
        if (voiced < 25) return null;
        float mean = bins.Sum() / bins.Length;
        for (int i = 0; i < bins.Length; i++) bins[i] -= mean;
        float norm = MathF.Sqrt(bins.Sum(value => value * value));
        if (norm < .00001f) return null;
        for (int i = 0; i < bins.Length; i++) bins[i] /= norm;
        return bins;
    }
}
