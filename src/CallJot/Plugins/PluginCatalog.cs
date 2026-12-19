using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

namespace CallJot.Plugins;

internal enum ExtensionId { AudioPlayer, VideoPlayer, AI, StatusAdapter, TextCleanup, Notion, FeishuNotes }

internal sealed class PluginCatalog
{
    private readonly string root, hashes;
    private readonly Func<string, string>? trustedKey;
    private readonly string? legacyRoot;
    private sealed record PluginInfo(string Name, Version PluginVersion, int ApiMin, int ApiMax, string Architecture,
        Version MinimumHost, string Capability);
    private readonly Dictionary<ExtensionId, object> instances = [];
    internal bool Preview { get; }
    internal PluginCatalog(string? folder = null, string? catalog = null, Func<string,string>? trustedKey = null, bool preview = false)
    {
        this.trustedKey = trustedKey;
        Preview = preview;
        legacyRoot = folder == null ? Path.Combine(Settings.UserPaths.Data, "Plugins") : null;
        root = folder ?? Path.Combine(legacyRoot!, $"api-{PluginApi.Version}");
        if (preview) { root = Path.Combine(root, "preview"); legacyRoot = null; }
        hashes = catalog ?? Path.Combine(AppContext.BaseDirectory, "plugins.sha256");
        foreach (var id in Enum.GetValues<ExtensionId>())
            if (!Installed(id)) ClearCache(id);
    }

    internal static string Package(ExtensionId id) => $"CallJot.{id}.zip";
    private string InstalledPath(ExtensionId id) => Path.Combine(root, Package(id));
    internal bool Installed(ExtensionId id) => File.Exists(InstalledPath(id));
    internal bool Enabled(ExtensionId id) => Installed(id) && !File.Exists(InstalledPath(id) + ".disabled");
    internal void SetEnabled(ExtensionId id, bool enabled)
    {
        if (!Installed(id)) throw new InvalidOperationException("插件未安装");
        if (enabled) Inspect(id);
        string marker = InstalledPath(id) + ".disabled";
        if (enabled) File.Delete(marker);
        else File.WriteAllText(marker, "");
    }

    internal List<ExtensionId> LegacyPending()
    {
        if (legacyRoot == null || !Directory.Exists(legacyRoot)) return [];
        var pending = new HashSet<ExtensionId>();
        foreach (var dir in Directory.EnumerateDirectories(legacyRoot))
        {
            if (!Version.TryParse(Path.GetFileName(dir), out _) && !Path.GetFileName(dir).StartsWith("api-", StringComparison.Ordinal)) continue;
            foreach (var id in Enum.GetValues<ExtensionId>())
                if (!Installed(id) && !File.Exists(InstalledPath(id) + ".removed") && File.Exists(Path.Combine(dir, Package(id)))) pending.Add(id);
        }
        return pending.ToList();
    }

