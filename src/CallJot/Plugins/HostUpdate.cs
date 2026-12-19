using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CallJot.Settings;
using Microsoft.Win32;

namespace CallJot.Plugins;

internal sealed record HostInstallation(bool Installed, bool Bundled)
{
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WeChatCallRecorder";
    internal string Label => DisplayLabel(false);
    internal string DisplayLabel(bool english) => english
        ? $"{(Bundled ? "Standard" : "Slim")} · {(Installed ? "Installer" : "Portable")}"
        : $"{(Bundled ? "标准版" : "精简版")} · {(Installed ? "安装版" : "便携版")}";
    // In-app upgrades replace only the signed payload. Keep the existing uninstaller and shell integration.
    private string Package => $"CallJot{(Bundled ? "" : "-Slim")}-win-x64.zip";

    internal static bool SameFolder(string directory, string? registered) =>
        !string.IsNullOrWhiteSpace(registered) && Path.IsPathFullyQualified(registered) &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(registered)), StringComparison.OrdinalIgnoreCase);

    internal static HostInstallation Detect()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new InvalidDataException("当前处理器架构没有可用的主程序更新包");
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        // An older self-contained installation can leave coreclr.dll behind after switching editions.
        return new(SameFolder(AppContext.BaseDirectory, key?.GetValue("InstallLocation") as string),
            SameFolder(AppContext.BaseDirectory, RuntimeEnvironment.GetRuntimeDirectory()));
    }

    internal ReleaseAsset Choose(ReleaseIndex release)
    {
        if (release.Preview) throw new InvalidDataException("正式版主程序不接受测试通道的安装包。");
        if (release.Version <= Updates.Current) throw new InvalidDataException("只能安装更高版本的主程序");
        string name = Package;
        ReleaseAsset? match = null;
        foreach (var asset in release.Assets)
        {
            if (asset.Name != name) continue;
            if (match != null) throw new InvalidDataException("发布清单包含重复的主程序包");
            if (asset.Architecture != "x64" || asset.Size <= 0 || asset.PluginVersion != null)
                throw new InvalidDataException("主程序包的架构、体积或类型不匹配");
            match = asset;
        }
        return match ?? throw new InvalidDataException($"发布清单缺少 {Label} x64 主程序包");
    }
}

internal sealed class HostUpdate(ReleaseIndex release, HostInstallation installation)
{
    internal ReleaseIndex Release => release;
    internal ReleaseAsset Asset { get; } = installation.Choose(release);
    internal string Label => installation.Label;
    private string? download;
    internal bool Downloaded => download != null;

