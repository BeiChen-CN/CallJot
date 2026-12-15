using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace CallJot.Plugins;

internal enum ExtensionId { AudioPlayer, VideoPlayer, AI }

internal sealed class PluginCatalog
{
    private readonly string root, hashes;
    private const int MaxDownload = 64 * 1024 * 1024;
    private static readonly HttpClient Downloads = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<ExtensionId, object> instances = [];
    internal PluginCatalog(string? folder = null, string? catalog = null)
    {
        root = folder ?? Path.Combine(Settings.UserPaths.Data, "Plugins", Updates.Current.ToString(3));
        hashes = catalog ?? Path.Combine(AppContext.BaseDirectory, "plugins.sha256");
        foreach (var id in Enum.GetValues<ExtensionId>())
            if (!Installed(id)) ClearCache(id);
    }

    internal static string Package(ExtensionId id) => $"CallJot.{id}.zip";
    private string InstalledPath(ExtensionId id) => Path.Combine(root, Package(id));
    internal bool Installed(ExtensionId id) => File.Exists(InstalledPath(id));
    internal bool IsActive(ExtensionId id, object? plugin) => instances.TryGetValue(id, out var loaded) && ReferenceEquals(loaded, plugin);
    internal void Forget(ExtensionId id) => instances.Remove(id);
    internal static string Name(ExtensionId id) => id switch
    {
        ExtensionId.AudioPlayer => "音频播放器", ExtensionId.VideoPlayer => "视频播放器", _ => "AI 转写"
    };
    private string ExpectedDigest(ExtensionId id)
    {
        if (!File.Exists(hashes)) throw new InvalidDataException("缺少插件校验清单，请使用完整的主程序目录。");
        var package = Package(id);
        var expected = File.ReadLines(hashes).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .SingleOrDefault(pair => pair.Length == 2 && pair[1] == package);
        if (expected == null || expected[0].Length != 64) throw new InvalidDataException("当前主程序缺少插件校验信息。");
        return expected[0];
    }

    private void Validate(Stream zip, ExtensionId id)
    {
        var digest = ExpectedDigest(id);
        if (!Convert.ToHexString(SHA256.HashData(zip)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件校验失败，请选择与当前主程序配套的 " + Package(id));
        zip.Position = 0;
    }

    internal async Task DownloadAsync(ExtensionId id, IProgress<int> progress, CancellationToken token, HttpClient? client = null)
    {
        string digest = ExpectedDigest(id);
        using var timeout = Settings.NetworkPolicy.Begin(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        var url = $"{Updates.Repository}/releases/download/v{Updates.Current}/{Package(id)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"CallJot/{Updates.Current}");
        using var response = await (client ?? Downloads).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidDataException($"找不到 v{Updates.Current} 的配套插件，请检查版本或离线安装。");
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length > MaxDownload) throw new InvalidDataException("插件超出大小限制。");
        Directory.CreateDirectory(root);
        string path = InstalledPath(id);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                int previous = -1, count;
                while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (output.Position + count > MaxDownload) throw new InvalidDataException("插件超出大小限制。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    if (length is > 0)
                    {
                        int percent = (int)Math.Min(99, 100 * output.Position / length.Value);
                        if (percent != previous) progress.Report(previous = percent);
                    }
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件校验失败，未安装。请重试或使用配套的本地 ZIP。");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            progress.Report(100);
        }
        finally { File.Delete(temp); }
    }

    internal void Install(ExtensionId id, string file)
    {
        if (Settings.NetworkPolicy.Offline && Settings.NetworkPolicy.IsNetworkPath(file)) throw new IOException("请选择本机插件文件");
        Directory.CreateDirectory(root);
        var path = InstalledPath(id);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = File.OpenRead(file))
            {
                Validate(zip, id);
                using var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
                zip.CopyTo(target);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal void Remove(ExtensionId id)
    {
        if (Installed(id)) File.Delete(InstalledPath(id));
        ClearCache(id);
    }

    private void ClearCache(ExtensionId id)
    {
        // Windows keeps active assemblies locked until exit. Retry remaining cache files on next launch.
        var directory = Path.Combine(root, id.ToString());
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (Path.GetExtension(file) is ".dll" or ".LICENSE" || Path.GetFileName(file) == "LICENSE")
                    File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal T Load<T>(ExtensionId id) where T : class
    {
        if (!Installed(id)) throw new InvalidOperationException("请先安装" + Name(id));
        if (instances.TryGetValue(id, out var instance)) return (T)instance;
        using var file = File.OpenRead(InstalledPath(id));
        Validate(file, id);
        var folder = Path.Combine(root, id.ToString());
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                if (entry.Name == "") continue;
                string target = Path.GetFullPath(Path.Combine(folder, entry.FullName));
                if (!target.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("插件包路径无效");
                if (File.Exists(target))
                {
                    using var original = entry.Open();
                    using var cached = File.OpenRead(target);
                    if (SHA256.HashData(original).SequenceEqual(SHA256.HashData(cached))) continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }
        }
        var context = new PluginContext(folder);
        var assembly = context.LoadFromAssemblyPath(Path.Combine(folder, $"CallJot.{id}.dll"));
        var type = assembly.GetType($"CallJot.Plugins.{id}Plugin", true)!;
        var plugin = Activator.CreateInstance(type, nonPublic: true) as T ?? throw new InvalidDataException("插件接口不兼容");
        instances.Add(id, plugin);
        return plugin;
    }

    private sealed class PluginContext(string folder) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name)
        {
            string path = Path.Combine(folder, name.Name + ".dll");
            return name.Name is "Whisper.net" or "Microsoft.Extensions.AI.Abstractions" && File.Exists(path)
                ? LoadFromAssemblyPath(path) : null;
        }
    }
}
