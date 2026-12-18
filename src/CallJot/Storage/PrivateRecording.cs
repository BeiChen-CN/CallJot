using System.Security.Cryptography;

namespace CallJot.Storage;

// Either credential unwraps the same random content key. Neither credential is stored by CallJot.
internal static class PrivateRecording
{
    private static ReadOnlySpan<byte> Magic => "CJLOCAL1"u8;
    private const int Salt = 16, Nonce = 12, Key = 32, Tag = 16;
    private const int Slot = Salt + Nonce + Key + Tag;
    private const int Header = 8 + 2 * Slot;

    internal static string NewRecoveryCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    internal static EncryptedArchiveStream Create(FileStream output, string password, string recovery)
    {
        if (password.Length < 12 || string.IsNullOrWhiteSpace(password) || recovery.Length != 48 ||
            !recovery.All(char.IsAsciiHexDigit) || password == recovery)
            throw new ArgumentException("请使用至少 12 个字符的口令，并单独保存恢复码。");
        Span<byte> header = stackalloc byte[Header];
        Magic.CopyTo(header);
        Span<byte> key = stackalloc byte[Key];
        RandomNumberGenerator.Fill(key);
        try
        {
            Wrap(header.Slice(8, Slot), password, key, true);
            Wrap(header[^Slot..], recovery, key, true);
            output.Write(header);
            return new EncryptedArchiveStream(output, key, header, true);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static EncryptedArchiveStream Open(FileStream input, string credential)
    {
        Span<byte> header = stackalloc byte[Header];
        if (string.IsNullOrWhiteSpace(credential)) throw new ArgumentException("请输入口令或恢复码。");
        input.ReadExactly(header);
        if (!header.StartsWith(Magic)) throw new InvalidDataException("无法识别此加密录制。");
        Span<byte> key = stackalloc byte[Key];
        try
        {
            try { Wrap(header.Slice(8, Slot), credential, key, false); }
            catch (AuthenticationTagMismatchException)
            {
                try { Wrap(header[^Slot..], credential, key, false); }
                catch (AuthenticationTagMismatchException e) { throw new InvalidDataException("口令或恢复码不正确，或文件已损坏。", e); }
            }
            return new EncryptedArchiveStream(input, key, header, false);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void Wrap(Span<byte> slot, string credential, Span<byte> contentKey, bool writing)
    {
        if (writing) RandomNumberGenerator.Fill(slot[..(Salt + Nonce)]);
        var nonce = slot.Slice(Salt, Nonce);
        var wrapped = slot.Slice(Salt + Nonce, Key);
        var tag = slot[^Tag..];
        Span<byte> derived = stackalloc byte[Key];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(credential, slot[..Salt], derived, 600000, HashAlgorithmName.SHA256);
            using var cipher = new AesGcm(derived, Tag);
            if (writing) cipher.Encrypt(nonce, contentKey, wrapped, tag, Magic);
            else cipher.Decrypt(nonce, wrapped, tag, contentKey, Magic);
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }
}
