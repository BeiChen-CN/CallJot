namespace CallJot.Settings;

internal static class NetworkPolicy
{
    private static readonly object Sync = new();
    private static CancellationTokenSource? online = new();
    internal static bool Offline { get { lock (Sync) return online == null; } }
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

    internal static CancellationTokenSource Begin(CancellationToken caller = default)
    {
        lock (Sync)
        {
            if (online == null) throw new InvalidOperationException("完全离线模式下不能联网");
            return CancellationTokenSource.CreateLinkedTokenSource(caller, online.Token);
        }
    }

    internal static void RequireLocal(string path)
    {
        if (Offline && IsNetworkPath(path)) throw new IOException("完全离线模式下请选择本机文件或目录。");
    }

    internal static bool IsNetworkPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
    }
}
