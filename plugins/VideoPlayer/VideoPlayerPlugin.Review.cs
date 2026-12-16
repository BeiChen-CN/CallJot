using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Playback;
using Windows.System;
using static CallJot.Plugins.VideoReview;

namespace CallJot.Plugins;

internal sealed partial class VideoPlayerPlugin
{
    private readonly StackPanel marks = new() { Spacing = 4 };
    private readonly Flyout markList = new(), timeEntry = new();
    private readonly TextBox input = new() { Header = "定位到时间", Width = 250, MaxLength = 24 };
    private readonly TextBlock validation = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 250 };
    private uint? dragging;
    private bool resumeDrag;

    private void ConfigureReview()
    {
        markList.Content = new ScrollViewer { Content = marks, MaxHeight = 294, Padding = new Thickness(0, 0, 14, 0) };
        markList.Opening += (_, _) => ShowBookmarks();
        bookmarks.Flyout = markList;

        var jump = new Button { Content = "跳转", Style = PluginUi.Style("AccentButtonStyle") };
        jump.Click += (_, _) => GoToTime();
        input.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            GoToTime();
        };
        timeEntry.Content = new StackPanel { Spacing = 10, Children = { input, validation, jump } };
        timeEntry.Opening += (_, _) =>
        {
            input.Text = Timestamp(position);
            validation.Text = "输入秒数、分:秒或时:分:秒，精确到毫秒。";
        };
        timeEntry.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        goTo.Flyout = timeEntry;

        seekBar.ValueChanged += (_, args) =>
        {
            if (!updating && dragging == null && seekBar.IsEnabled) Seek(TimeSpan.FromSeconds(args.NewValue));
        };
        scrubArea.PointerPressed += BeginDrag;
        scrubArea.PointerMoved += Preview;
        scrubArea.PointerReleased += FinishDrag;
        scrubArea.PointerExited += (_, _) => { if (dragging == null) bubble.Visibility = Visibility.Collapsed; };
        scrubArea.PointerCaptureLost += LostDrag;
        scrubArea.PointerCanceled += LostDrag;
        pins.SizeChanged += (_, _) => DrawMarkers();
    }

    private void GoToTime()
    {
        if (!review.TryParse(input.Text, out var target))
        {
            validation.Text = $"请输入 0 到 {Timestamp(review.Duration)} 之间的时间，例如 0.250。";
            input.Focus(FocusState.Programmatic);
            input.SelectAll();
            return;
        }
        timeEntry.Hide();
        Seek(target);
        video.Focus(FocusState.Programmatic);
    }

    private void Display(TimeSpan target, bool publish = true)
    {
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (review.Duration > TimeSpan.Zero && target > review.Duration) target = review.Duration;
        position = target;
        DisplaySubtitle();
        elapsed.Text = Timestamp(target);
        if (seekBar.IsEnabled)
        {
            updating = true;
            seekBar.Value = target.TotalSeconds;
            updating = false;
        }
        if (publish && file != null) PositionChanged?.Invoke(file.MediaId, target);
    }

    private void Seek(TimeSpan target)
    {
        if (player == null || !seekBar.IsEnabled || dragging != null) return;
        bool hadLoop = review.B.HasValue;
        target = review.Seek(target);
        if (hadLoop && !review.B.HasValue) UpdateLoop();
        ended = target == review.Duration;
        if (ended)
        {
            try { player.Pause(); }
            catch (Exception ex) when (MediaError(ex)) { Fail(ex.Message); return; }
            SetPlaying(false);
        }
        else if (!playing) SetPlaying(false);
        if (RequestSeek(player.PlaybackSession, target)) Display(target);
    }

    // Keep one native seek in flight. Repeated arrow presses update the displayed destination
    // immediately, and SeekCompleted submits only the latest destination to the decoder.
    private bool RequestSeek(MediaPlaybackSession session, TimeSpan target)
    {
        if (pendingSeek != null || target == session.Position) return true;
        pendingSeek = target;
        try { session.Position = target; return true; }
        catch (Exception ex) when (MediaError(ex))
        {
            pendingSeek = null;
            ended = false;
            review.Clear();
            UpdateLoop();
            Pause();
            ShowNotice("无法定位到此处 · " + ex.Message);
            return false;
        }
    }

    private void Skip(double seconds) => Seek(review.Skip(position, TimeSpan.FromSeconds(seconds)));

    private TimeSpan PointerTime(PointerRoutedEventArgs args)
    {
        double x = args.GetCurrentPoint(pins).Position.X;
        double fraction = Math.Clamp(x / Math.Max(1, pins.ActualWidth), 0, 1);
        return TimeSpan.FromTicks((long)(fraction * review.Duration.Ticks));
    }

    private void Preview(object sender, PointerRoutedEventArgs args)
    {
        if (dragging != null && dragging != args.Pointer.PointerId) return;
        var target = PointerTime(args);
        double x = args.GetCurrentPoint(scrubArea).Position.X;
        Canvas.SetLeft(bubble, Math.Clamp(x - bubble.Width / 2, 0, Math.Max(0, scrubArea.ActualWidth - bubble.Width)));
        previewTime.Text = Timestamp(target);
        bubble.Visibility = Visibility.Visible;
        if (dragging == null) return;
        updating = true;
        seekBar.Value = target.TotalSeconds;
        updating = false;
        elapsed.Text = previewTime.Text;
        if (file != null) PositionChanged?.Invoke(file.MediaId, target);
        args.Handled = true;
    }

    private void BeginDrag(object sender, PointerRoutedEventArgs args)
    {
        if (player == null || dragging != null || !args.GetCurrentPoint(scrubArea).Properties.IsLeftButtonPressed ||
            !scrubArea.CapturePointer(args.Pointer)) return;
        dragging = args.Pointer.PointerId;
        resumeDrag = playing;
        if (playing)
        {
            try { player.Pause(); }
            catch (Exception ex) when (MediaError(ex)) { Fail(ex.Message); return; }
        }
        seekBar.Focus(FocusState.Pointer);
        state.Text = "正在定位";
        Preview(sender, args);
    }

    private void FinishDrag(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerId != dragging) return;
        var target = PointerTime(args);
        dragging = null;
        scrubArea.ReleasePointerCapture(args.Pointer);
        bubble.Visibility = Visibility.Collapsed;
        Seek(target);
        if (!ended && resumeDrag) Start();
        if (player != null) video.Focus(FocusState.Pointer);
        args.Handled = true;
    }

    private void LostDrag(object sender, PointerRoutedEventArgs args)
    {
        if (dragging == args.Pointer.PointerId) CancelDrag(true);
    }

    private void CancelDrag(bool restore)
    {
        if (dragging == null) return;
        dragging = null;
        scrubArea.ReleasePointerCaptures();
        bubble.Visibility = Visibility.Collapsed;
        Display(position, restore);
        if (restore && resumeDrag) Start(); else SetPlaying(false);
    }

    private void SetStart()
    {
        if (!review.SetStart(position)) { ShowNotice("A 点距视频结尾至少需要 0.25 秒。"); return; }
        UpdateLoop();
    }

    private void SetEnd()
    {
        if (!review.SetEnd(position)) { ShowNotice("请先设置 A 点，B 点至少晚 0.25 秒。"); return; }
        UpdateLoop();
        Seek(review.A!.Value);
    }

    private void UpdateLoop()
    {
        clear.IsEnabled = end.IsEnabled = review.A.HasValue;
        loop.Text = (review.A, review.B) switch
        {
            ({ } a, { } b) => $"循环  ·  A {Timestamp(a)}  –  B {Timestamp(b)}",
            ({ } a, null) => $"A {Timestamp(a)}  ·  请选择至少 0.25 秒后的 B 点",
            _ when start.IsEnabled => "先设置起点 A，再设置终点 B，即可循环播放片段。",
            _ when play.IsEnabled => "此视频不支持定位和区间循环。",
            _ => ""
        };
        DrawMarkers();
    }

    private void DrawMarkers()
    {
        pins.Children.Clear();
        if (pins.ActualWidth <= 0 || review.Duration <= TimeSpan.Zero) return;
        void Pin(TimeSpan time, double width, double height, string brush)
        {
            var pin = new Border { Width = width, Height = height, Background = PluginUi.Brush(brush) };
            Canvas.SetLeft(pin, pins.ActualWidth * time.TotalSeconds / review.Duration.TotalSeconds - width / 2);
            Canvas.SetTop(pin, 32 - height);
            pins.Children.Add(pin);
        }
        if (history != null)
            foreach (var mark in history.Bookmarks) Pin(mark, 2, 5, "Subtle");
        if (review.A is { } a) Pin(a, 3, 23, "Accent");
        if (review.B is { } b) Pin(b, 3, 23, "Accent");
    }

    private void AddBookmark()
    {
        if (history == null) return;
        if (!history.Add(position)) { ShowNotice("已到视频结尾，或 0.25 秒内已有书签。"); return; }
        ShowNotice("已添加书签  ·  " + Timestamp(position));
        SaveHistory();
        marks.Children.Clear();
        UpdateBookmarks();
        DrawMarkers();
    }

    private void UpdateBookmarks()
    {
        int count = history?.Bookmarks.Count ?? 0;
        bookmarks.IsEnabled = count > 0;
        bookmarks.Content = $"书签 ({count})";
        AutomationProperties.SetItemStatus(bookmarks, $"共 {count} 个书签");
    }

    private void ShowBookmarks()
    {
        if (history == null || marks.Children.Count > 0) return;
        foreach (var mark in history.Bookmarks)
        {
            string label = Timestamp(mark);
            var seek = new Button { Content = label, FontFamily = new FontFamily("Consolas") };
            AutomationProperties.SetName(seek, "跳转到书签 " + label);
            seek.Click += (_, _) =>
            {
                markList.Hide();
                Seek(mark);
                video.Focus(FocusState.Programmatic);
            };
            var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
            AutomationProperties.SetName(remove, "删除书签 " + label);
            ToolTipService.SetToolTip(remove, "删除书签");
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { seek, remove } };
            remove.Click += (_, _) =>
            {
                history?.Remove(mark);
                int index = marks.Children.IndexOf(row);
                marks.Children.Remove(row);
                UpdateBookmarks();
                DrawMarkers();
                SaveHistory();
                if (marks.Children.Count == 0) { markList.Hide(); add.Focus(FocusState.Programmatic); }
                else ((StackPanel)marks.Children[Math.Min(index, marks.Children.Count - 1)]).Children[0].Focus(FocusState.Programmatic);
            };
            marks.Children.Add(row);
        }
    }
}
