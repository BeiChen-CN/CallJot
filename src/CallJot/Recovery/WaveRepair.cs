using NAudio.Wave;

namespace CallJot.Recovery;

internal static class WaveRepair
{
    private const int Rate = 48000, Frame = 4;

    // The capture writer leaves both RIFF and data lengths stale until disposal.
    // Verify its format before interpreting any bytes as samples. A fmt chunk may
    // have a zero-length extension, and other chunks are padded to even offsets.
    private static long FindFrames(FileStream input)
    {
        using var reader = new BinaryReader(input, System.Text.Encoding.ASCII, leaveOpen: true);
        if (input.Length < 12 || reader.ReadUInt32() != 0x46464952) return 0; // RIFF
        input.Position += 4;
        if (reader.ReadUInt32() != 0x45564157) return 0; // WAVE
        bool pcm = false;
        while (input.Length - input.Position >= 8)
        {
            uint id = reader.ReadUInt32();
            long size = reader.ReadUInt32();
            if (id == 0x61746164) // data is the final chunk in CallJot captures.
            {
                long available = input.Length - input.Position;
                return pcm ? available - available % Frame : 0;
            }
            long next = input.Position + size + (size & 1);
            if (next > input.Length) return 0;
            if (id == 0x20746D66) // fmt
            {
                if (pcm || size is not (16 or 18) || reader.ReadUInt16() != 1 || reader.ReadUInt16() != 2 ||
                    reader.ReadUInt32() != Rate || reader.ReadUInt32() != Rate * Frame ||
                    reader.ReadUInt16() != Frame || reader.ReadUInt16() != 16 ||
                    (size == 18 && reader.ReadUInt16() != 0)) return 0;
                pcm = true;
            }
            input.Position = next;
        }
        return 0;
    }

    internal static void Join(SortedDictionary<int, string> clips, string destination, List<int> recovered, CancellationToken token)
    {
        var buffer = new byte[81920];
        long total = 0;
        using (var output = new WaveFileWriter(destination, new WaveFormat(Rate, 16, 2)))
        {
            foreach (var (index, path) in clips)
            {
                token.ThrowIfCancellationRequested();
                FileStream source;
                try { source = File.OpenRead(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                using var input = source;
                long remaining = FindFrames(input);
                if (remaining == 0) continue;
                if (total + remaining > uint.MaxValue - 46) throw new IOException("恢复内容超出 WAV 的 4 GB 限制，原分段已保留。");
                total += remaining;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(remaining, buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0, count));
                    output.Write(buffer, 0, count);
                    remaining -= count;
                }
                recovered.Add(index);
            }
        }
        if (total == 0) throw new InvalidDataException("未找到完整音频帧。仅支持声笺录制的 48 kHz 双声道 PCM16，原文件已保留。");

        using var copy = new WaveFileReader(destination);
        if (copy.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, SampleRate: Rate, BitsPerSample: 16, Channels: 2, BlockAlign: Frame }
            || copy.Length != total) throw new InvalidDataException("恢复后的 WAV 格式或时长不符。");
        while (total > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = copy.Read(buffer, 0, (int)Math.Min(total, buffer.Length));
            if (count == 0) throw new InvalidDataException("恢复后的 WAV 数据不完整。");
            total -= count;
        }
    }
}
