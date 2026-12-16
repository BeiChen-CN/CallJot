using System.Runtime.InteropServices;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using static CallJot.Plugins.VideoReview;

namespace CallJot.Plugins;

internal sealed partial class VideoPlayerPlugin : IPlayerPlugin, ITimelinePlayer
{
    private readonly MediaPlayerElement video;
    private readonly Button back, play, goTo, mute, add, start, end, clear, fullScreen;
    private readonly DropDownButton bookmarks;
    private readonly ProgressRing loading;
    private readonly TextBlock state, loop, elapsed, previewTime;
    private readonly Slider seekBar, volume;
    private readonly ComboBox rate, scale;
    private readonly Border scrubArea, bubble, notice, failure;
    private readonly Grid header, footer, stage;
    private readonly Canvas pins;
    private readonly Flyout help;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer dismiss = new() { Interval = TimeSpan.FromSeconds(4) };
    private MediaPlayer? player;
    private RecordingFile? file;
    private readonly IPluginServices services;
    private IPlaybackHistory? history;
    private VideoReview review = new(TimeSpan.Zero);
    private TimeSpan position;
    private double audibleVolume = 80;
    private TimeSpan? openPosition, pendingSeek;
    private bool captureActive, pausedByUser, playing, ended, updating;

    public event Action<bool>? VisibilityChanged;
    public event Action<string>? Notify;
    public event Action<Guid, TimeSpan>? PositionChanged;
    public FrameworkElement View { get; }

    private T Find<T>(string name) where T : FrameworkElement => View.FindName(name) as T
        ?? throw new InvalidOperationException($"找不到视频播放器控件 {name}。");

    public VideoPlayerPlugin(IPluginServices services)
    {
        this.services = services;
        using var stream = typeof(VideoPlayerPlugin).Assembly.GetManifestResourceStream("CallJot.Plugins.VideoPlayer.xaml")
            ?? throw new InvalidOperationException("视频播放器界面资源缺失。");
        using var reader = new StreamReader(stream);
        View = (FrameworkElement)XamlReader.Load(reader.ReadToEnd());
        video = Find<MediaPlayerElement>("Video");
        stage = Find<Grid>("Stage");
        subtitleLine = Find<TextBlock>("SubtitleLine");
        subtitleBox = Find<Border>("SubtitleBox");
        header = Find<Grid>("Header");
        footer = Find<Grid>("Footer");
        loading = Find<ProgressRing>("Loading");
        failure = Find<Border>("Failure");
        notice = Find<Border>("Notice");
        state = Find<TextBlock>("State");
        elapsed = Find<TextBlock>("Elapsed");
        previewTime = Find<TextBlock>("PreviewTime");
        loop = Find<TextBlock>("Loop");
        back = Find<Button>("Back");
        play = Find<Button>("Play");
        goTo = Find<Button>("GoTo");
        mute = Find<Button>("Mute");
        add = Find<Button>("Add");
        bookmarks = Find<DropDownButton>("Bookmarks");
        start = Find<Button>("Start");
        end = Find<Button>("End");
        clear = Find<Button>("Clear");
        Find<Button>("ExportRegion").Click += (_, _) =>
        {
            if (review.A == null || review.B == null) { loop.Text = "请先设置 A、B 点"; return; }
            if (services is IClipHost host && file != null) host.ExportClip(file, review.A.Value, review.B.Value);
        };
        fullScreen = Find<Button>("FullScreen");
        scale = Find<ComboBox>("Scale");
        rate = Find<ComboBox>("Rate");
        volume = Find<Slider>("Volume");
        seekBar = Find<Slider>("SeekBar");
        scrubArea = Find<Border>("ScrubArea");
        bubble = Find<Border>("Bubble");
        pins = Find<Canvas>("Pins");
        help = (Flyout)Find<Button>("Help").Flyout;

        back.Click += (_, _) => Shutdown();
        Find<Button>("Retry").Click += (_, _) => { if (file != null) OpenCore(file, openPosition); };
        play.Click += (_, _) => Toggle();
        Find<Button>("Previous").Click += (_, _) => Skip(-10);
        Find<Button>("Next").Click += (_, _) => Skip(10);
        rate.ItemsSource = new[] { "0.5×", "0.75×", "1×", "1.25×", "1.5×", "1.75×", "2×" };
        rate.SelectedIndex = 2;
        rate.SelectionChanged += (_, _) => SetRate();
        scale.SelectionChanged += (_, _) => video.Stretch = scale.SelectedIndex == 1 ? Stretch.UniformToFill : Stretch.Uniform;
        mute.Click += (_, _) => ToggleMute();
        volume.ValueChanged += (_, _) => UpdateVolume();
        UpdateVolume();
        start.Click += (_, _) => SetStart();
        end.Click += (_, _) => SetEnd();
        clear.Click += (_, _) => { review.Clear(); UpdateLoop(); };
        add.Click += (_, _) => AddBookmark();
        ConfigureReview();
        ConfigureDisplay();
        clock.Tick += (_, _) => Tick();
        dismiss.Tick += (_, _) => { dismiss.Stop(); notice.Visibility = Visibility.Collapsed; };
    }

