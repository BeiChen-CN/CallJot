using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using CallJot.Plugins;
using CallJot.Storage;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using Windows.Storage;
using MediaPlayer = Windows.Media.Playback.MediaPlayer;

namespace CallJot.Playback;

internal sealed partial class PlayerDock
{
    internal FrameworkElement View { get; }
    private readonly Border Shade, Sheet, ScrubArea, FocusRing, Bubble;
    private readonly TranslateTransform SheetOffset, CursorOffset, BubbleOffset;
    private readonly Grid Handle, Timeline, Track, Wave;
    private readonly StackPanel Controls, Options, Details, Marks;
    private readonly TextBlock TrackName, State, Elapsed, Duration, HoverTime, LoopStatus, NoMarks, Help;
    private readonly Button Expand, PlayButton, ClearRegion;
    private readonly Polygon LeftShape, RightShape;
    private readonly Microsoft.UI.Xaml.Shapes.Path Envelope, Played;
    private readonly RectangleGeometry PlayedClip;
    private readonly Canvas Pins;
    private readonly Slider SeekBar;
    private readonly FontIcon VolumeIcon;

    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private MediaPlayer? player;
    private MediaSource? source;
    private Windows.Storage.Streams.IRandomAccessStream? opus;
    private readonly IPluginServices services;
    private IPlaybackHistory? history;
    private CancellationTokenSource? loading;
    private string? path;
    private Guid mediaId;
    private RecordingFile? currentFile;
    private TimeSpan duration, position;
    private TimeSpan? openPosition, pendingSeek;
    private bool captureActive, pausedByUser, playing, ready, updating, ended, expanded, scrubbing;
    private double total => duration.TotalSeconds;
    private double volume = .8, speed = 1;
    private long checkpoint;
    private TimeSpan? a, b;
    internal event Action<bool>? VisibilityChanged;
    internal event Action<string>? Notify;
    internal event Action<Guid, TimeSpan>? PositionChanged;

