using CallJot.Audio;
using System.Buffers.Binary;

namespace CallJot.Playback;

// MediaPlayer can seek the PCM container directly without writing a plaintext sidecar.
internal sealed class OpusPlaybackStream : Stream
{
    private readonly OpusStream source;
    private readonly byte[] header = new byte[44];
    private long position;
    internal OpusPlaybackStream(string path)
    {
        source = new(path);
        if (source.Length > uint.MaxValue - 36) { source.Dispose(); throw new InvalidDataException("Opus 回放超过 WAV 容器上限。"); }
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)source.Length + 36);
        "WAVEfmt "u8.CopyTo(header.AsSpan(8));
        header[16] = 16;
        header[20] = 1;
        header[22] = (byte)source.WaveFormat.Channels;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), 48000);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), source.WaveFormat.AverageBytesPerSecond);
        header[32] = (byte)source.WaveFormat.BlockAlign;
        header[34] = 16;
        "data"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), (uint)source.Length);
    }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => header.Length + source.Length;
    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = checked(offset + (origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)) }));
        if (target < 0) throw new IOException("回放位置无效");
        return position = target;
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (position >= Length) return 0;
        int head = 0;
        if (position < header.Length)
        {
            head = Math.Min(header.Length - (int)position, buffer.Length);
            header.AsSpan((int)position, head).CopyTo(buffer);
            position += head;
            if (head == buffer.Length) return head;
        }
        source.Position = position - header.Length;
        int count = source.Read(buffer[head..]);
        position += count;
        return head + count;
    }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }
}
