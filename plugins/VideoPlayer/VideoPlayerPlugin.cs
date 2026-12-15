using System.Runtime.InteropServices;
using CallJot.Playback;
using CallJot.Storage;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;

namespace CallJot.Plugins;

internal sealed class VideoPlayerPlugin : IPlayerPlugin
{
    private readonly MediaPlayerElement video = new()
    {
        AutoPlay = false,
        Stretch = Stretch.Uniform,
        Background = new SolidColorBrush(Colors.Black),
        AreTransportControlsEnabled = true,
        TransportControls = new MediaTransportControls
        {
            IsSkipBackwardButtonVisible = true, IsSkipBackwardEnabled = true,
            IsSkipForwardButtonVisible = true, IsSkipForwardEnabled = true,
            IsPlaybackRateButtonVisible = false
        }
    };
    private readonly Button back = new() { Content = "返回录制库" };
    private readonly TextBlock title = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressRing loading = new() { Width = 36, Height = 36, IsHitTestVisible = false };
    private readonly ComboBox rate = new() { MinWidth = 90 };
    private readonly Button add = new() { Content = "添加书签" };
    private readonly DropDownButton bookmarks = new() { Content = "书签" };
    private readonly StackPanel marks = new() { Spacing = 4 };
    private readonly Flyout markList = new();
    private MediaPlayer? player;
    private PlaybackHistory? history;
    private bool captureActive, pausedWhileLoading;

    public event Action<bool>? VisibilityChanged;
    public event Action<string>? Notify;
    public FrameworkElement View { get; }

