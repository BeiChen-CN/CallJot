using System.IO.Compression;
using System.Security.Cryptography;
using CallJot.Settings;
using Whisper.net.LibraryLoader;

namespace CallJot.Transcription;

internal sealed record RuntimePackage(string Id, string Name, RuntimeLibrary Backend, long Size, string Digest)
{
    internal static readonly RuntimePackage[] All =
    [
        new("vulkan", "Vulkan", RuntimeLibrary.Vulkan, 36867136, "25fbea771d8aaffc4588a1d6aa1345a7bbc74912a8ada895d1695bbacfc1135a"),
        new("cuda.windows", "CUDA 13", RuntimeLibrary.Cuda, 142586522, "3b765c9690c114825af1e9fd48e8f2e6f8b798c314d29e27e09640da479dfceb")
    ];
    internal string Url => $"https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.{Id}/1.9.1/whisper.net.runtime.{Id}.1.9.1.nupkg";
    private string Folder(string data) => Path.Combine(data, "Inference", Digest);
    private string Package(string data) => Path.Combine(Folder(data), "runtime.nupkg");
    internal bool Installed(string data) => File.Exists(Package(data));
    internal async Task InstallAsync(string data, string? source, IProgress<long> progress, CancellationToken token)
    {
        if (source != null) NetworkPolicy.RequireLocal(source);
        Directory.CreateDirectory(Folder(data));
        string temp = Package(data) + Guid.NewGuid().ToString("N");
        try
        {
            using var access = source == null ? NetworkPolicy.Begin(token) : null;
            if (access != null) token = access.Token;
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            await using Stream input = source == null ? await client.GetStreamAsync(Url, token) : File.OpenRead(source);
            await using (var output = File.Create(temp))
            {
                byte[] buffer = new byte[81920];
                long reported = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Position + count > Size) throw new InvalidDataException("扩展包大小不符");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    if (output.Position - reported >= 1048576) progress.Report(reported = output.Position);
                }
            }
            using (var file = File.OpenRead(temp)) await VerifyAsync(file, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, Package(data), true);
        }
        finally { File.Delete(temp); }
    }

    private async Task VerifyAsync(FileStream file, CancellationToken token)
    {
        if (file.Length != Size || !(await SHA256.HashDataAsync(file, token)).SequenceEqual(Convert.FromHexString(Digest)))
            throw new InvalidDataException("加速包与 Whisper.net 1.9.1 官方文件不符");
    }

    internal async Task PrepareAsync(string data, string library, CancellationToken token)
    {
        using var file = File.OpenRead(Package(data));
        await VerifyAsync(file, token);
        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        string root = Path.Combine(library, "runtimes", Backend == RuntimeLibrary.Cuda ? "cuda" : "vulkan", "win-x64");
        Directory.CreateDirectory(root);
        foreach (var entry in archive.Entries.Where(e => e.FullName == "build/win-x64/" + e.Name && e.Name.EndsWith(".dll", StringComparison.Ordinal)))
        {
            token.ThrowIfCancellationRequested();
            string target = Path.Combine(root, entry.Name);
            using var original = entry.Open();
            if (File.Exists(target))
            {
                using var local = File.OpenRead(target);
                if (local.Length == entry.Length)
                {
                    var expected = await SHA256.HashDataAsync(original, token);
                    if ((await SHA256.HashDataAsync(local, token)).SequenceEqual(expected)) continue;
                }
            }
            entry.ExtractToFile(target, true);
        }
    }
}
