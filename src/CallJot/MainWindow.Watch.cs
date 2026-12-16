using System.Diagnostics;
using CallJot.Storage;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private MediaWatch? mediaWatch;
    private CancellationTokenSource? watchCancellation;
    private Task watchWork = Task.CompletedTask;
    private string? watchWarning;

    private async Task ChooseWatchFolderAsync()
    {
        if (exiting || shielded) return;
        string? granted = current.Settings.WatchFolder;
        bool enabled = !string.IsNullOrWhiteSpace(granted);
        var dialog = new ContentDialog
        {
            Title = "指定文件夹监听",
            Content = new ScrollViewer
            {
                Content = LibraryText((enabled ? $"已授权目录\n{granted}\n\n" : "尚未授权文件夹。\n\n") +
                    (Database == null ? "资料库不可用，监听已暂停。\n\n" : watchWarning == null ? "" : watchWarning + "\n\n") +
                    "声笺运行时会检查这一层的现有和新增音视频。文件写完且能解码后，仅在资料库中添加引用。不会复制、删除、自动转写或上传。\n\n" +
                    "跳过网络路径、链接、临时文件、声笺输出和带 AI 标记的文件。停止监听后保留已导入的引用。")
            },
            PrimaryButtonText = enabled ? "更换文件夹…" : "选择文件夹…",
            IsPrimaryButtonEnabled = Database != null,
            SecondaryButtonText = enabled ? "停止并撤销授权" : "",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        var result = await ShowDialogAsync(dialog);
        if (exiting || shielded || result == ContentDialogResult.None) return;
        string folder = "";
        if (result == ContentDialogResult.Primary)
        {
            try
            {
                if (await PickFolder("查看授权范围") is not { } picked || exiting || shielded) return;
                var settings = current.Settings;
                folder = await Task.Run(() => MediaWatch.CheckFolder(picked, settings));
            }
            catch (Exception e) when (LibraryError(e))
            {
                if (!exiting && !shielded) ShowError("无法授权此文件夹 · " + e.Message);
                return;
            }
            if (exiting || shielded || !await ConfirmLibrary("允许声笺持续读取此文件夹？",
                $"{folder}\n\n仅检查该目录第一层的现有和新增音视频，不含子文件夹。授权会保存在本机，下次启动时继续监听。可随时停止并撤销授权。",
                "授权并开始监听") || shielded) return;
        }

        await StopWatchingAsync();
        if (exiting) return;
        if (!await Configure(current.Settings with { WatchFolder = folder }))
        {
            if (!exiting && folder.Length == 0) ShowError("本次监听已停止，撤销授权未能保存。请在退出前重试。");
            return;
        }
        if (exiting) return;
        StartWatching();
        if (!shielded) ShowError(folder.Length == 0 ? "已停止文件夹监听并撤销授权。" : "已授权文件夹监听，正在检查媒体。");
    }

    private void StartWatching()
    {
        var settings = current.Settings;
        if (exiting || Database is not { } db || string.IsNullOrWhiteSpace(settings.WatchFolder))
        {
            _ = StopWatchingAsync();
            return;
        }
        if (mediaWatch?.Matches(db, settings) == true) return;
        var previous = StopWatchingAsync();
        var watch = mediaWatch = new MediaWatch(db, settings);
        var token = (watchCancellation = new()).Token;
        var queue = DispatcherQueue;
        watchWork = Task.Run(async () =>
        {
            await previous;
            var elapsed = Stopwatch.StartNew();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var (imported, invalid) = await watch.ScanAsync(elapsed.Elapsed, token);
                        Report(imported, invalid == 0 ? null : $"跳过 {invalid} 个无法读取或导入的文件。");
                    }
                    catch (Exception e) when (LibraryError(e)) { Report(0, "监听已暂停，将自动重试 · " + e.Message); }
                    await Task.Delay(MediaWatch.Interval, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });

        void Report(int imported, string? warning) => queue.TryEnqueue(() =>
        {
            if (exiting || mediaWatch != watch) return;
            if (Database != db) { _ = StopWatchingAsync(); return; }
            if (imported > 0) ReloadList();
            if (imported == 0 && warning == watchWarning) return;
            watchWarning = warning;
            if (!shielded && !captureBusy && (imported != 0 || warning != null))
                ShowError("文件夹监听 · " + (imported == 0 ? "" : $"已引用 {imported} 个文件。") + warning);
        });
    }

    private async Task StopWatchingAsync()
    {
        var cancellation = watchCancellation;
        watchCancellation = null;
        mediaWatch = null;
        watchWarning = null;
        cancellation?.Cancel();
        try { await watchWork; }
        finally { cancellation?.Dispose(); }
    }
}
