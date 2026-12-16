using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    internal event Action? ExitForUpdate;
    private HostUpdate? hostUpdate;
    private CancellationTokenSource? hostOperation;
    private Task hostWork = Task.CompletedTask;

    private void InitializeHostUpdate()
    {
        networkControls.Add(RefreshHostControls);
        RefreshHostControls();
        try
        {
            var receipt = HostUpdate.ReceiptPath(AppContext.BaseDirectory, UserPaths.Data);
            if (HostUpdate.TakeResult(receipt, Updates.Current) is not { } result) return;
            ShowUpdateBanner(result.Message, result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            ShowError(result.Message);
        }
        catch (Exception e) when (UpdateError(e)) { ShowUpdateBanner("无法读取更新结果 · " + e.Message, InfoBarSeverity.Warning); }
    }

    private void ShowUpdateBanner(string message, InfoBarSeverity severity)
    {
        UpdateBanner.Message = message;
        UpdateBanner.Severity = severity;
        UpdateBanner.IsOpen = true;
    }

    private static bool UpdateError(Exception e) => e is IOException or UnauthorizedAccessException or HttpRequestException
        or InvalidOperationException or InvalidDataException or CryptographicException or TimeoutException or Win32Exception
        or ArgumentException or NotSupportedException or COMException or System.Security.SecurityException or System.Text.Json.JsonException;

    private async void UpdateRules(object sender, RoutedEventArgs args)
    {
        bool reset = ReferenceEquals(sender, ResetRules);
        string path = Detection.DetectionRules.SignedPath;
        CheckRules.IsEnabled = ResetRules.IsEnabled = false;
        try
        {
            byte[]? proof = null;
            string message = "删除已下载规则，保留本地覆盖。";
            if (!reset)
            {
                var index = await ReleaseFeed.LatestAsync(CancellationToken.None);
                proof = index.Proof;
                var candidate = Detection.DetectionRules.FromSigned(proof, Detection.DetectionRules.RunningVersion());
                message = candidate.Status + "\n" + detector.Rules.Difference(candidate) + "\n本地自定义规则仍优先。";
            }
            if (exiting || await ShowDialogAsync(new ContentDialog { Title = reset ? "回退识别规则？" : "更新识别规则？",
                Content = new ScrollViewer { MaxHeight = 320, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } },
                PrimaryButtonText = reset ? "回退" : "保存", CloseButtonText = "取消" }) != ContentDialogResult.Primary || exiting) return;
            if (proof == null) File.Delete(path);
            else
            {
                Directory.CreateDirectory(UserPaths.Data);
                string temp = path + Guid.NewGuid().ToString("N");
                try { File.WriteAllBytes(temp, proof); File.Move(temp, path, true); }
                finally { File.Delete(temp); }
            }
            ShowUpdateBanner("规则已保存。请先启动微信，再重启声笺。", InfoBarSeverity.Success);
        }
        catch (Exception e) when (UpdateError(e) || e is OperationCanceledException)
        { if (!exiting) ShowUpdateBanner(e.Message, InfoBarSeverity.Warning); }
        finally { if (!exiting) RefreshHostControls(); }
    }

    private void RefreshHostControls()
    {
        bool running = hostOperation != null;
        CheckRules.IsEnabled = !NetworkPolicy.Offline;
        ResetRules.IsEnabled = File.Exists(Detection.DetectionRules.SignedPath);
        bool downloaded = hostUpdate?.Downloaded == true;
        CheckUpdates.IsEnabled = !NetworkPolicy.Offline && !running && hostUpdate == null;
        HostReleaseCard.Visibility = hostUpdate == null ? Visibility.Collapsed : Visibility.Visible;
        HostAction.IsEnabled = !running && (downloaded || !NetworkPolicy.Offline);
        HostAction.Content = downloaded ? "安装更新" : "下载更新";
        HostCancel.Content = running ? "取消" : downloaded ? "删除更新包" : "暂不更新";
        HostProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CheckRelease(object sender, RoutedEventArgs args)
    {
        if (exiting || hostOperation != null || hostUpdate != null || NetworkPolicy.Offline) return;
        hostWork = RunHostOperationAsync(async token =>
        {
            ShowUpdateBanner("正在检查 GitHub 发布版本并验证签名…", InfoBarSeverity.Informational);
            var release = await ReleaseFeed.LatestAsync(token);
            token.ThrowIfCancellationRequested();
            if (release.Version <= Updates.Current)
            {
                ShowUpdateBanner(release.Version == Updates.Current ? "已是最新版本" : $"当前版本高于已发布版本 v{release.Version}",
                    InfoBarSeverity.Success);
                return;
            }
            hostUpdate = new HostUpdate(release, HostInstallation.Detect());
            HostReleaseTitle.Text = $"v{release.Version} · {hostUpdate.Label} · {RecordingFile.FormatSize(hostUpdate.Asset.Size)}";
            HostReleaseNotes.Text = string.IsNullOrWhiteSpace(release.Notes) ? "此版本未提供更新说明" : release.Notes;
            HostReleaseStatus.Text = "确认下载后将校验更新包，安装前会再次询问。";
            UpdateBanner.IsOpen = false;
        }, online: true);
        await hostWork;
    }

    private async void AdvanceHostUpdate(object sender, RoutedEventArgs args)
    {
        if (exiting || hostOperation != null || hostUpdate is not { } update) return;
        if (!update.Downloaded)
        {
            if (NetworkPolicy.Offline) return;
            hostWork = RunHostOperationAsync(async token =>
            {
                HostProgress.Value = 0;
                HostReleaseStatus.Text = "正在下载更新…";
                var progress = new Progress<int>(value =>
                {
                    if (exiting || hostOperation?.Token != token || token.IsCancellationRequested || update.Downloaded) return;
                    HostProgress.Value = value;
                    HostReleaseStatus.Text = value == 100 ? "正在校验更新包…" : $"正在下载更新 · {value}%";
                });
                await update.DownloadAsync(progress, token);
                HostReleaseStatus.Text = "更新包已通过校验。现在可以安装，也可稍后再决定。退出应用将删除未安装的更新包。";
            }, online: true);
            await hostWork;
            return;
        }

        try
        {
            var choice = await ShowDialogAsync(new ContentDialog
            {
                Title = $"安装 v{update.Release.Version} 并重启声笺？",
                Content = $"{update.Label}\n{AppContext.BaseDirectory}\n\n确认后将等待录制、保存和其他文件操作结束，再退出并更新主程序。录制文件和设置会保留。",
                PrimaryButtonText = "安装并重启", CloseButtonText = "稍后", DefaultButton = ContentDialogButton.Close
            });
            if (choice != ContentDialogResult.Primary || exiting || update != hostUpdate) return;
        }
        catch (COMException e) { ShowUpdateBanner("暂时无法确认安装 · " + e.Message, InfoBarSeverity.Warning); return; }

        hostWork = RunHostOperationAsync(async token =>
        {
            var exit = ExitForUpdate ?? throw new InvalidOperationException("无法安全退出主程序");
            HostReleaseStatus.Text = "正在复核更新包，准备重启…";
            await update.InstallAsync(HostBusy,
                () => HostReleaseStatus.Text = "已延后安装。录制、保存和其他文件操作结束后将自动安装并重启。", token);
            exit();
        }, online: false);
        await hostWork;
    }

    private bool HostBusy() => captureBusy || trialStopping || recoveryWindow?.Busy == true || !libraryWork.IsCompleted || !bulkWork.IsCompleted ||
        current.Sessions.Any(s => s.State == Recording.RecordingState.AwaitingConfirmation) ||
        installationTasks.Values.Any(task => !task.IsCompleted);

    private async Task RunHostOperationAsync(Func<CancellationToken, Task> operation, bool online)
    {
        try
        {
            hostOperation = online ? NetworkPolicy.Begin() : new CancellationTokenSource();
            RefreshHostControls();
            UpdateBanner.IsOpen = false;
            HostProgress.IsIndeterminate = !online;
            await operation(hostOperation.Token);
        }
        catch (OperationCanceledException)
        {
            if (exiting) return;
            string message = hostOperation?.IsCancellationRequested != true ? "更新请求超时，请重试" :
                NetworkPolicy.Offline && online ? "已切换至完全离线模式，更新已取消" : "已取消更新";
            if (hostUpdate != null) HostReleaseStatus.Text = hostUpdate.Downloaded ? "已取消安装，更新包仍保留。" : message;
            else ShowUpdateBanner(message, InfoBarSeverity.Informational);
        }
        catch (Exception e) when (UpdateError(e))
        {
            if (exiting) return;
            if (hostUpdate != null) HostReleaseStatus.Text = "更新失败 · " + e.Message;
            else ShowUpdateBanner("检查更新失败 · " + e.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            hostOperation?.Dispose();
            hostOperation = null;
            if (!exiting) RefreshHostControls();
        }
    }

    private void CancelHostUpdate(object sender, RoutedEventArgs args)
    {
        if (hostOperation != null) { hostOperation.Cancel(); return; }
        DiscardHostUpdate();
        RefreshHostControls();
    }

    private void DiscardHostUpdate()
    {
        try { hostUpdate?.Discard(); hostUpdate = null; }
        catch (Exception e) when (UpdateError(e))
        {
            if (!exiting) ShowUpdateBanner("无法删除更新包 · " + e.Message, InfoBarSeverity.Warning);
        }
    }

    private async Task StopHostUpdateAsync()
    {
        hostOperation?.Cancel();
        await hostWork;
        DiscardHostUpdate();
    }
}
