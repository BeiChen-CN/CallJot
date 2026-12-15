using System.Runtime.InteropServices;
using CallJot.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Pickers;

namespace CallJot.Recovery;

internal sealed class RecoveryWindow : Window
{
    private readonly string directory;
    private readonly Action<string> recovered;
    private readonly ListView sessions = new() { MaxHeight = 206, SelectionMode = ListViewSelectionMode.Single };
    private readonly Button refresh = new() { Content = "刷新" }, preview = new() { Content = "试听 / 预览" },
        stop = new() { Content = "停止预览" }, save = new() { Content = "另存副本", Style = StyleOf("AccentButtonStyle") },
        leave = new() { Content = "暂留" };
    private readonly TextBlock status = Text("");
    private readonly MediaPlayerElement media = new() { AutoPlay = true, AreTransportControlsEnabled = true, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? operation;
    private FileStream? previewFile;
    private MediaPlayer? player;
    private bool previewEnabled = true, preparing, closing, closed;

    internal bool Busy => operation != null;
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool PreviewEnabled
    {
        set
        {
            if (previewEnabled == value) return;
            previewEnabled = value;
            if (!value) _ = StopPreviewAsync();
            UpdateControls();
        }
    }

    internal RecoveryWindow(string directory, Action<string> recovered)
    {
        this.directory = directory;
        this.recovered = recovered;
        Title = "恢复中断录制 · 声笺";
        var header = new Grid();
        header.Children.Add(Text("恢复中断录制", "PageHeading"));
        refresh.HorizontalAlignment = HorizontalAlignment.Right;
        header.Children.Add(refresh);
        AutomationProperties.SetName(sessions, "未保存的录制");
        AutomationProperties.SetName(media, "恢复副本预览");
        status.IsTextSelectionEnabled = true;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in new[] { preview, stop, save, leave }) actions.Children.Add(button);
        Content = new ScrollViewer
        {
            Background = DesktopWindow.Brush("PageBrush"),
            Content = new StackPanel
            {
                Padding = new(22), Spacing = 12,
                Children =
                {
                    header, Text("按原顺序恢复可读取的分段，音频另存为 WAV。暂留后可稍后处理，原文件始终保留。", "Hint"),
                    new Border { Style = StyleOf("Card"), Child = sessions }, actions, status, media
                }
            }
        };
        DesktopWindow.Center(this, 636, 692);
        DesktopWindow.SetMinimumSize(this, 502, 360);
        sessions.SelectionChanged += (_, _) =>
        {
            ReleaseMedia();
            if (!Busy) Report("");
            UpdateControls();
        };
        refresh.Click += (_, _) => Begin(ScanAsync);
        preview.Click += (_, _) => { if (Selected is { } item && previewEnabled) Begin(token => PlayAsync(item, token), true); };
        stop.Click += async (_, _) => await StopPreviewAsync();
        save.Click += (_, _) => { if (Selected is { } item) Begin(token => SaveAsync(item, token)); };
        leave.Click += (_, _) => Close();
        AppWindow.Closing += async (_, args) =>
        {
            if (!Busy) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            operation?.Cancel();
            await Completion;
            if (!closed) Close();
        };
        Closed += (_, _) =>
        {
            closed = true;
            operation?.Cancel();
            ReleaseMedia();
        };
        Begin(ScanAsync);
    }

