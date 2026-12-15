using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace CallJot.Plugins;

internal enum ExtensionId { AudioPlayer, VideoPlayer, AI }

internal sealed class PluginCatalog
{
    private readonly string root, hashes;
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
    private void Validate(Stream zip, ExtensionId id)
    {
        if (!File.Exists(hashes)) throw new InvalidDataException("缺少插件校验清单，请使用完整的主程序目录。");
        var package = Package(id);
        var expected = File.ReadLines(hashes).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .SingleOrDefault(pair => pair.Length == 2 && pair[1] == package);
        if (expected == null || !Convert.ToHexString(SHA256.HashData(zip)).Equals(expected[0], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件不匹配，请选择与当前主程序配套的 " + package);
        zip.Position = 0;
    }

    internal void Install(ExtensionId id, string file)
    {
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
