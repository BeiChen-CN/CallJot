using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;

namespace CallJot.Audio;

// RFC 7845, mapping family 0. Each page holds at most half a second of complete packets.
internal sealed class OggOpusWriter(Stream output)
{
    private const int Frame = 960, PacketsPerPage = 25, MaxPacket = 1275;
    private readonly byte[] header = new byte[27 + (MaxPacket / 255 + 1) * PacketsPerPage];
    private readonly byte[] payload = new byte[MaxPacket * PacketsPerPage];
    private readonly int serial = Random.Shared.Next();
    private int sequence, segments, used;

    static OggOpusWriter() => OpusCodecFactory.AttemptToUseNativeLibrary = false;

    internal void Encode(WaveFileReader wave, int bitrate)
    {
        using var encoder = OpusCodecFactory.CreateEncoder(48000, 2);
        encoder.Bitrate = bitrate;
        encoder.ForceChannels = 2;
        encoder.UseVBR = false;
        int skip = encoder.Lookahead;
        "OpusHead"u8.CopyTo(payload);
        payload[8] = 1;
        payload[9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(10), checked((ushort)skip));
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), 48000);
        // Output gain and mapping family are zero.
        AddPacket(19);
        WritePage(2, 0);
        ReadOnlySpan<byte> tags = "OpusTags\u0007\0\0\0CallJot\0\0\0\0"u8;
        tags.CopyTo(payload);
        AddPacket(tags.Length);
        WritePage(0, 0);

        // Flush the encoder's lookahead, then trim the last page at the original PCM sample count.
        long end = wave.Length / wave.WaveFormat.BlockAlign + skip;
        Span<short> pcm = stackalloc short[Frame * 2];
        Span<byte> bytes = MemoryMarshal.AsBytes(pcm);
        int packets = 0;
        for (long position = 0; position < end; position += Frame)
        {
            int count = (int)Math.Min(bytes.Length, wave.Length - wave.Position);
            wave.ReadExactly(bytes[..count]);
            bytes[count..].Clear();
            int size = encoder.Encode(pcm, Frame, payload.AsSpan(used), MaxPacket);
            if (size <= 0) throw new InvalidDataException("Opus 编码未产生有效数据包。");
            AddPacket(size);
            if (position + Frame >= end) WritePage(4, end);
            else if (++packets == PacketsPerPage)
            {
                WritePage(0, position + Frame);
                packets = 0;
            }
        }
    }

    private void AddPacket(int length)
    {
        used += length;
        while (length >= 255)
        {
            header[27 + segments++] = 255;
            length -= 255;
        }
        header[27 + segments++] = (byte)length;
    }

    private void WritePage(byte flags, long granule)
    {
        var page = header.AsSpan(0, 27 + segments);
        "OggS"u8.CopyTo(page);
        page[5] = flags;
        BinaryPrimitives.WriteInt64LittleEndian(page[6..], granule);
        BinaryPrimitives.WriteInt32LittleEndian(page[14..], serial);
        BinaryPrimitives.WriteInt32LittleEndian(page[18..], sequence++);
        page[22..26].Clear();
        page[26] = (byte)segments;
        var data = payload.AsSpan(0, used);
        BinaryPrimitives.WriteUInt32LittleEndian(page[22..], OpusStream.Crc(OpusStream.Crc(0, page), data));
        output.Write(page);
        output.Write(data);
        used = segments = 0;
    }

}