    private static Style StyleOf(string key) => (Style)Application.Current.Resources[key];
    private static TextBlock Text(string text, string? style = null)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (style != null) block.Style = StyleOf(style);
        return block;
    }

    private RecoveryCandidate? Selected => (sessions.SelectedItem as ListViewItem)?.Tag as RecoveryCandidate;

    private void UpdateControls()
    {
        if (closed) return;
        refresh.IsEnabled = sessions.IsEnabled = leave.IsEnabled = !Busy;
        save.IsEnabled = !Busy && Selected != null;
        preview.IsEnabled = previewEnabled && save.IsEnabled && player == null;
        preview.Content = !previewEnabled ? "录制中不可预览" : Selected?.Video == true ? "预览视频" : "试听音频";
        stop.IsEnabled = preparing || player != null;
    }

    private void Report(string message, bool error = false)
    {
        if (closed) return;
        status.Foreground = DesktopWindow.Brush(error ? "Danger" : "Subtle");
        status.Text = message;
    }

    private void Begin(Func<CancellationToken, Task> action, bool play = false)
    {
        if (Busy || closing || closed) return;
        ReleaseMedia();
        preparing = play;
        operation = new();
        UpdateControls();
        Completion = RunAsync(action, operation);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationTokenSource source)
    {
        try { await action(source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { Report("操作已停止，原文件已保留。"); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException or COMException or OverflowException)
        {
            ReleaseMedia();
            Report(error.Message, true);
        }
        finally
        {
            preparing = false;
            operation = null;
            source.Dispose();
            UpdateControls();
        }
    }

    private async Task ScanAsync(CancellationToken token)
    {
        Report("正在查找未保存的录制…");
        var items = await Task.Run(() => RecoveryService.Scan(directory, token), token);
        token.ThrowIfCancellationRequested();
        sessions.Items.Clear();
        foreach (var item in items)
        {
            string kind = item.AudioOnly ? "伴随音频" : item.Video ? "视频" : "音频";
            string state = item.Log.Paused ? "暂停时中断" : "录制时中断";
            string info = $"{item.Log.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}  ·  {kind}  ·  {state}  ·  已完成 {item.Log.Completed} 段";
            var row = new ListViewItem
            {
                Tag = item,
                Content = new StackPanel { Spacing = 3, Children = { Text(item.Log.Name), Text(info, "Hint") } }
            };
            AutomationProperties.SetName(row, item.Log.Name + " " + info);
            sessions.Items.Add(row);
        }
        if (items.Length > 0) sessions.SelectedIndex = 0;
        Report(items.Length == 0 ? "没有待恢复的录制。" : "可先预览并查看缺失的分段。伴随音频仅包含视频录制中留存的声音。");
    }

    private async Task SaveAsync(RecoveryCandidate item, CancellationToken token)
    {
        var picker = new FolderPicker { CommitButtonText = "另存到此处" };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync().AsTask(token);
        if (folder == null) return;
        Report("正在校验分段并保存副本…");
        var copy = await RecoveryService.SaveAsync(item, folder.Path, token);
        if (closed) return;
        sessions.Items.RemoveAt(sessions.SelectedIndex);
        if (sessions.Items.Count > 0) sessions.SelectedIndex = 0;
        Report($"{copy.Summary}。副本已保存到\n{copy.Path}");
        recovered(copy.Path);
    }

    private async Task PlayAsync(RecoveryCandidate item, CancellationToken token)
    {
        Report("正在校验分段并准备预览…");
        var copy = await RecoveryService.PreviewAsync(item, token);
        if (token.IsCancellationRequested || !previewEnabled || closed)
        {
            copy.Stream.Dispose();
            return;
        }
        previewFile = copy.Stream;
        var current = player = new MediaPlayer { AutoPlay = true };
        var queue = DispatcherQueue;
        current.MediaFailed += (_, args) =>
        {
            string reason = args.ErrorMessage;
            queue.TryEnqueue(() =>
            {
                if (current != player) return;
                ReleaseMedia();
                UpdateControls();
                Report("预览失败 · " + reason, true);
            });
        };
        media.Height = item.Video ? 224 : 90;
        media.Visibility = Visibility.Visible;
        media.SetMediaPlayer(current);
        string format = item.Extension switch { ".mp4" => "video/mp4", ".wmv" => "video/x-ms-wmv", _ => "audio/wav" };
        media.Source = MediaSource.CreateFromStream(previewFile.AsRandomAccessStream(), format);
        Report(copy.Summary);
    }

    internal Task StopPreviewAsync()
    {
        if (preparing) operation?.Cancel();
        ReleaseMedia();
        UpdateControls();
        return preparing ? Completion : Task.CompletedTask;
    }

    private void ReleaseMedia()
    {
        if (player is { } current)
        {
            player = null;
            var source = media.Source as MediaSource;
            media.Source = null;
            media.SetMediaPlayer(null);
            media.Visibility = Visibility.Collapsed;
            source?.Dispose();
            current.Dispose();
        }
        previewFile?.Dispose();
        previewFile = null;
    }
}