    public VideoPlayerPlugin()
    {
        ToolTipService.SetToolTip(back, "关闭视频并返回录制库 (Esc)");
        back.Click += (_, _) => Shutdown();
        AutomationProperties.SetName(video, "视频回放");
        AutomationProperties.SetName(loading, "正在打开视频");
        AutomationProperties.SetName(rate, "播放速度");
        ToolTipService.SetToolTip(rate, "播放速度");
        foreach (string label in new[] { "0.5×", "0.75×", "1×", "1.25×", "1.5×", "1.75×", "2×" })
            rate.Items.Add(label);
        rate.SelectedIndex = 2;
        rate.SelectionChanged += (_, _) => SetRate();
        add.Click += (_, _) => AddBookmark();
        markList.Content = new ScrollViewer { Content = marks, MaxHeight = 300, Padding = new Thickness(0, 0, 12, 0) };
        markList.Opening += (_, _) => ShowBookmarks();
        bookmarks.Flyout = markList;

        var header = new Grid
        {
            Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12,
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 28, 30, 34)),
            ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto } }
        };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { rate, add, bookmarks } };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(tools, 2);
        header.Children.Add(back);
        header.Children.Add(title);
        header.Children.Add(tools);
        Grid.SetRow(video, 1);
        Grid.SetRow(loading, 1);
        View = new Grid
        {
            Visibility = Visibility.Collapsed, RequestedTheme = ElementTheme.Dark,
            TabFocusNavigation = KeyboardNavigationMode.Cycle,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() },
            Children = { header, video, loading }
        };
    }

    public async void Open(RecordingFile file)
    {
        if (captureActive) { Notify?.Invoke("录制期间无法播放视频。"); return; }
        if (player != null) Shutdown();
        pausedWhileLoading = false;
        title.Text = file.Name;
        ToolTipService.SetToolTip(title, file.Path);
        video.IsEnabled = rate.IsEnabled = add.IsEnabled = bookmarks.IsEnabled = false;
        bookmarks.Content = "书签";
        loading.IsActive = true;
        MediaPlayer? current = null;
        try
        {
            current = player = new MediaPlayer { AutoPlay = false, Volume = .8 };
            var queue = video.DispatcherQueue;
            current.MediaOpened += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current) return;
                try { OnOpened(current, file); }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
                {
                    Fail(ex.Message);
                }
            });
            current.MediaFailed += (_, args) =>
            {
                string reason = string.IsNullOrWhiteSpace(args.ErrorMessage) ? "文件损坏或格式不受支持" : args.ErrorMessage;
                queue.TryEnqueue(() => { if (player == current) Fail(reason); });
            };
            video.SetMediaPlayer(current);
            View.Visibility = Visibility.Visible;
            VisibilityChanged?.Invoke(true);
            back.Focus(FocusState.Programmatic);
            var storage = await StorageFile.GetFileFromPathAsync(file.Path);
            // Closing the overlay or starting a recording invalidates the pending open.
            if (player == current) video.Source = MediaSource.CreateFromStorageFile(storage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or COMException or NotSupportedException)
        {
            if (player == current) Fail(ex.Message);
        }
    }

    private void OnOpened(MediaPlayer current, RecordingFile file)
    {
        var session = current.PlaybackSession;
        if (session.CanSeek)
        {
            var duration = session.NaturalDuration > TimeSpan.Zero ? session.NaturalDuration : file.Length.GetValueOrDefault();
            try
            {
                if (duration > TimeSpan.Zero) history = PlaybackHistory.Load(file.Path, duration);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Notify?.Invoke("无法读取视频书签 · " + ex.Message);
            }
            if (history != null && history.Resume > TimeSpan.Zero) session.Position = history.Resume;
        }
        loading.IsActive = false;
        video.IsEnabled = rate.IsEnabled = true;
        add.IsEnabled = history != null;
        UpdateBookmarkCount();
        SetRate();
        if (!pausedWhileLoading) current.Play();
        video.Focus(FocusState.Programmatic);
    }

    private void SetRate()
    {
        if (player == null || loading.IsActive || rate.SelectedIndex < 0) return;
        double speed = .5 + rate.SelectedIndex * .25;
        var session = player.PlaybackSession;
        if (speed != 1 && !session.IsSupportedPlaybackRateRange(speed, speed))
        {
            rate.SelectedIndex = 2;
            Notify?.Invoke("此视频不支持该倍速，已恢复正常速度。");
            return;
        }
        session.PlaybackRate = speed;
    }

    public void Pause()
    {
        pausedWhileLoading = true;
        if (player == null || loading.IsActive) return;
        player.Pause();
        SaveHistory();
    }

    public void SetCaptureActive(bool busy)
    {
        captureActive = busy;
        // Disconnect native transport controls too, including system media keys.
        if (busy && player != null) Shutdown();
    }

    public void Shutdown()
    {
        if (player is not { } current) return;
        if (current.PlaybackSession.CanPause) current.Pause();
        SaveHistory();
        player = null;
        history = null;
        if (markList.IsOpen) markList.Hide();
        marks.Children.Clear();
        if (video.IsFullWindow) video.IsFullWindow = false;
        var source = video.Source as MediaSource;
        video.Source = null;
        video.SetMediaPlayer(null);
        source?.Dispose();
        current.Dispose();
        loading.IsActive = false;
        View.Visibility = Visibility.Collapsed;
        VisibilityChanged?.Invoke(false);
    }

    private void Fail(string reason)
    {
        Shutdown();
        Notify?.Invoke("无法播放视频 · " + reason);
    }

    private void SaveHistory()
    {
        if (history == null || player == null) return;
        history.Resume = player.PlaybackSession.Position;
        try { history.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify?.Invoke("无法保存视频位置和书签 · " + ex.Message);
        }
    }

    private void AddBookmark()
    {
        if (history == null || player == null) return;
        if (!history.Add(player.PlaybackSession.Position))
        {
            Notify?.Invoke("此处已有书签或已到视频结尾。");
            return;
        }
        SaveHistory();
        marks.Children.Clear();
        UpdateBookmarkCount();
    }

    private void UpdateBookmarkCount()
    {
        int count = history?.Bookmarks.Count ?? 0;
        bookmarks.IsEnabled = count > 0;
        bookmarks.Content = $"书签 ({count})";
    }

    private void ShowBookmarks()
    {
        if (history == null || marks.Children.Count != 0) return;
        foreach (var mark in history.Bookmarks)
        {
            string label = RecordingFile.FormatDuration(mark) + $".{mark.Milliseconds / 100}";
            var seek = new Button { Content = label };
            seek.Click += (_, _) =>
            {
                markList.Hide();
                if (player != null) player.PlaybackSession.Position = mark;
                video.Focus(FocusState.Programmatic);
            };
            var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
            AutomationProperties.SetName(remove, "删除书签 " + label);
            ToolTipService.SetToolTip(remove, "删除书签");
            remove.Click += RemoveBookmark;
            marks.Children.Add(new StackPanel { Tag = mark, Orientation = Orientation.Horizontal, Spacing = 4, Children = { seek, remove } });
        }
    }

    private void RemoveBookmark(object sender, RoutedEventArgs args)
    {
        var row = (StackPanel)((Button)sender).Parent;
        history?.Remove((TimeSpan)row.Tag);
        marks.Children.Remove(row);
        SaveHistory();
        UpdateBookmarkCount();
        if (!bookmarks.IsEnabled) markList.Hide();
    }

    public void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || player == null || rate.IsDropDownOpen || markList.IsOpen) return;
        if (args.Key == VirtualKey.Escape)
        {
            if (video.IsFullWindow) video.IsFullWindow = false; else Shutdown();
            args.Handled = true;
            return;
        }
        if (loading.IsActive || args.Key is not (VirtualKey.Space or VirtualKey.Left or VirtualKey.Right)) return;
        for (var node = args.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is Slider or ComboBox or TextBox or ButtonBase) return;
        var session = player.PlaybackSession;
        if (args.Key == VirtualKey.Space)
        {
            if (session.PlaybackState == MediaPlaybackState.Playing) Pause(); else player.Play();
        }
        else if (session.CanSeek)
        {
            double seconds = session.Position.TotalSeconds + (args.Key == VirtualKey.Left ? -10 : 10);
            session.Position = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, session.NaturalDuration.TotalSeconds));
        }
        args.Handled = true;
    }
}
