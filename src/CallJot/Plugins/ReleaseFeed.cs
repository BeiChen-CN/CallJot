using System.Security.Cryptography;
using System.Text.Json;
using CallJot.Settings;

namespace CallJot.Plugins;

internal sealed record ReleaseAsset(string Name, long Size, string Sha256, string Architecture,
    Version? PluginVersion = null, int ApiMin = 0, int ApiMax = 0, Version? MinimumHost = null, string? Capability = null);
internal sealed record ReleaseIndex(Version Version, string Notes, ReleaseAsset[] Assets)
{
    [System.Text.Json.Serialization.JsonIgnore] internal byte[] Proof { get; init; } = [];
    public bool Preview { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal string Tag => $"v{Version}" + (Preview ? "-preview" : "");
    public Version? WeixinClient { get; init; }
    public JsonElement? WeixinRules { get; init; }
}
internal sealed record SignedIndex(string Key, string Payload, string Signature);

internal static class ReleaseFeed
{
    internal const string IndexName = "release-index.json";
    private const int MaxIndex = 256 * 1024;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxIndex };
    private static readonly JsonSerializerOptions Options = new() { AllowDuplicateProperties = false, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, MaxDepth = 8 };

    private static string TrustedKey(string key)
    {
        // Ship a second embedded public key in a bridge release before changing the active signer.
        if (key.Length is < 2 or > 8 || key[0] != 'v' || !key.Skip(1).All(char.IsAsciiDigit))
            throw new InvalidDataException("无效的签名密钥编号。");
        using var stream = typeof(ReleaseFeed).Assembly.GetManifestResourceStream($"CallJot.Keys.{key}.pub")
            ?? throw new InvalidDataException("未知的签名密钥，请更新主程序。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static ReleaseIndex Verify(byte[] document, Func<string,string>? trust = null)
    {
        if (document.Length > MaxIndex) throw new InvalidDataException("发布清单过大。");
        try
        {
            var envelope = JsonSerializer.Deserialize<SignedIndex>(document, Options) ?? throw new InvalidDataException("缺少签名。");
            using var signer = ECDsa.Create();
            signer.ImportFromPem((trust ?? TrustedKey)(envelope.Key));
            var data = Convert.FromBase64String(envelope.Payload);
            if (!signer.VerifyData(data, Convert.FromBase64String(envelope.Signature), HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence)) throw new InvalidDataException("签名无效，拒绝安装。");
            var release = JsonSerializer.Deserialize<ReleaseIndex>(data, Options) ?? throw new InvalidDataException("发布清单为空。");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in release.Assets)
            {
                if (item == null || item.Architecture != "x64" || item.Size <= 0 || item.Size > 1024L * 1024 * 1024 ||
                    !names.Add(item.Name) || !item.Name.StartsWith("CallJot", StringComparison.Ordinal) ||
                    item.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) ||
                    item.Sha256.Length != 64 || !item.Sha256.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("发布清单包含不兼容或重复的文件。");
            }
            return release with { Proof = document };
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or ArgumentException)
        {
            throw new InvalidDataException("发布签名或清单格式错误。", ex);
        }
    }

    internal static async Task<ReleaseIndex> LatestAsync(CancellationToken token, bool preview = false)
    {
        using var access = NetworkPolicy.Begin(token);
        var version = preview ? await Updates.LatestPreviewAsync(access.Token) : await Updates.LatestAsync(access.Token);
        string tag = $"v{version}" + (preview ? "-preview" : "");
        var url = $"{Updates.Repository}/releases/download/{tag}/{IndexName}";
        var bytes = await Client.GetByteArrayAsync(url, access.Token).ConfigureAwait(false);
        var verified = Verify(bytes);
        if (verified.Version != version || verified.Preview != preview) throw new InvalidDataException("发布标签、通道与签名版本不一致。");
        return verified;
    }

    internal static async Task DownloadAsync(ReleaseIndex release, ReleaseAsset asset, string destination, IProgress<int> progress,
        CancellationToken token, HttpClient? http = null)
    {
        if (!release.Assets.Contains(asset)) throw new InvalidDataException("附件不在发布清单内。");
        using var access = NetworkPolicy.Begin(token);
        access.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = access.Token;
        string url = $"{Updates.Repository}/releases/download/{release.Tag}/{asset.Name}";
        using var response = await (http ?? Client).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new InvalidDataException("未找到对应的发布包，请检查版本或离线安装。");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long size && size != asset.Size) throw new InvalidDataException("下载大小与签名清单不符。");
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                int previous = -1, count;
                while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    if (output.Position + count > asset.Size) throw new InvalidDataException("文件超出预计大小。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    int percent = (int)Math.Min(99, output.Position * 100 / asset.Size);
                    if (previous != percent) progress.Report(previous = percent);
                }
                if (output.Length != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("发布文件校验失败，已拒绝安装。");
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination);
        }
        finally { File.Delete(temp); }
    }
}
