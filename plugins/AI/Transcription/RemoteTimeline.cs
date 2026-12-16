using System.Runtime.InteropServices;
using System.Text.Json;
using CallJot.Plugins;
using NAudio.Wave;
using static CallJot.Transcription.TranscriptionAudio;

namespace CallJot.Transcription;

internal static class RemoteTimeline
{
    internal const int UploadLimit = 20 * 1024 * 1024;
    private const int BytesPerMs = SampleRate * sizeof(short) / 1000;
    private const int WaveHeaderReserve = 128;

    // The WAV backing buffer is reused on the next MoveNext. Consume each request before advancing.
    internal readonly record struct Chunk(SpeechChannel Channel, long StartMs, long EndMs, int OverlapMs,
        ArraySegment<byte> Wave);

    internal static IEnumerable<Chunk> Read(string path, bool split, long waveBudget, Func<bool> hasSegmentTimes,
        IProgress<int>? progress, CancellationToken token, ChunkSession? session = null)
    {
        token.ThrowIfCancellationRequested();
        progress?.Report(0);
        if (waveBudget < WaveHeaderReserve + 32 * BytesPerMs)
            throw new InvalidOperationException("模型名称或提示词过长，无法在上传限制内发送音频。");
        int limitMs = (int)((waveBudget - WaveHeaderReserve) / BytesPerMs);
        int searchMs = Math.Min(16_000, limitMs / 4);
        int contextMs = Math.Min(1000, searchMs / 4);
        int prefix = (limitMs - searchMs) * BytesPerMs;
        int searchBytes = searchMs * BytesPerMs;
        const int block = 8192;
        using var reader = Open(path);
        long estimate = Math.Max(0, EstimatedSamples(reader)) * sizeof(short);
        using var wave = new MemoryStream((int)Math.Min(waveBudget, estimate + block));
        // Keep only the cut search window, one lookahead sample and any overlap outside the outgoing WAV.
        int window = searchBytes + contextMs * BytesPerMs + sizeof(short);
        var buffer = new byte[estimate < prefix ? block : Math.Max(block, window)];
        int tracks = split ? 2 : 1;
        int percent = 0;
        for (int track = 0; track < tracks; track++)
        {
            if (track != 0) reader.Position = 0;
            var channel = !split ? SpeechChannel.Mixed : track == 0 ? SpeechChannel.Remote : SpeechChannel.Microphone;
            var source = SpeechSamples(reader, channel, session?.Normalize == true, session?.Denoise == true).ToWaveProvider16();
            long offset = 0;
            int kept = 0, overlapMs = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                wave.SetLength(0);
                int written = kept, tail = 0, cut = 0;
                bool silent = true;
                using (var writer = new WaveFileWriter(wave, source.WaveFormat, null))
                {
                    void Write(int bytes)
                    {
                        var pcm = buffer.AsSpan(0, bytes);
                        if (silent && pcm.ContainsAnyExcept((byte)0)) silent = false;
                        writer.Write(pcm);
                    }

                    if (kept > 0) Write(kept);
                    while (written < prefix)
                    {
                        token.ThrowIfCancellationRequested();
                        int read = source.Read(buffer.AsSpan(0, Math.Min(block, prefix - written)));
                        if (read == 0) break;
                        Write(read);
                        written += read;
                        if (estimate <= 0) continue;
                        int next = (int)Math.Min(99, (track * estimate + offset + written) * 100 / (tracks * estimate));
                        if (next > percent) progress?.Report(percent = next);
                    }
                    if (written == prefix)
                    {
                        if (buffer.Length < window) buffer = new byte[window];
                        while (tail < searchBytes + sizeof(short))
                        {
                            token.ThrowIfCancellationRequested();
                            int read = source.Read(buffer.AsSpan(tail, Math.Min(block, searchBytes + sizeof(short) - tail)));
                            if (read == 0) break;
                            tail += read;
                        }
                        cut = tail > searchBytes ? FindCut(buffer.AsSpan(0, searchBytes), contextMs) : tail;
                        Write(cut);
                        written += cut;
                    }
                }
                if (written == 0) throw new InvalidDataException("文件中没有可读取的音频。");
                yield return new Chunk(channel, offset / BytesPerMs, (offset + written + BytesPerMs - 1) / BytesPerMs,
                    overlapMs, silent ? default : new ArraySegment<byte>(wave.GetBuffer(), 0, (int)wave.Length));
                if (tail <= searchBytes) break;

                // Text-only APIs cannot tell an overlap from a genuine repetition. Reuse the saved result
                // on resume to reconstruct exactly the same next boundary without uploading the chunk again.
                overlapMs = hasSegmentTimes() ? contextMs : 0;
                int advance = cut - overlapMs * BytesPerMs;
                kept = tail - advance;
                buffer.AsSpan(advance, kept).CopyTo(buffer);
                offset += written - overlapMs * BytesPerMs;
            }
        }
    }

    private static int FindCut(ReadOnlySpan<byte> pcm, int contextMs)
    {
        int radius = Math.Min(100, contextMs / 2) * BytesPerMs;
        int cut = pcm.Length;
        long minimum = long.MaxValue;
        for (int center = pcm.Length - radius; center >= contextMs * BytesPerMs; center -= radius)
        {
            long energy = 0;
            foreach (short sample in MemoryMarshal.Cast<byte, short>(pcm.Slice(center - radius, 2 * radius)))
                energy += sample * sample;
            if (energy >= minimum) continue;
            minimum = energy;
            if (energy == 0) return center;
            // Continuous speech with no quiet window uses the full budget.
            if (energy < 2L * radius / sizeof(short) * 128 * 128) cut = center;
        }
        return cut;
    }

    internal static TranscriptLine[] Parse(JsonElement root, Chunk chunk)
    {
        const string incompatible = "服务缺少预期的识别结果，请检查接口是否兼容 OpenAI。";
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
            throw new InvalidDataException(incompatible);
        if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            var lines = new List<TranscriptLine>();
            bool valid = true;
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object || !segment.TryGetProperty("text", out var text) ||
                    text.ValueKind != JsonValueKind.String)
                {
                    valid = false;
                    break;
                }
                var value = text.GetString()!.Trim();
                if (value.Length == 0) continue;
                if (!Time(segment, "start", chunk, out long start) || !Time(segment, "end", chunk, out long end) || end <= start)
                {
                    valid = false;
                    break;
                }
                lines.Add(new(start, end, value, chunk.Channel, TimingPrecision.Segment));
            }
            if (valid && lines.Count != 0) return lines.OrderBy(line => line.StartMs).ToArray();
            if (valid && !root.TryGetProperty("text", out _)) return [];
        }
        if (!root.TryGetProperty("text", out var transcript) || transcript.ValueKind != JsonValueKind.String)
            throw new InvalidDataException(incompatible);
        var plain = transcript.GetString()!.Trim();
        return plain.Length == 0 ? [] : [new(chunk.StartMs, chunk.EndMs, plain, chunk.Channel, TimingPrecision.Chunk)];
    }

    private static bool Time(JsonElement segment, string name, Chunk chunk, out long ms)
    {
        ms = 0;
        if (!segment.TryGetProperty(name, out var time) || time.ValueKind != JsonValueKind.Number ||
            !time.TryGetDouble(out double seconds) || !double.IsFinite(seconds)) return false;
        ms = chunk.StartMs + (long)Math.Clamp(Math.Round(seconds * 1000), 0, chunk.EndMs - chunk.StartMs);
        return true;
    }

    internal static void Append(List<TranscriptLine> result, int previousStart, TranscriptLine[] lines, Chunk chunk)
    {
        // Match each occurrence at most once, only across the actual audio shared with the previous request.
        int cursor = previousStart, previousEnd = result.Count;
        foreach (var line in lines)
        {
            bool duplicate = false;
            if (chunk.OverlapMs > 0 && line.StartMs < chunk.StartMs + chunk.OverlapMs && line.Precision == TimingPrecision.Segment)
            {
                while (cursor < previousEnd && result[cursor].EndMs <= line.StartMs) cursor++;
                for (int i = cursor; i < previousEnd && result[i].StartMs < line.EndMs; i++)
                {
                    var old = result[i];
                    if (old.Channel != line.Channel || old.Precision != TimingPrecision.Segment || old.Text != line.Text) continue;
                    long shared = Math.Min(old.EndMs, line.EndMs) - Math.Max(old.StartMs, line.StartMs);
                    if (shared * 2 < Math.Min(old.EndMs - old.StartMs, line.EndMs - line.StartMs)) continue;
                    if (line.StartMs < old.StartMs || line.EndMs > old.EndMs)
                        result[i] = old with { StartMs = Math.Min(old.StartMs, line.StartMs), EndMs = Math.Max(old.EndMs, line.EndMs) };
                    cursor = i + 1;
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) result.Add(line);
        }
    }
}
