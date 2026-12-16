using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CallJot.Settings;

internal sealed record SiyuanSettings
{
    public string Endpoint { get; init; } = "http://127.0.0.1:6806";
    public string Notebook { get; init; } = "";
    public string? EncryptedToken { get; init; }

    // Check the original spelling too. Uri normalizes aliases such as 127.1 and integer hosts.
    private static bool Local(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host is "127.0.0.1" or "[::1]" &&
        uri.Port > 0 && address == $"http://{uri.Host}:{uri.Port}";

    private static bool NotebookId(string? id) => id is { Length: 22 } && Regex.IsMatch(id, @"\A[0-9]{14}-[0-9a-z]{7}\z");

    internal bool Valid
    {
        get
        {
            if (!Local(Endpoint)) return false;
            if (EncryptedToken == null) return Notebook == "" || NotebookId(Notebook);
            if (!NotebookId(Notebook)) return false;
            try { CryptographicOperations.ZeroMemory(Decrypt()); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal SiyuanSettings Edit(string address, string notebook, string token)
    {
        address = address.Trim().TrimEnd('/');
        notebook = notebook.Trim();
        if (!Local(address)) throw new ArgumentException("只接受 http://127.0.0.1:端口 或 http://[::1]:端口，不含路径和参数。");
        if (!NotebookId(notebook)) throw new ArgumentException("请输入思源笔记本 ID，例如 20210817205410-2kvfpfn。");
        if (token.Length == 0)
        {
            if (EncryptedToken == null) throw new ArgumentException("请输入思源 API 令牌。");
            if (address != Endpoint || notebook != Notebook) throw new ArgumentException("更换地址或笔记本后，请重新输入令牌。");
            return this;
        }
        if (token.Length > 1024 || token.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("令牌限 1024 个可见 ASCII 字符，不含空格、换行。");
        var settings = new SiyuanSettings { Endpoint = address, Notebook = notebook };
        var bytes = Encoding.ASCII.GetBytes(token);
        try
        {
            var cipher = ProtectedData.Protect(bytes, settings.Entropy(), DataProtectionScope.CurrentUser);
            return settings with { EncryptedToken = Convert.ToBase64String(cipher) };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal SiyuanSettings ForgetToken() => this with { EncryptedToken = null };
    private byte[] Entropy() => Encoding.ASCII.GetBytes($"CallJot/Siyuan/{Endpoint}/{Notebook}");

    private byte[] Decrypt()
    {
        if (EncryptedToken is not { Length: > 0 and <= 8192 } || !Local(Endpoint) || !NotebookId(Notebook))
            throw new InvalidOperationException("请先设置本机思源地址、笔记本和令牌。");
        try
        {
            return ProtectedData.Unprotect(Convert.FromBase64String(EncryptedToken), Entropy(), DataProtectionScope.CurrentUser);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            throw new InvalidOperationException("无法解密思源令牌，请重新输入。");
        }
    }

    internal string ReadToken()
    {
        var bytes = Decrypt();
        try { return Encoding.ASCII.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public override string ToString() => "SiyuanSettings";
}