    internal PlayerDock(IPluginServices services)
    {
        this.services = services;
        using var stream = typeof(PlayerDock).Assembly.GetManifestResourceStream("CallJot.Playback.PlayerDock.xaml")
            ?? throw new InvalidOperationException("播放器界面资源缺失。");
        using var markup = new StreamReader(stream);
        View = (FrameworkElement)XamlReader.Load(markup.ReadToEnd());
        T Find<T>(string name) where T : FrameworkElement => View.FindName(name) as T
            ?? throw new InvalidOperationException($"找不到播放器控件 {name}。");

        Shade = Find<Border>(nameof(Shade));
        Sheet = Find<Border>(nameof(Sheet));
        SheetOffset = (TranslateTransform)Sheet.RenderTransform;
        Handle = Find<Grid>(nameof(Handle));
        TrackName = Find<TextBlock>(nameof(TrackName));
        State = Find<TextBlock>(nameof(State));
        Expand = Find<Button>(nameof(Expand));
        Controls = Find<StackPanel>(nameof(Controls));
        PlayButton = Find<Button>(nameof(PlayButton));
        LeftShape = Find<Polygon>(nameof(LeftShape));
        RightShape = Find<Polygon>(nameof(RightShape));
        Timeline = Find<Grid>(nameof(Timeline));
        Elapsed = Find<TextBlock>(nameof(Elapsed));
        Track = Find<Grid>(nameof(Track));
        Wave = Find<Grid>(nameof(Wave));
        Envelope = Find<Microsoft.UI.Xaml.Shapes.Path>(nameof(Envelope));
        Played = Find<Microsoft.UI.Xaml.Shapes.Path>(nameof(Played));
        PlayedClip = (RectangleGeometry)Played.Clip;
        Pins = Find<Canvas>(nameof(Pins));
        CursorOffset = (TranslateTransform)Find<Border>("Cursor").RenderTransform;
        SeekBar = Find<Slider>(nameof(SeekBar));
        ScrubArea = Find<Border>(nameof(ScrubArea));
        FocusRing = Find<Border>(nameof(FocusRing));
        Bubble = Find<Border>(nameof(Bubble));
        BubbleOffset = (TranslateTransform)Bubble.RenderTransform;
        HoverTime = Find<TextBlock>(nameof(HoverTime));
        Duration = Find<TextBlock>(nameof(Duration));
        Options = Find<StackPanel>(nameof(Options));
        VolumeIcon = Find<FontIcon>(nameof(VolumeIcon));
        Details = Find<StackPanel>(nameof(Details));
        ClearRegion = Find<Button>(nameof(ClearRegion));
        LoopStatus = Find<TextBlock>(nameof(LoopStatus));
        NoMarks = Find<TextBlock>(nameof(NoMarks));
        Marks = Find<StackPanel>(nameof(Marks));
        Help = Find<TextBlock>(nameof(Help));

        Shade.Tapped += Dismiss;
        Handle.ManipulationDelta += DragSheet;
        Handle.ManipulationCompleted += FinishDrag;
        Expand.Click += ToggleSheet;
        Find<Button>("CloseButton").Click += ClosePlayer;
        Find<Button>("BackButton").Click += Backward;
        PlayButton.Click += PlayPause;
        Find<Button>("ForwardButton").Click += Forward;
        Track.SizeChanged += TrackResized;
        SeekBar.ValueChanged += SeekChanged;
        SeekBar.GotFocus += SeekFocus;
        SeekBar.LostFocus += SeekFocus;
        ScrubArea.PointerPressed += BeginScrub;
        ScrubArea.PointerMoved += ShowTime;
        ScrubArea.PointerReleased += EndScrub;
        ScrubArea.PointerCaptureLost += CancelScrub;
        ScrubArea.PointerCanceled += CancelScrub;
        var volumeFlyout = (Flyout)Find<Button>("VolumeButton").Flyout;
        var volumeSlider = (Slider)volumeFlyout.Content;
        volumeSlider.ValueChanged += VolumeChanged;
        volumeFlyout.Content = null;
        var tools = new StackPanel { Spacing = 8, Width = 240 };
        tools.Children.Add(volumeSlider);
        channelPanel.Children.Add(remoteGain);
        channelPanel.Children.Add(localGain);
        var reset = new Button { Content = "恢复双轨音量" };
        reset.Click += (_, _) => remoteGain.Value = localGain.Value = 100;
        remoteGain.ValueChanged += (_, _) => ApplyGains();
        localGain.ValueChanged += (_, _) => ApplyGains();
        channelPanel.Children.Add(reset);
        tools.Children.Add(channelPanel);
        tools.Children.Add(skipQuiet);
        tools.Children.Add(threshold);
        tools.Children.Add(minimum);
        var balance = new CheckBox { Content = "响度均衡" };
        var clean = new CheckBox { Content = "轻量降噪与分轨回声抑制" };
        var compare = new Button { Content = "试听当前片段（最长 30 秒）" };
        tools.Children.Add(balance);
        tools.Children.Add(clean);
        tools.Children.Add(compare);
        tools.Children.Add(new TextBlock { Text = "均不勾选试听原声，关闭菜单停止试听。", TextWrapping = TextWrapping.Wrap });
        volumeFlyout.Content = new ScrollViewer { Content = tools, MaxHeight = 530 };
        compare.Click += async (_, _) => await CompareAsync(balance.IsChecked == true, clean.IsChecked == true);
        volumeFlyout.Closed += (_, _) => StopComparison();
        var rate = Find<ComboBox>("Rate");
        rate.ItemsSource = new[] { "0.5×", "0.75×", "1×", "1.25×", "1.5×", "1.75×", "2×" };
        rate.SelectedIndex = 2;
        rate.SelectionChanged += RateChanged;
        Find<Button>("StartButton").Click += SetStart;
        Find<Button>("EndButton").Click += SetEnd;
        ClearRegion.Click += ClearLoop;
        Find<Button>("ExportRegion").Click += (_, _) =>
        {
            if (a == null || b == null) { LoopStatus.Text = "请先设置 A、B 点"; return; }
            if (services is IClipHost host && currentFile != null) host.ExportClip(currentFile, a.Value, b.Value);
        };
        Find<Button>("BookmarkButton").Click += Bookmark;
        clock.Tick += (_, _) => Tick();
        InitWave();
        Morph(false, false);
        PlayButton.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, (_, _) =>
        {
            if (services.AnimationsEnabled) PlayButton.Scale = new(PlayButton.IsPressed ? .96f : 1);
        });
        PlayButton.CenterPoint = new(22, 22, 0);
    }

    internal async void Open(RecordingFile file, TimeSpan? startAt = null)
    {
        if (captureActive) { Notify?.Invoke("录音期间已暂停回放，结束录音后可继续播放。"); return; }
        if (file.Length is not { } length || length <= TimeSpan.Zero) return;
        if (startAt.HasValue && expanded) SetExpanded(false, false);
        if (file.MediaId == mediaId && file.Path == path)
        {
            if (startAt is not { } target) { Toggle(); return; }
            pausedByUser = false;
            if (!ready) { openPosition = target; return; }
            CancelScrubbing();
            Seek(target);
            if (!ended && (!playing || player?.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)) Start();
            return;
        }
        Release();
        var token = (loading = new()).Token;
        path = file.Path;
        separateTracks = file.SplitChannels == true;
        channelPanel.Visibility = separateTracks ? Visibility.Visible : Visibility.Collapsed;
        remoteGain.Value = localGain.Value = 100;
        ToolTipService.SetToolTip(Track, separateTracks ? "上轨：通话应用 · 下轨：麦克风" : "录制波形");
        mediaId = file.MediaId;
        currentFile = file;
        openPosition = startAt;
        duration = length;
        TrackName.Text = file.Name;
        Help.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(TrackName, file.Path);
        State.Text = "加载中…";
        View.Visibility = Visibility.Visible;
        VisibilityChanged?.Invoke(true);
        SetReady(false);
        updating = true;
        SeekBar.Maximum = total;
        updating = false;
        Duration.Text = Clock(total);
        SetPosition(TimeSpan.Zero);
        try
        {
            StorageFile? storage = null;
            if (Audio.OpusStream.IsOpus(file.Path))
            {
                var stream = await Task.Run(() => new OpusPlaybackStream(file.Path), token);
                if (token.IsCancellationRequested) { stream.Dispose(); return; }
                opus = stream.AsRandomAccessStream();
            }
            else storage = await StorageFile.GetFileFromPathAsync(file.Path);
            if (token.IsCancellationRequested) return;
            try { history = services.LoadHistory(file, duration); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Notify?.Invoke("无法读取回听记录 · " + ex.Message);
            }
            UpdateMarks();
            ResetLoop();
            LoadWaveform(file.Path, token);
            var queue = View.DispatcherQueue;
            var current = player = new MediaPlayer { AutoPlay = false, Volume = volume, AudioCategory = MediaPlayerAudioCategory.Media };
            current.CommandManager.IsEnabled = false;
            ApplyGains();
            current.MediaOpened += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current) return;
                var target = openPosition;
                openPosition = null;
                SetReady(true);
                Seek(target ?? history?.Resume ?? TimeSpan.Zero);
                if (player != current) return;
                if (!captureActive && !pausedByUser && !ended) Start();
                if (!target.HasValue && !pausedByUser) PlayButton.Focus(FocusState.Programmatic);
            });
            current.PlaybackSession.SeekCompleted += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current || pendingSeek is not { } requested) return;
                pendingSeek = null;
                if (requested != position) RequestSeek(current.PlaybackSession, position);
            });
            current.MediaEnded += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current || !ready || !playing || pendingSeek.HasValue) return;
                if (a.HasValue && b.HasValue) { Seek(a.Value); Start(); return; }
                ended = true;
                SetPosition(duration);
                StopClock();
                State.Text = "播放完毕";
                Save();
            });
            current.MediaFailed += (_, error) =>
            {
                var reason = error.ErrorMessage;
                queue.TryEnqueue(() => { if (player == current) Fail(reason); });
            };
            current.Source = source = opus != null ? MediaSource.CreateFromStream(opus, "audio/wav") : MediaSource.CreateFromStorageFile(storage!);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested) Fail(ex.Message);
        }
    }

    private void SetReady(bool value)
    {
        ready = SeekBar.IsEnabled = Expand.IsEnabled = value;
        foreach (var button in Controls.Children.OfType<Button>()) button.IsEnabled = value;
        Details.IsHitTestVisible = value;
    }

    private void Fail(string reason)
    {
        Shutdown();
        Notify?.Invoke("无法播放录音 · " + reason);
    }

    internal void SetCaptureActive(bool busy)
    {
        captureActive = busy;
        if (busy) StopComparison();
        if (busy && path != null) Pause();
        if (ready && !playing) State.Text = busy ? "录音中，回放已暂停" : "已暂停";
    }

    private void Start()
    {
        StopComparison();
        if (!ready || player == null || captureActive) return;
        if (ended || position >= duration) Seek(a ?? TimeSpan.Zero);
        if (player == null) return;
        pausedByUser = false;
        player.PlaybackSession.PlaybackRate = speed;
        player.Play();
        playing = true;
        State.Text = "正在播放";
        Morph(true);
        checkpoint = Environment.TickCount64;
        clock.Start();
    }

    private void StopClock()
    {
        clock.Stop();
        if (playing) Morph(false);
        playing = false;
    }

    internal void Pause()
    {
        pausedByUser = true;
        if (!playing || player == null) return;
        player.Pause();
        StopClock();
        State.Text = "已暂停";
        SyncPosition();
        Save();
    }

    private void Toggle() { if (playing) Pause(); else Start(); }
    private void PlayPause(object sender, RoutedEventArgs args) => Toggle();
    private void Forward(object sender, RoutedEventArgs args) => Jump(10);
    private void Backward(object sender, RoutedEventArgs args) => Jump(-10);
    private void Jump(int delta)
    {
        var target = position + TimeSpan.FromSeconds(delta);
        if (a is { } start && target < start) target = start;
        if (b is { } end && target >= end) target = end - TimeSpan.FromMilliseconds(1);
        Seek(target);
    }
    private void ClosePlayer(object sender, RoutedEventArgs args) => Shutdown();

    internal void Shutdown()
    {
        Release();
        SetExpanded(false, false);
        View.Visibility = Visibility.Collapsed;
        VisibilityChanged?.Invoke(false);
    }

    private void CancelScrubbing()
    {
        if (!scrubbing) return;
        scrubbing = false;
        ScrubArea.ReleasePointerCaptures();
    }

    private void Release()
    {
        StopComparison();
        CancelScrubbing();
        if (ready) Save();
        StopClock();
        loading?.Cancel();
        loading?.Dispose();
        loading = null;
        var previous = player;
        player = null;
        previous?.Dispose();
        source?.Dispose();
        source = null;
        opus?.Dispose();
        opus = null;
        history = null;
        path = null;
        currentFile = null;
        mediaId = default;
        openPosition = pendingSeek = null;
        ready = ended = pausedByUser = false;
        peaks = [];
        rightPeaks = null;
        Envelope.Data = Played.Data = null;
        Pins.Children.Clear();
        Marks.Children.Clear();
        a = b = null;
    }

    private void Save()
    {
        if (history == null) return;
        history.Resume = ended ? TimeSpan.Zero : position;
        try { history.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify?.Invoke("无法保存播放位置和书签 · " + ex.Message);
        }
    }

    private void Tick()
    {
        if (!playing || player == null || scrubbing || pendingSeek.HasValue) return;
        var now = player.PlaybackSession.Position;
        if (a.HasValue && now >= b) Seek(a.Value);
        else if (skipQuiet.IsChecked == true && !b.HasValue && WaveformReader.QuietEnd(peaks, rightPeaks, total, now.TotalSeconds,
            Math.Pow(10, threshold.Value / 20), minimum.Value) is double end) Seek(TimeSpan.FromSeconds(end));
        else SetPosition(Clamp(now));
        if (Environment.TickCount64 - checkpoint >= 10000) { checkpoint = Environment.TickCount64; Save(); }
    }

    private static string Clock(double seconds) => RecordingFile.FormatDuration(TimeSpan.FromSeconds(seconds));
    private TimeSpan Clamp(TimeSpan target) => target < TimeSpan.Zero ? TimeSpan.Zero : target > duration ? duration : target;

    private void SyncPosition()
    {
        if (player == null || !ready) return;
        SetPosition(pendingSeek.HasValue || ended || scrubbing ? position : Clamp(player.PlaybackSession.Position));
    }

    private void SetPosition(TimeSpan target)
    {
        if ((long)position.TotalSeconds != (long)target.TotalSeconds || target == TimeSpan.Zero)
            Elapsed.Text = RecordingFile.FormatDuration(target);
        position = target;
        updating = true;
        SeekBar.Value = position.TotalSeconds;
        updating = false;
        DrawCursor();
        if (ready) PositionChanged?.Invoke(mediaId, position);
    }

    private void Seek(double seconds) => Seek(TimeSpan.FromSeconds(seconds));

    private void Seek(TimeSpan target)
    {
        if (!ready || player == null) return;
        target = Clamp(target);
        if (b.HasValue && (target < a || target >= b)) ResetLoop();
        ended = target == duration;
        if (ended)
        {
            if (playing) player.Pause();
            StopClock();
            State.Text = "播放完毕";
        }
        else if (!playing) State.Text = captureActive ? "录音中，回放已暂停" : "已暂停";
        RequestSeek(player.PlaybackSession, target);
        if (ready) SetPosition(target);
    }

    // Only submit the latest destination once the previous native seek has settled.
    private void RequestSeek(MediaPlaybackSession session, TimeSpan target)
    {
        if (pendingSeek.HasValue || target == session.Position) return;
        if (!session.CanSeek) { Fail("此录音不支持定位。"); return; }
        pendingSeek = target;
        try { session.Position = target; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            Fail("无法定位到此处 · " + ex.Message);
        }
    }

    private void SeekChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!updating && ready) Seek(args.NewValue);
    }

    private void RateChanged(object sender, SelectionChangedEventArgs args)
    {
        if (sender is not ComboBox { SelectedIndex: >= 0 and <= 6 } combo) return;
        speed = .5 + .25 * combo.SelectedIndex;
        if (!ready || player == null) return;
        player.PlaybackSession.PlaybackRate = speed;
        SyncPosition();
    }

    private bool separateTracks;
    private readonly StackPanel channelPanel = new() { Spacing = 4 };
    private readonly Slider remoteGain = new() { Header = "上轨 · 对方", Maximum = 100, Value = 100 };
    private readonly Slider localGain = new() { Header = "下轨 · 我方", Maximum = 100, Value = 100 };
    private readonly CheckBox skipQuiet = new() { Content = "跳过静音" };
    private readonly Slider threshold = new() { Header = "静音阈值 (dB)", Minimum = -65, Maximum = -25, Value = -48 };
    private readonly Slider minimum = new() { Header = "最短静音（秒）", Minimum = .5, Maximum = 5, StepFrequency = .5, Value = 1.5 };
    private void ApplyGains()
    {
        double remote = separateTracks ? remoteGain.Value / 100 : 1;
        double local = separateTracks ? localGain.Value / 100 : 1;
        double highest = Math.Max(remote, local);
        double balance = highest > 0 ? (local - remote) / highest : 0;
        void Apply(MediaPlayer? target)
        {
            if (target == null) return;
            target.Volume = volume * highest;
            target.AudioBalance = balance;
        }
        Apply(player);
        Apply(comparison);
    }
    private CancellationTokenSource? comparing;
    private MediaPlayer? comparison;
    private Windows.Storage.Streams.IRandomAccessStream? previewStream;
    private MediaSource? previewSource;

    private void StopComparison()
    {
        comparing?.Cancel();
        comparing = null;
        comparison?.Dispose();
        comparison = null;
        previewSource?.Dispose();
        previewSource = null;
        previewStream?.Dispose();
        previewStream = null;
    }

    private async Task CompareAsync(bool balance, bool clean)
    {
        if (captureActive || !ready || path is not { } file) return;
        Pause();
        StopComparison();
        using var cancel = comparing = new(TimeSpan.FromSeconds(6));
        var start = position;
        bool split = separateTracks;
        try
        {
            var wave = await Task.Run(() => ListeningPreview.Render(file, start, split, balance, clean, cancel.Token), cancel.Token);
            if (cancel.IsCancellationRequested || captureActive) { wave.Dispose(); return; }
            previewStream = wave.AsRandomAccessStream();
            previewSource = MediaSource.CreateFromStream(previewStream, "audio/wav");
            comparison = new MediaPlayer { AutoPlay = false, Volume = volume, Source = previewSource };
            comparison.CommandManager.IsEnabled = false;
            ApplyGains();
            comparison.Play();
        }
        catch (OperationCanceledException) { if (comparing == cancel) Notify?.Invoke("试听处理超时，原录音未修改"); }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        { if (comparing == cancel) { StopComparison(); Notify?.Invoke("试听失败 · " + e.Message); } }
        finally { if (comparing == cancel) comparing = null; }
    }
    private void VolumeChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        volume = args.NewValue / 100;
        ApplyGains();
        VolumeIcon.Glyph = volume == 0 ? "\uE74F" : "\uE767";
    }

    private void SetStart(object sender, RoutedEventArgs args)
    {
        if (duration - position < TimeSpan.FromMilliseconds(250)) { LoopStatus.Text = "请将 A 点设在结束前至少 0.25 秒"; return; }
        a = position;
        b = null;
        ClearRegion.IsEnabled = true;
        LoopStatus.Text = $"A {RecordingFile.FormatDuration(position)} · 请选择结束位置";
        DrawPins();
    }

    private void SetEnd(object sender, RoutedEventArgs args)
    {
        if (!a.HasValue || position - a.Value < TimeSpan.FromMilliseconds(250)) { LoopStatus.Text = "请先设置 A 点，B 点至少晚 0.25 秒"; return; }
        b = position;
        LoopStatus.Text = $"循环 {RecordingFile.FormatDuration(a.Value)} – {RecordingFile.FormatDuration(position)}";
        DrawPins();
        Seek(a.Value);
    }

    private void ClearLoop(object sender, RoutedEventArgs args) => ResetLoop();
    private void ResetLoop()
    {
        a = b = null;
        ClearRegion.IsEnabled = false;
        LoopStatus.Text = "";
        DrawPins();
    }

    private void Bookmark(object sender, RoutedEventArgs args)
    {
        if (history == null || !history.Add(position))
        {
            Help.Text = history == null ? "无法读取书签" : "该位置已有书签或已到结尾";
            Help.Visibility = Visibility.Visible;
            return;
        }
        Help.Visibility = Visibility.Collapsed;
        Save();
        UpdateMarks();
        Marks.Children.Last().StartBringIntoView();
    }

    private void UpdateMarks()
    {
        Marks.Children.Clear();
        NoMarks.Visibility = history?.Bookmarks.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (history == null) return;
        foreach (var mark in history.Bookmarks)
        {
            string label = Clock(mark.TotalSeconds) + $".{mark.Milliseconds / 100}";
            var group = new StackPanel { Orientation = Orientation.Horizontal };
            var jump = new Button { Content = label };
            jump.Click += (_, _) => Seek(mark);
            var delete = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 12 } };
            AutomationProperties.SetName(delete, "删除书签 " + label);
            ToolTipService.SetToolTip(delete, "删除书签");
            delete.Click += (_, _) => { history?.Remove(mark); Save(); UpdateMarks(); Help.Visibility = Visibility.Collapsed; };
            group.Children.Add(jump);
            group.Children.Add(delete);
            Marks.Children.Add(group);
        }
        DrawPins();
    }

    internal void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        if (!ready || args.Handled) return;
        if (args.Key == VirtualKey.Escape && expanded) { SetExpanded(false); args.Handled = true; return; }
        if (args.Key is not (VirtualKey.Space or VirtualKey.Left or VirtualKey.Right)) return;
        for (var node = args.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox or PasswordBox or ComboBox or ToggleSwitch or NavigationViewItem ||
                node is Slider && node != SeekBar || args.Key == VirtualKey.Space && node is ButtonBase) return;
        }
        if (args.Key == VirtualKey.Space) Toggle();
        else Jump(args.Key == VirtualKey.Left ? -10 : 10);
        args.Handled = true;
    }
}