    internal async Task DownloadAsync(IProgress<int> progress, CancellationToken token)
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("CallJot-").FullName, Asset.Name);
        try
        {
            await ReleaseFeed.DownloadAsync(release, Asset, path, progress, token);
            token.ThrowIfCancellationRequested();
            download = path;
        }
        finally { if (download == null) RemoveDownload(path); }
    }

    internal void Discard()
    {
        if (download == null) return;
        RemoveDownload(download);
        download = null;
    }

    private static void RemoveDownload(string path)
    {
        File.Delete(path);
        Directory.Delete(Path.GetDirectoryName(path)!);
    }

    internal static string ReceiptPath(string directory, string data)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return Path.Combine(data, "Updates", key + ".txt");
    }

    internal static (bool Success, string Message)? TakeResult(string receipt, Version running)
    {
        if (!File.Exists(receipt)) return null;
        using var reader = File.OpenText(receipt);
        string? target = reader.ReadLine();
        string? error = reader.ReadLine();
        reader.Close();
        File.Delete(receipt);
        if (!Version.TryParse(target, out var expected)) return (false, $"更新记录无效，当前版本 v{running}");
        if (error != null) return (false, $"更新至 v{expected} 失败 · {error}。当前版本 v{running}");
        return expected == running ? (true, $"更新完成，已核验当前版本 v{running}") :
            (false, $"未完成更新，预期 v{expected}，当前运行版本 v{running}");
    }

    internal static async Task<FileStream> LockVerifiedAsync(string path, ReleaseAsset asset, CancellationToken token)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (file.Length != asset.Size || !Convert.ToHexString(await SHA256.HashDataAsync(file, token))
                    .Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新包已更改，请重新下载");
            return file;
        }
        catch { await file.DisposeAsync(); throw; }
    }

    internal static async Task WaitForIdleAsync(Func<bool> busy, Action deferred, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!busy()) return;
        deferred();
        do { await Task.Delay(500, token); } while (busy());
        token.ThrowIfCancellationRequested();
    }

    // Keep the verified file locked until the child has its own read-only handle. The child
    // cannot change the installation unless it receives the explicit commit and we have exited.
    internal async Task InstallAsync(Func<bool> busy, Action deferred, CancellationToken token)
    {
        string path = download ?? throw new InvalidOperationException("请先下载更新");
        string folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string receipt = ReceiptPath(folder, UserPaths.Data);
        void CheckLocalPaths()
        {
            NetworkPolicy.RequireLocal(path);
            NetworkPolicy.RequireLocal(folder);
            NetworkPolicy.RequireLocal(receipt);
        }
        await WaitForIdleAsync(busy, deferred, token);
        CheckLocalPaths();
        using var verified = await LockVerifiedAsync(path, Asset, token);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        var start = WorkerStartInfo(folder, path, receipt);
        start.Environment["CALLJOT_INSTALLED"] = installation.Installed ? "1" : "0";
        using var worker = Process.Start(start)
            ?? throw new InvalidOperationException("无法启动更新进程");
        try
        {
            string? ready = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30), token);
            if (ready != "READY") throw new InvalidOperationException(ready ?? "无法启动 Windows PowerShell 更新进程");
            await WaitForIdleAsync(busy, deferred, token);
            CheckLocalPaths();
            if (installation != HostInstallation.Detect()) throw new InvalidOperationException("安装位置已更改，请重新检查更新");
            File.WriteAllText(receipt, release.Version + Environment.NewLine);
            worker.StandardInput.WriteLine("COMMIT");
            download = null; // The child owns cleanup after commit.
        }
        catch
        {
            worker.StandardInput.Close();
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync();
            File.Delete(receipt);
            throw;
        }
    }

    internal static ProcessStartInfo WorkerStartInfo(string folder, string package, string receipt)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", Worker }
        };
        start.Environment["CALLJOT_PARENT"] = Environment.ProcessId.ToString();
        start.Environment["CALLJOT_HOME"] = folder;
        start.Environment["CALLJOT_PACKAGE"] = package;
        start.Environment["CALLJOT_RECEIPT"] = receipt;
        return start;
    }

    // No interpolated script, command line paths, registry commands or remote arguments.
    private const string Worker = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $folder = $env:CALLJOT_HOME
        $package = $env:CALLJOT_PACKAGE
        $receipt = $env:CALLJOT_RECEIPT
        $committed = $false
        $stage = $null
        try {
            $owner = [Diagnostics.Process]::GetProcessById([int]$env:CALLJOT_PARENT)
            $file = [IO.File]::OpenRead($package)
            Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
            [Console]::WriteLine('READY')
            if ([Console]::ReadLine() -ne 'COMMIT') { return }
            $committed = $true
            if (!$owner.WaitForExit(120000)) { throw 'CallJot 未能及时退出' }
            $registration = $null
            if ($env:CALLJOT_INSTALLED -eq '1') {
                $registration = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall\WeChatCallRecorder', $true)
                if (!$registration -or $registration.GetValue('InstallLocation').TrimEnd('\') -ne $folder) { throw '安装位置已变更' }
            }
            try {
                $stage = [IO.Path]::Combine($folder, '.update-' + [guid]::NewGuid().ToString('N'))
                $payload = [IO.Path]::Combine($stage, 'files')
                $backup = [IO.Path]::Combine($stage, 'backup')
                $zip = [IO.Compression.ZipArchive]::new($file)
                try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $payload) }
                finally { $zip.Dispose() }
                foreach ($name in 'CallJot.exe','CallJot.dll') {
                    if (![IO.File]::Exists([IO.Path]::Combine($payload, $name))) { throw '便携包不完整' }
                }
                # Validate the staged application against a private copy before touching the old binaries.
                $probe = [IO.Path]::Combine($stage, 'probe')
                [void][IO.Directory]::CreateDirectory($probe)
                $data = [IO.Directory]::GetParent([IO.Path]::GetDirectoryName($receipt)).FullName
                foreach ($name in 'library.db','library.db-wal','library.db-journal','settings.json','settings.json.hello') {
                    $source = [IO.Path]::Combine($data, $name)
                    if ([IO.File]::Exists($source)) { [IO.File]::Copy($source, [IO.Path]::Combine($probe, $name)) }
                }
                $check = [Diagnostics.ProcessStartInfo]::new([IO.Path]::Combine($payload, 'CallJot.exe'), '--validate-upgrade')
                $check.UseShellExecute = $false
                $check.WorkingDirectory = $payload
                $candidate = [Diagnostics.Process]::Start($check)
                if (!$candidate.WaitForExit(45000)) {
                    $candidate.Kill()
                    $candidate.WaitForExit()
                    throw '新版启动验证超时，已保留原版本'
                }
                $ready = [IO.Path]::Combine($probe, 'ready')
                if ($candidate.ExitCode -ne 0 -or ![IO.File]::Exists($ready) -or
                    [IO.File]::ReadAllText($ready) -ne [IO.File]::ReadAllLines($receipt)[0]) {
                    throw '新版启动或资料库验证失败，已保留原版本'
                }
                $changes = [Collections.Generic.Stack[string]]::new()
                try {
                    foreach ($source in [IO.Directory]::EnumerateFiles($payload, '*', 'AllDirectories')) {
                        $relative = $source.Substring($payload.Length + 1)
                        $dest = [IO.Path]::Combine($folder, $relative)
                        $old = [IO.Path]::Combine($backup, $relative)
                        $parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($dest))
                        while ($parent.FullName -ne $folder) {
                            if (!$parent) { throw '便携包路径超出程序目录' }
                            if ($parent.Exists -and ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw '目标目录包含链接' }
                            $parent = $parent.Parent
                        }
                        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
                        if ([IO.File]::Exists($dest)) {
                            if ([IO.File]::GetAttributes($dest) -band [IO.FileAttributes]::ReparsePoint) { throw '目标文件包含链接' }
                            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($old))
                            [IO.File]::Replace($source, $dest, $old)
                        } else { [IO.File]::Move($source, $dest) }
                        $changes.Push($relative)
                    }
                    if ($registration) { $registration.SetValue('DisplayVersion', [IO.File]::ReadAllText($ready)) }
                } catch {
                    $failed = $_
                    try {
                        foreach ($relative in $changes) {
                            $dest = [IO.Path]::Combine($folder, $relative)
                            $old = [IO.Path]::Combine($backup, $relative)
                            if ([IO.File]::Exists($old)) { [IO.File]::Replace($old, $dest, [NullString]::Value) }
                            else { [IO.File]::Delete($dest) }
                        }
                    } catch {
                        $stage = $null
                        throw ('未能完整还原，原文件备份位于 ' + $backup)
                    }
                    throw $failed
                }
            } finally { if ($registration) { $registration.Dispose() } }
        } catch {
            if (!$committed) { [Console]::WriteLine($_.Exception.Message); return }
            [IO.File]::AppendAllText($receipt, $_.Exception.Message)
        } finally {
            if ($file) { $file.Dispose() }
            if ($committed) {
                try {
                    try {
                        if ($stage -and [IO.Directory]::Exists($stage)) { [IO.Directory]::Delete($stage, $true) }
                    } finally {
                        [IO.File]::Delete($package)
                        [IO.Directory]::Delete([IO.Path]::GetDirectoryName($package))
                    }
                } finally {
                    $app = [Diagnostics.ProcessStartInfo]::new([IO.Path]::Combine($folder, 'CallJot.exe'))
                    $app.WorkingDirectory = $folder
                    $app.UseShellExecute = $false
                    [void][Diagnostics.Process]::Start($app)
                }
            }
        }
        """;
}