    public void Open(RecordingFile recording) => OpenCore(recording, null);
    public void OpenAt(RecordingFile file, TimeSpan position) => OpenCore(file, position);

    private async void OpenCore(RecordingFile recording, TimeSpan? startAt)
    {
        if (captureActive) { Notify?.Invoke("录制期间无法播放视频。"); return; }
        if (startAt is { } target && player != null && file != null && file.MediaId == recording.MediaId && file.Path == recording.Path)
        {
            pausedByUser = false;
            openPosition = target;
            if (loading.IsActive) return;
            CancelDrag(false);
            SeekAndPlay(target);
            return;
        }
        if (file != null) Shutdown();
        file = recording;
        openPosition = startAt;
        pausedByUser = false;
        Find<TextBlock>("Title").Text = recording.Name;
        ToolTipService.SetToolTip(Find<TextBlock>("Title"), recording.Path);
        Find<TextBlock>("Metadata").Text = recording.Format;
        failure.Visibility = Visibility.Collapsed;
        scale.SelectedIndex = 0;
        loading.IsActive = true;
        SetReady(false);
        state.Text = "正在打开";
        View.Visibility = Visibility.Visible;
        VisibilityChanged?.Invoke(true);
        if (!startAt.HasValue) back.Focus(FocusState.Programmatic);
        MediaPlayer? current = null;
        try
        {
            current = player = new MediaPlayer { AutoPlay = false, Volume = volume.Value / 100 };
            var queue = video.DispatcherQueue;
            current.MediaOpened += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current) return;
                try { OnOpened(current, recording); }
                catch (Exception ex) when (MediaError(ex)) { Fail(ex.Message); }
            });
            current.MediaFailed += (_, args) =>
            {
                string reason = string.IsNullOrWhiteSpace(args.ErrorMessage) ? "文件损坏或格式不受支持" : args.ErrorMessage;
                queue.TryEnqueue(() => { if (player == current) Fail(reason); });
            };
            current.MediaEnded += (_, _) => queue.TryEnqueue(() => { if (player == current) OnEnded(); });
            current.PlaybackSession.SeekCompleted += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current || pendingSeek is not { } requested) return;
                pendingSeek = null;
                if (requested != position) RequestSeek(current.PlaybackSession, position);
            });
            current.PlaybackSession.PlaybackStateChanged += (_, _) => queue.TryEnqueue(() =>
            {
                if (player != current || loading.IsActive || dragging != null) return;
                switch (current.PlaybackSession.PlaybackState)
                {
                    case MediaPlaybackState.Playing:
                        ended = pausedByUser = false;
                        SetPlaying(true);
                        break;
                    case MediaPlaybackState.Paused:
                        SetPlaying(false);
                        SyncPosition();
                        break;
                    case MediaPlaybackState.Buffering: state.Text = "正在缓冲"; break;
                }
            });
            video.SetMediaPlayer(current);
            var storage = await StorageFile.GetFileFromPathAsync(recording.Path);
            // Closing or starting a recording invalidates the outstanding file request.
            if (player == current) video.Source = MediaSource.CreateFromStorageFile(storage);
        }
        catch (Exception ex) when (MediaError(ex))
        {
            if (player == current) Fail(ex.Message);
        }
    }

    private static bool MediaError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or COMException or NotSupportedException;

    private void OnOpened(MediaPlayer current, RecordingFile recording)
    {
        var session = current.PlaybackSession;
        review = new(session.NaturalDuration > TimeSpan.Zero ? session.NaturalDuration : recording.Length.GetValueOrDefault());
        string size = session.NaturalVideoWidth > 0 ? $"  ·  {session.NaturalVideoWidth} × {session.NaturalVideoHeight}" : "";
        Find<TextBlock>("Metadata").Text = $"{recording.Format}{size}  ·  {recording.Size}";
        if (session.CanSeek && review.Duration > TimeSpan.Zero)
        {
            try { history = services.LoadHistory(recording, review.Duration); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowNotice("无法读取视频书签 · " + ex.Message);
            }
        }
        loading.IsActive = false;
        SetReady(true);
        SetRate(false);
        if (openPosition is { } target) SeekAndPlay(target);
        else
        {
            if (history != null && history.Resume > TimeSpan.Zero) Seek(history.Resume);
            else Display(TimeSpan.Zero);
            if (player != current) return;
            if (!pausedByUser) Start(); else SetPlaying(false);
            if (!pausedByUser && !Choosing) video.Focus(FocusState.Programmatic);
        }
    }

    private void SeekAndPlay(TimeSpan target)
    {
        if (!seekBar.IsEnabled)
        {
            Pause();
            ShowNotice("此视频不支持定位，无法跳转到所选时间。");
            return;
        }
        Seek(target);
        if (!pausedByUser && !ended) Start();
    }

    private void SetReady(bool ready)
    {
        bool available = ready && player!.PlaybackSession.CanSeek && review.Duration > TimeSpan.Zero;
        video.IsEnabled = play.IsEnabled = rate.IsEnabled = scale.IsEnabled = fullScreen.IsEnabled = ready;
        add.IsEnabled = history != null;
        goTo.IsEnabled = seekBar.IsEnabled = scrubArea.IsHitTestVisible = start.IsEnabled = available;
        Find<Button>("Previous").IsEnabled = Find<Button>("Next").IsEnabled = available;
        updating = true;
        seekBar.Maximum = available ? review.Duration.TotalSeconds : 1;
        seekBar.Value = 0;
        updating = false;
        if (!ready) Find<FontIcon>("PlayIcon").Glyph = "\uE768";
        Find<TextBlock>("Duration").Text = Timestamp(review.Duration);
        Display(TimeSpan.Zero, false);
        UpdateBookmarks();
        UpdateLoop();
    }

    private void SetRate(bool publish = true)
    {
        if (player == null || loading.IsActive || rate.SelectedIndex < 0) return;
        double speed = .5 + rate.SelectedIndex * .25;
        var session = player.PlaybackSession;
        try
        {
            if (speed == 1 || session.IsSupportedPlaybackRateRange(speed, speed))
            {
                session.PlaybackRate = speed;
                if (publish) SyncPosition();
                return;
            }
        }
        catch (Exception ex) when (MediaError(ex))
        {
            if (speed == 1) { ShowNotice("无法恢复正常速度 · " + ex.Message); return; }
        }
        ShowNotice("此视频不支持该倍速，已切换至正常速度。");
        rate.SelectedIndex = 2;
    }

    private void ToggleMute() => volume.Value = volume.Value > 0 ? 0 : audibleVolume;

    private void UpdateVolume()
    {
        double level = volume.Value;
        if (level > 0) audibleVolume = level;
        if (player != null) player.Volume = level / 100;
        Find<FontIcon>("VolumeIcon").Glyph = level == 0 ? "\uE74F" : "\uE767";
        Find<TextBlock>("VolumeText").Text = $"{level:0}%";
        AutomationProperties.SetName(mute, level == 0 ? "恢复音量" : "静音");
    }

    private void Toggle()
    {
        if (playing) Pause(); else Start();
    }

    private void Start()
    {
        if (player == null || captureActive || loading.IsActive) return;
        if (ended && seekBar.IsEnabled) Seek(TimeSpan.Zero);
        ended = pausedByUser = false;
        try { player.Play(); }
        catch (Exception ex) when (MediaError(ex)) { Fail(ex.Message); return; }
        SetPlaying(true);
    }

    private void SetPlaying(bool value)
    {
        playing = value;
        state.Text = ended ? "播放完毕" : playing ? "正在播放" : "已暂停";
        Find<FontIcon>("PlayIcon").Glyph = playing ? "\uE769" : "\uE768";
        AutomationProperties.SetItemStatus(play, state.Text);
        if (value) clock.Start();
        else { clock.Stop(); RevealControls(); }
    }

    public void Pause()
    {
        pausedByUser = true;
        if (player == null || loading.IsActive) return;
        CancelDrag(false);
        try { player.Pause(); }
        catch (Exception ex) when (MediaError(ex)) { Fail(ex.Message); return; }
        SetPlaying(false);
        SyncPosition();
        SaveHistory();
    }

    private void SyncPosition()
    {
        if (player == null || loading.IsActive || dragging != null) return;
        Display(pendingSeek.HasValue || ended ? position : player.PlaybackSession.Position);
    }

    private void Tick()
    {
        if (player == null || !playing || dragging != null) return;
        HideIdleControls();
        if (pendingSeek != null) return;
        var now = player.PlaybackSession.Position;
        if (review.B is { } stop && stop < review.Duration && now >= stop) Seek(review.A!.Value);
        else Display(now);
    }

    private void OnEnded()
    {
        if (dragging != null || pausedByUser || pendingSeek != null && position < review.Duration) return;
        pendingSeek = null;
        if (review.B.HasValue)
        {
            Seek(review.A!.Value);
            Start();
            return;
        }
        ended = true;
        Display(review.Duration);
        SetPlaying(false);
        SaveHistory();
    }

    public void SetCaptureActive(bool busy)
    {
        captureActive = busy;
        if (busy && file != null) Shutdown();
    }

    private void Release()
    {
        clock.Stop();
        dismiss.Stop();
        notice.Visibility = bubble.Visibility = Visibility.Collapsed;
        CancelDrag(false);
        CloseFlyouts();
        ExitFullScreen();
        subtitles = null;
        offsetMs = 0;
        subtitlesHidden = false;
        DisplaySubtitle();
        SaveHistory();
        history = null;
        marks.Children.Clear();
        pins.Children.Clear();
        review = new(TimeSpan.Zero);
        pendingSeek = null;
        loading.IsActive = playing = ended = false;
        if (player is not { } current) return;
        player = null;
        var source = video.Source as MediaSource;
        video.Source = null;
        video.SetMediaPlayer(null);
        source?.Dispose();
        current.Dispose();
    }

    public void Shutdown()
    {
        if (file == null) return;
        Release();
        file = null;
        openPosition = null;
        View.Visibility = Visibility.Collapsed;
        VisibilityChanged?.Invoke(false);
    }

    private void Fail(string reason)
    {
        Release();
        SetReady(false);
        state.Text = "播放失败";
        Find<TextBlock>("Reason").Text = reason + "\n请确认文件仍在原位置，并检查文件是否完整或系统是否支持其编码。";
        failure.Visibility = Visibility.Visible;
        Find<Button>("Retry").Focus(FocusState.Programmatic);
    }

    private void ShowNotice(string message)
    {
        Find<TextBlock>("Message").Text = message;
        notice.Visibility = Visibility.Visible;
        dismiss.Stop();
        dismiss.Start();
    }

    private void SaveHistory()
    {
        if (history == null) return;
        history.Resume = ended ? TimeSpan.Zero : position;
        try { history.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string warning = "无法保存视频位置和书签 · " + ex.Message;
            ShowNotice(warning);
            Notify?.Invoke(warning);
        }
    }
}
