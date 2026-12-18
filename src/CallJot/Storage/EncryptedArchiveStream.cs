using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CallJot.Storage;

// Fixed-size authenticated blocks allow ZipArchive to seek without a decrypted temporary ZIP.
internal sealed class EncryptedArchiveStream : Stream
{
    private const int Block = 262144, Tag = 16, Header = 24;
    private readonly FileStream file;
    private readonly long origin;
    private readonly bool writing;
    private readonly AesGcm cipher;
    private readonly byte[] plain = new byte[Block];
    private readonly byte[] sealedBlock = new byte[Block + Tag];
    private readonly byte[] header;
    private long position, length, cached = -1;
    private int buffered;
    private bool disposed;

    internal EncryptedArchiveStream(FileStream file, string password, bool writing)
    {
        this.file = file;
        header = new byte[Header];
        this.writing = writing;
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("请输入备份口令。");
        if (writing)
        {
            "CJVAULT1"u8.CopyTo(header);
            RandomNumberGenerator.Fill(header.AsSpan(8));
            file.Write(header);
        }
        else
        {
            file.ReadExactly(header);
            if (!header.AsSpan(0, 8).SequenceEqual("CJVAULT1"u8)) throw new InvalidDataException("不支持的加密备份。");
        }
        origin = file.Position;
        Span<byte> key = stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, header.AsSpan(8), key, 600000, HashAlgorithmName.SHA256);
            cipher = new AesGcm(key, Tag);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        if (!writing) AuthenticateEnd();
    }

    internal EncryptedArchiveStream(FileStream file, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData, bool writing)
    {
        this.file = file;
        this.writing = writing;
        origin = file.Position;
        header = associatedData.ToArray();
        cipher = new AesGcm(key, Tag);
        if (!writing) AuthenticateEnd();
    }

    private void AuthenticateEnd()
    {
        try
        {
            long payload = file.Length - origin;
            long last = payload % (Block + Tag);
            if (last < Tag) throw new InvalidDataException("加密文件不完整。");
            length = payload / (Block + Tag) * Block + last - Tag;
            LoadBlock(length / Block);
        }
        catch { cipher.Dispose(); throw; }
    }

    private static void Nonce(Span<byte> value, long index, bool final)
    {
        BinaryPrimitives.WriteInt64LittleEndian(value, index);
        BinaryPrimitives.WriteInt32LittleEndian(value[8..], final ? 1 : 0);
    }

    private void LoadBlock(long index)
    {
        if (cached == index) return;
        int size = (int)Math.Min(Block, length - index * Block);
        file.Position = origin + index * (Block + Tag);
        file.ReadExactly(sealedBlock.AsSpan(0, size + Tag));
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, index, size < Block);
        try { cipher.Decrypt(nonce, sealedBlock.AsSpan(0, size), sealedBlock.AsSpan(size, Tag), plain.AsSpan(0, size), header); }
        catch (AuthenticationTagMismatchException error) { throw new InvalidDataException("口令错误或加密备份已被修改。", error); }
        cached = index;
    }

    private void Seal(bool final)
    {
        Span<byte> nonce = stackalloc byte[12];
        Nonce(nonce, (position - buffered) / Block, final);
        cipher.Encrypt(nonce, plain.AsSpan(0, buffered), sealedBlock.AsSpan(0, buffered), sealedBlock.AsSpan(buffered, Tag), header);
        file.Write(sealedBlock.AsSpan(0, buffered + Tag));
        buffered = 0;
    }

    public override bool CanRead => !writing && !disposed;
    public override bool CanWrite => writing && !disposed;
    public override bool CanSeek => CanRead;
    public override long Length => writing ? position : length;
    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    public override void Flush() => file.Flush();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!CanSeek) throw new NotSupportedException();
        long next = checked(offset + (origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)) }));
        if (next < 0 || next > length) throw new IOException("备份读取位置越界。");
        return position = next;
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (!CanRead) throw new NotSupportedException();
        int total = 0;
        while (total < buffer.Length && position < length)
        {
            LoadBlock(position / Block);
            int offset = (int)(position % Block);
            int n = (int)Math.Min(length - position, Math.Min(Block - offset, buffer.Length - total));
            plain.AsSpan(offset, n).CopyTo(buffer[total..]);
            total += n;
            position += n;
        }
        return total;
    }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!CanWrite) throw new NotSupportedException();
        while (!buffer.IsEmpty)
        {
            int n = Math.Min(buffer.Length, Block - buffered);
            buffer[..n].CopyTo(plain.AsSpan(buffered));
            buffer = buffer[n..];
            buffered += n;
            position += n;
            if (buffered == Block) Seal(false);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            try { if (writing) Seal(true); }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                cipher.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
