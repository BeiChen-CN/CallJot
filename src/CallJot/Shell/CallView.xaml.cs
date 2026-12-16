using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using CallJot.Recording;
using CallJot.Diagnostics;
using CallJot.Detection;
using CallJot.Settings;

namespace CallJot.Shell;

public sealed partial class CallView : UserControl
{
    private bool recording;

    public CallView()
    {
        InitializeComponent();
        ApplyStyle();
    }

    internal void ApplyStyle()
    {
        var style = Appearance.Current.Style;
        var compact = style == VisualStyle.Minimal;
        Artwork.ImageSource = Appearance.ArtworkSource(Artwork.ImageSource, Appearance.CurrentScene);
        var stops = ((LinearGradientBrush)Banner.Background).GradientStops;
        var fade = Appearance.Mix(stops[0].Color, stops[1].Color, .36);
        FadeStart.Color = fade;
        fade.A = 0;
        FadeEnd.Color = fade;
        ArtFade.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        StatusBadge.Background = compact ? null : new SolidColorBrush(Appearance.Rgb(Appearance.Dark ? 0x0C1018 : 0xFFFFFF, 160));
        StatusBadge.Padding = compact ? new(0) : new(11, 4, 11, 4);
        StatusBadge.BorderThickness = compact ? new(0) : new(1);
        ApplySize();
        Grid.SetColumnSpan(Readout, compact ? 3 : 2);
        Timer.FontFamily = new FontFamily(style switch
        {
            VisualStyle.Vinyl or VisualStyle.Minimal or VisualStyle.Tape => "Consolas",
            VisualStyle.Dawn or VisualStyle.Sakura => "Georgia",
            _ => "Segoe UI"
        });
    }
    internal void SetLayout(WorkspaceSettings layout, bool small)
    {
        SceneArt.Visibility = layout.ShowDecorations && !small && !Appearance.HighContrast ? Visibility.Visible : Visibility.Collapsed;
        ArtFade.Visibility = SceneArt.Visibility == Visibility.Visible && Appearance.Current.Style != VisualStyle.Minimal ? Visibility.Visible : Visibility.Collapsed;
        VoicePanel.Visibility = MicPanel.Visibility = layout.ShowLevels && !small ? Visibility.Visible : Visibility.Collapsed;
        if (small)
        {
            Banner.MinHeight = 110;
            Readout.Margin = new(14, 10, 10, 10);
            Timer.FontSize = 30;
            Meters.Padding = new(10);
        }
        else ApplySize();
        Grid.SetColumn(CallActions, VoicePanel.Visibility == Visibility.Visible ? 2 : 0);
        Grid.SetColumnSpan(CallActions, VoicePanel.Visibility == Visibility.Visible ? 1 : 3);
        CallActions.HorizontalAlignment = HorizontalAlignment.Right;
        Meters.Visibility = VoicePanel.Visibility == Visibility.Visible || ActionButton.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ApplySize()
    {
        bool compact = Appearance.Current.Style == VisualStyle.Minimal;
        Banner.MinHeight = compact ? 96 : 178;
        Readout.Margin = compact ? new(22, 12, 22, 10) : new(28, 16, 12, 16);
        Meters.Padding = compact ? new(22, 12, 22, 14) : new(28, 18, 28, 18);
        Timer.FontSize = compact ? 36 : 48;
    }
    internal static string Label(RecordingStatus s) => s.State switch
    {
        RecordingState.AwaitingConfirmation => "等待确认",
        RecordingState.Starting => "正在启动录制",
        RecordingState.Recording => s.Video ? "正在录制视频" : "正在录音",
        RecordingState.Pausing => "正在暂停",
        RecordingState.Paused => "已暂停",
        RecordingState.Resuming => "正在继续",
        RecordingState.Stopping => "正在保存",
        RecordingState.Failed => "录制中断",
        RecordingState.Suppressed => "未录制",
        _ => "保存成功"
    };

    internal static bool ShowPause(RecordingState? state) => state is RecordingState.Recording or RecordingState.Pausing
        or RecordingState.Paused or RecordingState.Resuming;

    internal static bool CanTogglePause(RecordingStatus? s) => s is { Active: true, State: RecordingState.Recording }
        or { Active: true, State: RecordingState.Paused, CanResume: true };

    internal static string PauseLabel(RecordingState? state) => state is RecordingState.Paused or RecordingState.Resuming
        ? "继续录制" : "暂停录制";

    internal static string? ResumeHint(RecordingStatus? s) => s is { State: RecordingState.Paused, CanResume: false }
        ? "请恢复原通话窗口后继续" : null;

    internal static string TimeText(RecordingStatus? s) => s != null && (ShowPause(s.State) || s.State == RecordingState.Stopping)
        ? Storage.RecordingFile.FormatDuration(s.Elapsed) : "00:00:00";

    private void EnablePreview(RecordingStatus status, MainWindow owner)
    {
        PreviewToggle.Visibility = Visibility.Visible;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        bool loading = false;
        async void Refresh(object? sender, object args)
        {
            if (loading || !timer.IsEnabled) return;
            loading = true;
            try
            {
                using var frame = await owner.PreviewFrameAsync(status);
                if (!timer.IsEnabled) return;
                if (frame == null)
                {
                    (LivePreview.Source as Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource)?.Dispose();
                    LivePreview.Source = null;
                    PreviewToggle.Content = "暂无画面 · 关闭";
                    return;
                }
                var image = new Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource();
                await image.SetBitmapAsync(frame);
                if (!timer.IsEnabled) { image.Dispose(); return; }
                var previous = LivePreview.Source as Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource;
                LivePreview.Source = image;
                previous?.Dispose();
                PreviewToggle.Content = "关闭预览";
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or System.Runtime.InteropServices.COMException)
            { PreviewToggle.IsChecked = false; owner.ShowError("预览不可用 · " + e.Message); }
            finally { loading = false; }
        }
        timer.Tick += Refresh;
        PreviewToggle.Checked += (_, _) => { LivePreview.Visibility = Visibility.Visible; timer.Start(); Refresh(null, EventArgs.Empty); };
        PreviewToggle.Unchecked += (_, _) =>
        {
            timer.Stop();
            (LivePreview.Source as Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource)?.Dispose();
            LivePreview.Source = null;
            LivePreview.Visibility = Visibility.Collapsed;
            PreviewToggle.Content = "预览画面";
        };
        Unloaded += (_, _) => PreviewToggle.IsChecked = false;
    }

    internal void Bind(RecordingStatus? s, bool multiple, MainWindow owner, string idle)
    {
        Summary.Text = s == null ? idle : $"{s.Id.Source.Label()} · {Label(s)}";
        recording = s?.State == RecordingState.Recording;
        if (recording) Motion.Reveal(Summary, offset: 6);
        Error.Visibility = Visibility.Collapsed;
        Detail.Visibility = Visibility.Collapsed;
        if (s == null) return;
        Signal.Fill = DesktopWindow.Brush(s.State is RecordingState.Recording or RecordingState.Failed ? "Danger" : "Accent");
        var hint = s.Alert != CaptureAlert.None ? s.Alert.Detail() : ResumeHint(s) ?? (s.Stale ? "通话状态暂不可读" : null);
        if (hint == null && recording && s.RemainingMinutes is int remaining)
            hint = remaining == 0 ? "预计剩余不足 1 分钟" : $"预计还可录制约 {remaining} 分钟";
        if (multiple || hint != null)
        {
            Detail.Text = multiple ? $"进程 {s.Id.RootProcessId}" + (hint == null ? "" : $" · {hint}") : hint!;
            Detail.Visibility = Visibility.Visible;
        }
        if (s.Error != null)
        {
            Summary.Foreground = DesktopWindow.Brush("Danger");
            Error.Text = s.Error;
            Error.Visibility = Visibility.Visible;
        }
        Tick(s);
        if (!s.Active) return;
        if (recording && s.Video && !s.Stale) EnablePreview(s, owner);
        if (ShowPause(s.State))
        {
            InputButton.Content = "切换麦克风";
            InputButton.IsEnabled = recording;
            InputButton.Click += (_, _) => owner.SwitchInput(s);
            MuteButton.Content = s.Muted ? "恢复麦克风" : "录制静音";
            MuteButton.Visibility = Visibility.Visible;
            MuteButton.IsEnabled = s.State is RecordingState.Recording or RecordingState.Paused;
            MuteButton.Click += async (_, _) => await owner.ToggleMuteAsync(s);
            PauseButton.Content = PauseLabel(s.State);
            PauseButton.IsEnabled = CanTogglePause(s);
            PauseButton.Visibility = Visibility.Visible;
            PauseButton.Click += (_, _) => owner.TogglePause(s);
            ActionButton.IsEnabled = s.State is RecordingState.Recording or RecordingState.Paused;
        }
        else if (s.State is RecordingState.Suppressed or RecordingState.Failed)
            ActionButton.Content = s.State == RecordingState.Failed ? "重试" : "开始录制";
        else return;
        ActionButton.Visibility = Visibility.Visible;
        ActionButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        ActionButton.Click += (_, _) => owner.ControlCall(s);
    }

    internal string Tick(RecordingStatus s)
    {
        var elapsed = TimeText(s);
        if (Timer.Text != elapsed) Timer.Text = elapsed;
        return elapsed;
    }

    internal void Levels(float voice, float mic)
    {
        if (!recording) return;
        Voice.Value = voice;
        Mic.Value = mic;
    }
}
