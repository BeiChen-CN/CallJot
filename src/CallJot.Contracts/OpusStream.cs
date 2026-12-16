using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;

namespace CallJot.Audio;

// Mapping family 0 (mono/stereo). Keep page offsets, never a second copy of a whole call.
internal sealed class OpusStream : WaveStream
{
    private readonly FileStream file;
    private readonly IOpusDecoder decoder;
    private readonly List<(long Offset, long Start)> pages = [];
    private readonly byte[] header = new byte[282], payload = new byte[255 * 255];
    private readonly short[] pcm = new short[5760 * 2];
    private int packet, lacing, unread, skip;
    private long decoded, position;
    private uint serial;
    private static readonly uint[] Table = BuildTable();
    public override WaveFormat WaveFormat { get; }
    public override long Length { get; }
    private int FrameBytes => WaveFormat.BlockAlign;
    internal static bool IsOpus(string path) => Path.GetExtension(path).Equals(".opus", StringComparison.OrdinalIgnoreCase);

    static OpusStream() => OpusCodecFactory.AttemptToUseNativeLibrary = false;
    internal OpusStream(string path)
    {
        file = File.OpenRead(path);
        try
        {
            int size = ReadPage();
            if (size < 19 || !payload.AsSpan(0, 8).SequenceEqual("OpusHead"u8) || payload[8] != 1 ||
                payload[9] is not (1 or 2) || payload[18] != 0 || header[5] != 2) throw Invalid();
            WaveFormat = new WaveFormat(48000, 16, payload[9]);
            skip = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(10));
            int gain = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(16));
            if (ReadPage() < 8 || !payload.AsSpan(0, 8).SequenceEqual("OpusTags"u8)) throw Invalid();
            long frames = 0;
            int sequence = 2;
            while (file.Position < file.Length)
            {
                long offset = file.Position;
                ReadPage();
                if (BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(18)) != sequence++) throw Invalid();
                var end = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(6));
                if (end <= frames || end - frames > header[26] * 5760L) throw Invalid();
                pages.Add((offset, frames));
                frames = end;
                if ((header[5] & 4) != 0) break;
            }
            if ((header[5] & 4) == 0 || file.Position != file.Length || frames <= skip) throw Invalid();
            Length = checked((frames - skip) * FrameBytes);
            decoder = OpusCodecFactory.CreateDecoder(48000, WaveFormat.Channels);
            decoder.Gain = gain;
            Reset(0);
        }
        catch { file.Dispose(); throw; }
    }

    private static InvalidDataException Invalid() => new("Ogg Opus 文件损坏或不支持此声道映射、跨页包或多流容器。");
    private int ReadPage()
    {
        file.ReadExactly(header.AsSpan(0, 27));
        if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0 || (header[5] & 1) != 0 || header[26] == 0) throw Invalid();
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14));
        if (file.Position == 27) serial = id;
        if (serial != id) throw Invalid();
        var sizes = header.AsSpan(27, header[26]);
        file.ReadExactly(sizes);
        if (sizes[^1] == 255) throw Invalid();
        int size = 0;
        foreach (var n in sizes) size += n;
        var data = payload.AsSpan(0, size);
        file.ReadExactly(data);
        uint expected = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(22));
        header.AsSpan(22, 4).Clear();
        if (Crc(Crc(0, header.AsSpan(0, 27 + sizes.Length)), data) != expected) throw Invalid();
        packet = lacing = 0;
        return size;
    }
    private void Reset(long target)
    {
        long seekFrame = target / FrameBytes + skip;
        int lo = 0, hi = pages.Count;
        while (lo + 1 < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (pages[mid].Start <= seekFrame - 3840) lo = mid; else hi = mid;
        }
        file.Position = pages[lo].Offset;
        decoder.ResetState();
        position = target;
        decoded = (pages[lo].Start - skip) * FrameBytes;
        unread = 0;
        lacing = header[26];
    }
    public override long Position
    {
        get => position;
        set
        {
            if (value < 0 || value > Length) throw new ArgumentOutOfRangeException(nameof(value));
            if (position != value) Reset(value);
        }
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        int copied = 0;
        while (copied < buffer.Length && position < Length)
        {
            if (unread == 0)
            {
                if (lacing == header[26]) ReadPage();
                int size = 0;
                byte piece;
                do { size += piece = header[27 + lacing++]; } while (piece == 255);
                if (size == 0) throw Invalid();
                int samples;
                try { samples = decoder.Decode(payload.AsSpan(packet, size), pcm.AsSpan(), 5760); }
                catch (OpusException error) { throw new InvalidDataException("Opus 音频包无效。", error); }
                packet += size;
                if (samples <= 0) throw Invalid();
                decoded += samples * FrameBytes;
                if (decoded <= position) continue;
                unread = samples * FrameBytes;
            }
            int start = unread - checked((int)(decoded - position));
            int count = (int)Math.Min(Math.Min(decoded, Length) - position, buffer.Length - copied);
            MemoryMarshal.AsBytes(pcm.AsSpan()).Slice(start, count).CopyTo(buffer[copied..]);
            copied += count;
            position += count;
            if (position == decoded) unread = 0;
        }
        return copied;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { decoder.Dispose(); file.Dispose(); }
        base.Dispose(disposing);
    }
    internal static uint Crc(uint sum, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) sum = (sum << 8) ^ Table[(sum >> 24) ^ b];
        return sum;
    }
    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i << 24;
            for (int bit = 0; bit < 8; bit++) value = (value << 1) ^ ((value & 0x80000000) == 0 ? 0u : 0x04c11db7u);
            table[i] = value;
        }
        return table;
    }
}
