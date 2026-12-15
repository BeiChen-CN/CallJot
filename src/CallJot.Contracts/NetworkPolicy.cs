namespace CallJot.Settings;

public static class NetworkPolicy
{
    private static readonly object Sync = new();
    private static CancellationTokenSource? online = new();
    public static bool Offline { get { lock (Sync) return online == null; } }
    internal static void Apply(bool offline)
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            if (offline == (online == null)) return;
            previous = online;
            online = offline ? null : new();
        }
        previous?.Cancel();
        previous?.Dispose();
    }

    public static CancellationTokenSource Begin(CancellationToken caller = default)
    {
        lock (Sync)
        {
            if (online == null) throw new InvalidOperationException("完全离线模式下不能联网");
            return CancellationTokenSource.CreateLinkedTokenSource(caller, online.Token);
        }
    }

    public static void RequireLocal(string path)
    {
        if (Offline && IsNetworkPath(path)) throw new IOException("完全离线模式下请选择本机文件或目录。");
    }

    public static bool IsNetworkPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
    }
}