    private static string Capability(ExtensionId id) => id switch
    {
        ExtensionId.AudioPlayer => PluginApi.AudioPlayback, ExtensionId.VideoPlayer => PluginApi.VideoPlayback,
        ExtensionId.AI => PluginApi.Transcription, ExtensionId.StatusAdapter => PluginApi.SignalAdapter,
        ExtensionId.Notion => PluginApi.Notion, ExtensionId.FeishuNotes => PluginApi.Feishu,
        ExtensionId.TextCleanup => PluginApi.TextProcessor, _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    internal static ReleaseAsset Compatible(ReleaseIndex index, ExtensionId id)
    {
        var entry = index.Assets.SingleOrDefault(a => a.Name == Package(id));
        if (entry == null || entry.PluginVersion == null || entry.MinimumHost == null || entry.MinimumHost > Updates.Current ||
            entry.Architecture != "x64" || entry.Capability != Capability(id) || !PluginApi.Supports(entry.ApiMin, entry.ApiMax, entry.Capability))
            throw new InvalidDataException($"{Name(id)}不兼容，请先更新主程序。");
        return entry;
    }
    internal bool IsActive(ExtensionId id, object? plugin) => instances.TryGetValue(id, out var loaded) && ReferenceEquals(loaded, plugin);
    internal void Forget(ExtensionId id) => instances.Remove(id);
    internal static string Name(ExtensionId id) => id switch
    {
        ExtensionId.AudioPlayer => "音频播放器", ExtensionId.VideoPlayer => "视频播放器", ExtensionId.AI => "AI 转写",
        ExtensionId.StatusAdapter => "状态适配器", ExtensionId.TextCleanup => "逐字稿空格整理",
        ExtensionId.Notion => "Notion 笔记", ExtensionId.FeishuNotes => "飞书笔记", _ => throw new ArgumentOutOfRangeException(nameof(id))
    };
    internal static string DisplayName(ExtensionId id, bool english) => !english ? Name(id) : id switch
    {
        ExtensionId.AudioPlayer => "Audio Player", ExtensionId.VideoPlayer => "Video Player", ExtensionId.AI => "AI Transcription",
        ExtensionId.StatusAdapter => "Status Adapter", ExtensionId.TextCleanup => "Transcript Cleanup",
        ExtensionId.Notion => "Notion Notes", ExtensionId.FeishuNotes => "Feishu Notes", _ => id.ToString()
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

    private ReleaseAsset Validate(Stream stream, ExtensionId id, byte[]? proof)
    {
        string digest = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        ReleaseAsset? signed = null;
        if (proof != null)
        {
            var index = ReleaseFeed.Verify(proof, trustedKey);
            if (index.Preview != Preview) throw new InvalidDataException("插件发布通道不匹配。");
            signed = Compatible(index, id);
        }
        else if (Preview) throw new InvalidDataException("测试插件需要同目录的测试版签名清单。");
        if (!digest.Equals(signed?.Sha256 ?? ExpectedDigest(id), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件校验失败，请使用可信发布包。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        var manifest = zip.GetEntry("plugin.json");
        if (manifest == null || manifest.Length > 8192 || zip.GetEntry($"CallJot.{id}.dll") == null)
            throw new InvalidDataException("插件缺少清单或主程序集。");
        using var input = manifest.Open();
        var data = JsonSerializer.Deserialize<PluginInfo>(input) ?? throw new InvalidDataException("无效插件清单。");
        var entry = new ReleaseAsset(data.Name, stream.Length, digest, data.Architecture, data.PluginVersion, data.ApiMin, data.ApiMax,
            data.MinimumHost, data.Capability);
        if (signed != null && (entry with { Sha256 = signed.Sha256 }) != signed)
            throw new InvalidDataException("插件与签名描述不匹配。");
        return Compatible(new(Updates.Current, "", [entry]), id);
    }

    private byte[]? StoredProof(ExtensionId id)
    {
        string path = InstalledPath(id) + ".signed";
        return File.Exists(path) ? ReadProof(path) : null;
    }

    private static byte[] ReadProof(string path)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("发布清单过大");
        return File.ReadAllBytes(path);
    }

    internal ReleaseAsset Inspect(ExtensionId id)
    {
        using var zip = File.OpenRead(InstalledPath(id));
        return Validate(zip, id, StoredProof(id));
    }

    internal async Task DownloadAsync(ExtensionId id, IProgress<int> progress, CancellationToken token,
        HttpClient? client = null, ReleaseIndex? release = null)
    {
        using var online = Settings.NetworkPolicy.Begin(token);
        var index = release ?? await ReleaseFeed.LatestAsync(online.Token, Preview).ConfigureAwait(false);
        var verified = ReleaseFeed.Verify(index.Proof, trustedKey);
        if (verified.Preview != Preview) throw new InvalidDataException("插件发布通道不匹配。");
        var asset = Compatible(verified, id);
        Directory.CreateDirectory(root);
        string temp = InstalledPath(id) + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await ReleaseFeed.DownloadAsync(verified, asset, temp, progress, online.Token, client).ConfigureAwait(false);
            online.Token.ThrowIfCancellationRequested();
            Activate(id, temp, verified.Proof);
            progress.Report(100);
        }
        finally { File.Delete(temp); }
    }

    internal void Install(ExtensionId id, string file)
    {
        Settings.NetworkPolicy.RequireLocal(file);
        Directory.CreateDirectory(root);
        var temp = InstalledPath(id) + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string index = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, ReleaseFeed.IndexName);
            var proof = File.Exists(index) ? ReadProof(index) : null;
            File.Copy(file, temp);
            Activate(id, temp, proof);
        }
        finally { File.Delete(temp); }
    }

    private void Activate(ExtensionId id, string temp, byte[]? proof)
    {
        using (var zip = File.OpenRead(temp)) Validate(zip, id, proof);
        string path = InstalledPath(id);
        string signature = path + ".signed";
        var previous = StoredProof(id);
        try
        {
            if (proof != null) File.WriteAllBytes(signature, proof);
            else File.Delete(signature);
            File.Move(temp, path, true);
        }
        catch
        {
            if (previous != null) File.WriteAllBytes(signature, previous);
            else File.Delete(signature);
            throw;
        }
        File.Delete(path + ".removed");
    }

    internal void Remove(ExtensionId id)
    {
        string path = InstalledPath(id);
        File.WriteAllText(path + ".removed", "");
        File.Delete(path);
        File.Delete(path + ".disabled");
        File.Delete(path + ".signed");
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

    internal T Load<T>(ExtensionId id, IPluginServices? services = null) where T : class
    {
        if (!Enabled(id)) throw new InvalidOperationException("请先安装并启用" + Name(id));
        if (instances.TryGetValue(id, out var instance)) return (T)instance;
        using var file = File.OpenRead(InstalledPath(id));
        var version = Validate(file, id, StoredProof(id));
        file.Position = 0;
        var folder = Path.Combine(root, id.ToString(), version.Sha256);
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
        string path = Path.Combine(folder, $"CallJot.{id}.dll");
        Assembly assembly;
        if (id is ExtensionId.StatusAdapter or ExtensionId.TextCleanup or ExtensionId.Notion or ExtensionId.FeishuNotes)
        {
            using var module = File.OpenRead(path);
            assembly = context.LoadFromStream(module);
        }
        else assembly = context.LoadFromAssemblyPath(path);
        var type = assembly.GetType($"CallJot.Plugins.{id}Plugin", true)!;
        var plugin = (id is ExtensionId.StatusAdapter or ExtensionId.TextCleanup or ExtensionId.Notion or ExtensionId.FeishuNotes
            ? Activator.CreateInstance(type) : Activator.CreateInstance(type, services ?? PluginServices.Instance)) as T
            ?? throw new InvalidDataException("插件接口不兼容");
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
