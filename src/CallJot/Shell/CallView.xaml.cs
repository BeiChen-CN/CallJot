using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using CallJot.Recording;
using CallJot.Settings;

namespace CallJot.Shell;

public sealed partial class CallView : UserControl
{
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
        Banner.MinHeight = compact ? 96 : 178;
        Grid.SetColumnSpan(Readout, compact ? 3 : 2);
        Readout.Margin = compact ? new(22, 12, 22, 10) : new(28, 16, 12, 16);
        Meters.Padding = compact ? new(22, 12, 22, 14) : new(28, 18, 28, 18);
        Timer.FontSize = compact ? 36 : 48;
        Timer.FontFamily = new FontFamily(style switch
        {
            VisualStyle.Vinyl or VisualStyle.Minimal or VisualStyle.Tape => "Consolas",
            VisualStyle.Dawn or VisualStyle.Sakura => "Georgia",
            _ => "Segoe UI"
        });
    }
    internal static string Label(RecordingStatus s) => s.State switch
    {
        RecordingState.AwaitingConfirmation => "等待确认",
        RecordingState.Starting => "正在启动录制",
        RecordingState.Recording => s.Video ? "正在录制视频" : "正在录音",
        RecordingState.Stopping => "正在保存",
        RecordingState.Failed => "录制中断",
        RecordingState.Suppressed => "未录制",
        _ => "保存成功"
    };

    internal void Bind(RecordingStatus? s, bool multiple, RecordingCoordinator coordinator, string idle)
    {
        Summary.Text = s == null ? idle : Label(s);
        if (s?.State == RecordingState.Recording) Motion.Reveal(Summary, offset: 6);
        Error.Visibility = Visibility.Collapsed;
        Detail.Visibility = Visibility.Collapsed;
        if (s == null) return;
        Signal.Fill = DesktopWindow.Brush(s.State is RecordingState.Recording or RecordingState.Failed ? "Danger" : "Accent");
        if (multiple || s.Stale)
        {
            Detail.Text = string.Join(" · ", new[] { multiple ? $"微信进程 {s.Id.RootProcessId}" : null,
                s.Stale ? "通话状态暂不可读" : null }.OfType<string>());
            Detail.Visibility = Visibility.Visible;
        }
        if (s.Error != null)
        {
            Summary.Foreground = DesktopWindow.Brush("Danger");
            Error.Text = s.Error;
            Error.Visibility = Visibility.Visible;
        }
        var retry = s.State is RecordingState.Suppressed or RecordingState.Failed;
        if (retry) ActionButton.Content = s.State == RecordingState.Failed ? "重试" : "开始录制";
        if (!s.Active || (!retry && s.State != RecordingState.Recording)) return;
        ActionButton.Visibility = Visibility.Visible;
        ActionButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        ActionButton.Click += async (_, _) => await Task.Run(() => retry ? coordinator.RetryAsync(s.Id) : coordinator.StopAsync(s.Id, s.Started));
        Tick(s);
    }

    internal string Tick(RecordingStatus s)
    {
        if (s.Started != 0 && s.State is RecordingState.Recording or RecordingState.Stopping)
            Timer.Text = Stopwatch.GetElapsedTime(s.Started).ToString(@"hh\:mm\:ss");
        return Timer.Text;
    }
    internal void Levels(float voice, float mic) { Voice.Value = voice; Mic.Value = mic; }
}
