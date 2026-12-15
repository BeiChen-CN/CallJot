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
    private readonly IPluginServices services;
    private IPlaybackHistory? history;
    private CancellationTokenSource? loading;
    private string? path;
    private bool captureActive, playing, ready, updating, ended, expanded, scrubbing;
    private double total, position, volume = .8, speed = 1;
    private long checkpoint;
    private double? a, b;
    internal event Action<bool>? VisibilityChanged;
    internal event Action<string>? Notify;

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
        ((Slider)volumeFlyout.Content).ValueChanged += VolumeChanged;
        var rate = Find<ComboBox>("Rate");
        rate.ItemsSource = new[] { "0.5×", "0.75×", "1×", "1.25×", "1.5×", "1.75×", "2×" };
        rate.SelectedIndex = 2;
        rate.SelectionChanged += RateChanged;
        Find<Button>("StartButton").Click += SetStart;
        Find<Button>("EndButton").Click += SetEnd;
        ClearRegion.Click += ClearLoop;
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

    internal async void Open(RecordingFile file)
    {
        if (captureActive) { Notify?.Invoke("录音期间已暂停回放，结束录音后可继续播放。"); return; }
        if (file.Length is not { } duration || duration <= TimeSpan.Zero) return;
        if (file.Path == path) { Toggle(); return; }
        Release();
        var token = (loading = new()).Token;
        path = file.Path;
        total = duration.TotalSeconds;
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
        SetPosition(0);
        try
        {
            var storage = await StorageFile.GetFileFromPathAsync(file.Path);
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
            current.MediaOpened += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current) return;
                SetReady(true);
                Seek(history?.Resume.TotalSeconds ?? 0);
                if (!captureActive) Start(); else State.Text = "录音中，回放已暂停";
                PlayButton.Focus(FocusState.Programmatic);
            });
            current.MediaEnded += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current || !ready) return;
                if (a.HasValue && b.HasValue && playing) { Seek(a.Value); Start(); return; }
                ended = true;
                SetPosition(total);
                StopClock();
                State.Text = "播放完毕";
                Save();
            });
            current.MediaFailed += (_, error) =>
            {
                var reason = error.ErrorMessage;
                queue.TryEnqueue(() => { if (player == current) Fail(reason); });
            };
            current.Source = source = MediaSource.CreateFromStorageFile(storage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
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
        if (busy && playing) Pause();
        if (ready && !playing) State.Text = busy ? "录音中，回放已暂停" : "已暂停";
    }

    private void Start()
    {
        if (!ready || player == null || captureActive) return;
        if (ended || position >= total) Seek(a ?? 0);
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
        if (!playing || player == null) return;
        player.Pause();
        StopClock();
        State.Text = "已暂停";
        Save();
    }

    private void Toggle() { if (playing) Pause(); else Start(); }
    private void PlayPause(object sender, RoutedEventArgs args) => Toggle();
    private void Forward(object sender, RoutedEventArgs args) => Jump(10);
    private void Backward(object sender, RoutedEventArgs args) => Jump(-10);
    private void Jump(int delta) => Seek(Math.Clamp(position + delta, a ?? 0, b ?? total));
    private void ClosePlayer(object sender, RoutedEventArgs args) => Shutdown();

    internal void Shutdown()
    {
        Release();
        SetExpanded(false, false);
        View.Visibility = Visibility.Collapsed;
        VisibilityChanged?.Invoke(false);
    }

    private void Release()
    {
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
        history = null;
        path = null;
        ready = ended = scrubbing = false;
        peaks = [];
        Envelope.Data = Played.Data = null;
        Pins.Children.Clear();
        Marks.Children.Clear();
        a = b = null;
    }

    private void Save()
    {
        if (history == null) return;
        history.Resume = ended ? TimeSpan.Zero : TimeSpan.FromSeconds(position);
        try { history.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify?.Invoke("无法保存播放位置和书签 · " + ex.Message);
        }
    }

    private void Tick()
    {
        if (!playing || player == null || scrubbing) return;
        double now = player.PlaybackSession.Position.TotalSeconds;
        if (a.HasValue && now >= b) Seek(a.Value);
        else SetPosition(Math.Clamp(now, 0, total));
        if (Environment.TickCount64 - checkpoint >= 10000) { checkpoint = Environment.TickCount64; Save(); }
    }

    private static string Clock(double seconds) => RecordingFile.FormatDuration(TimeSpan.FromSeconds(seconds));
    private void SetPosition(double seconds)
    {
        if ((int)position != (int)seconds || Elapsed.Text.Length == 0 || seconds == 0) Elapsed.Text = Clock(seconds);
        position = seconds;
        updating = true;
        SeekBar.Value = position;
        updating = false;
        DrawCursor();
    }

    private void Seek(double target)
    {
        if (!ready || player == null) return;
        target = Math.Clamp(target, 0, total);
        if (b.HasValue && (target < a || target > b)) ResetLoop();
        ended = false;
        player.PlaybackSession.Position = TimeSpan.FromSeconds(target);
        SetPosition(target);
        if (!playing) State.Text = captureActive ? "录音中，回放已暂停" : "已暂停";
    }

    private void SeekChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!updating && ready) Seek(args.NewValue);
    }

    private void RateChanged(object sender, SelectionChangedEventArgs args)
    {
        if (sender is not ComboBox { SelectedIndex: >= 0 and <= 6 } combo) return;
        speed = .5 + .25 * combo.SelectedIndex;
        if (ready && player != null) player.PlaybackSession.PlaybackRate = speed;
    }

    private void VolumeChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        volume = args.NewValue / 100;
        if (player != null) player.Volume = volume;
        VolumeIcon.Glyph = volume == 0 ? "\uE74F" : "\uE767";
    }

    private void SetStart(object sender, RoutedEventArgs args)
    {
        if (total - position < .25) { LoopStatus.Text = "请将 A 点设在结束前至少 0.25 秒"; return; }
        a = position;
        b = null;
        ClearRegion.IsEnabled = true;
        LoopStatus.Text = $"A {Clock(position)} · 请选择结束位置";
        DrawPins();
    }

    private void SetEnd(object sender, RoutedEventArgs args)
    {
        if (!a.HasValue || position - a < .25) { LoopStatus.Text = "请先设置 A 点，B 点至少晚 0.25 秒"; return; }
        b = position;
        LoopStatus.Text = $"循环 {Clock(a.Value)} – {Clock(b.Value)}";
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
        if (history == null || !history.Add(TimeSpan.FromSeconds(position)))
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
            jump.Click += (_, _) => Seek(mark.TotalSeconds);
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
