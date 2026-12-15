using System.Reflection;
using System.Security.Cryptography;

namespace CallJot.Transcription;

internal static class WhisperModel
{
    private const string FileName = "ggml-base.bin";
    private static readonly string Cached = Path.Combine(Settings.UserPaths.Data, "Models", FileName);
    private static readonly string Bundled = Path.Combine(AppContext.BaseDirectory, "Models", FileName);
    internal static string? Find() => File.Exists(Cached) ? Cached : File.Exists(Bundled) ? Bundled : null;

    private static string Metadata(string key) => typeof(WhisperModel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == key).Value!;

    internal static async Task<bool> VerifyAsync(CancellationToken cancellationToken)
    {
        await using var file = new FileStream(Find() ?? Cached, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = await SHA256.HashDataAsync(file, cancellationToken);
        return Convert.ToHexString(digest).Equals(Metadata("WhisperSha256"), StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task ImportAsync(string path, IProgress<long> progress, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        await InstallAsync(stream, Cached, Metadata("WhisperSha256"), progress, token);
    }

    internal static async Task DownloadAsync(IProgress<long> progress, CancellationToken cancellationToken, bool mirror)
    {
        string url = Metadata("WhisperUrl");
        if (mirror) url = url.Replace("https://huggingface.co/", "https://hf-mirror.com/", StringComparison.Ordinal);
        using var client = new HttpClient();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await InstallAsync(stream, Cached, Metadata("WhisperSha256"), progress, cancellationToken);
    }

    internal static async Task InstallAsync(Stream source, string destination, string expectedHash,
        IProgress<long> progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                long last = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    if (output.Position - last >= 1024 * 1024) progress.Report(last = output.Position);
                }
            }
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模型校验失败，请重新下载。");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, destination, true);
        }
        finally { File.Delete(partial); }
    }
}
