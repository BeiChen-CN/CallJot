using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using CallJot.Plugins;
using Windows.Foundation;

namespace CallJot.Playback;

internal sealed partial class PlayerDock
{
    private float[] peaks = [];
    private float[]? rightPeaks;
    private Storyboard? sheetAnimation, tooltipAnimation;
    private readonly DispatcherTimer iconTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private long iconStart;
    private double iconFrom, iconValue, iconTarget;

    private void InitWave()
    {
        iconTimer.Tick += (_, _) =>
        {
            double t = Math.Min(1, (Environment.TickCount64 - iconStart) / 300d);
            // Invert the x coordinate of cubic-bezier(.25,.1,.25,1).
            double u = t;
            for (int i = 0; i < 5; i++)
                u = Math.Clamp(u - (u * (.75 + u * (u - .75)) - t) / (.75 + u * (3 * u - 1.5)), 0, 1);
            double eased = u * (.3 + u * (2.4 - 1.7 * u));
            DrawIcon(iconFrom + (iconTarget - iconFrom) * eased);
            if (t >= 1) iconTimer.Stop();
        };
        Track.PointerEntered += (_, _) => Tooltip(true);
        Track.PointerExited += (_, _) => Tooltip(false);
    }

    private async void LoadWaveform(string file, CancellationToken token)
    {
        try
        {
            int bins = Math.Clamp((int)(total * 20), 4096, 288000);
            var right = separateTracks ? new float[bins] : null;
            var values = await Task.Run(() => WaveformReader.Read(file, bins, token, right), token);
            if (token.IsCancellationRequested) return;
            peaks = values;
            rightPeaks = right;
            DrawWave();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or InvalidOperationException or DllNotFoundException or OverflowException)
        {
            if (!token.IsCancellationRequested) Notify?.Invoke("无法显示波形 · " + e.Message);
        }
    }

    private void TrackResized(object sender, SizeChangedEventArgs args) => DrawWave();
    private void DrawWave()
    {
        double width = Wave.ActualWidth, height = Wave.ActualHeight;
        if (width < 1 || height < 1 || total <= 0) return;
        if (peaks.Length != 0)
        {
            int bars = Math.Clamp((int)(width / 4), 1, peaks.Length);
            double scale = width / bars;
            // A WinUI geometry can have only one visual parent.
            var baseBars = new GeometryGroup();
            var playedBars = new GeometryGroup();
            void Draw(float[] values, double y, double trackHeight)
            {
                for (int i = 0; i < bars; i++)
                {
                    double peak = 0;
                    int end = (i + 1) * values.Length / bars;
                    for (int j = i * values.Length / bars; j < end; j++) peak = Math.Max(peak, values[j]);
                    double h = Math.Max(1, (trackHeight - 5) * Math.Sqrt(peak));
                    var bounds = new Rect(i * scale, y + (trackHeight - h) / 2, Math.Max(1, scale - 1.35), h);
                    baseBars.Children.Add(new RectangleGeometry { Rect = bounds });
                    playedBars.Children.Add(new RectangleGeometry { Rect = bounds });
                }
            }
            Draw(peaks, 0, rightPeaks == null ? height : height / 2);
            if (rightPeaks != null) Draw(rightPeaks, height / 2, height / 2);
            Envelope.Data = baseBars;
            Played.Data = playedBars;
        }
        DrawCursor();
        DrawPins();
    }

    private void DrawCursor()
    {
        if (total <= 0) return;
        double x = Wave.ActualWidth * position.TotalSeconds / total;
        PlayedClip.Rect = new(0, 0, x, Wave.ActualHeight);
        CursorOffset.X = Math.Max(0, x - 1);
    }

    private void DrawPins()
    {
        Pins.Children.Clear();
        if (total <= 0 || Wave.ActualWidth == 0) return;
        double scale = Wave.ActualWidth / total;
        void Pin(double seconds, double width, double height, double opacity)
        {
            var mark = new Border { Width = width, Height = height, Opacity = opacity, Background = PluginUi.Brush("Accent"), CornerRadius = new(2) };
            Canvas.SetLeft(mark, seconds * scale);
            Pins.Children.Add(mark);
        }
        if (a.HasValue)
        {
            Pin(a.Value.TotalSeconds, 3, Wave.ActualHeight, 1);
            if (b.HasValue)
            {
                Pin(b.Value.TotalSeconds, 3, Wave.ActualHeight, 1);
                Pin(a.Value.TotalSeconds, (b.Value - a.Value).TotalSeconds * scale, Wave.ActualHeight, .16);
            }
        }
        if (history != null)
            foreach (var bookmark in history.Bookmarks) Pin(bookmark.TotalSeconds, 5, 10, 1);
    }

    private void SeekFocus(object sender, RoutedEventArgs args) => FocusRing.Visibility =
        SeekBar.FocusState == FocusState.Keyboard ? Visibility.Visible : Visibility.Collapsed;
    private void BeginScrub(object sender, PointerRoutedEventArgs args)
    {
        if (!ready || !args.GetCurrentPoint(Track).Properties.IsLeftButtonPressed) return;
        scrubbing = ScrubArea.CapturePointer(args.Pointer);
        SeekBar.Focus(FocusState.Pointer);
        ShowTime(sender, args);
        args.Handled = true;
    }

    private void ShowTime(object sender, PointerRoutedEventArgs args)
    {
        if (Wave.ActualWidth <= 0) return;
        double fraction = Math.Clamp(args.GetCurrentPoint(Wave).Position.X / Wave.ActualWidth, 0, 1);
        double target = fraction * total;
        HoverTime.Text = Clock(target);
        Canvas.SetLeft(Bubble, Math.Clamp(fraction * Wave.ActualWidth + 6 - 47, 0, Math.Max(0, Track.ActualWidth - 94)));
        if (scrubbing) Seek(target);
    }

    private void EndScrub(object sender, PointerRoutedEventArgs args)
    {
        if (!scrubbing) return;
        ShowTime(sender, args);
        scrubbing = false;
        ScrubArea.ReleasePointerCapture(args.Pointer);
    }

    private void CancelScrub(object sender, PointerRoutedEventArgs args) => scrubbing = false;

    private static void Tween(Storyboard story, DependencyObject target, string property, double from, double to,
        int ms, EasingMode? easing, int delay = 0)
    {
        var animation = new DoubleAnimation { From = from, To = to, BeginTime = TimeSpan.FromMilliseconds(delay),
            Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = easing.HasValue ? new CubicEase { EasingMode = easing.Value } : null };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    // Motion Prompt #1-006 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#054
    private void Tooltip(bool show)
    {
        double opacity = Bubble.Opacity;
        tooltipAnimation?.Stop();
        Bubble.Opacity = opacity;
        if (!services.AnimationsEnabled) { Bubble.Opacity = show ? 1 : 0; return; }
        var story = tooltipAnimation = new Storyboard();
        Tween(story, Bubble, "Opacity", opacity, show ? 1 : 0, 200, show ? EasingMode.EaseOut : null, show ? 100 : 0);
        Tween(story, BubbleOffset, "Y", 6 * (1 - opacity), show ? 0 : 6, 200, show ? EasingMode.EaseOut : null, show ? 100 : 0);
        story.Begin();
    }

    private void ToggleSheet(object sender, RoutedEventArgs args) => SetExpanded(!expanded);
    private void Dismiss(object sender, TappedRoutedEventArgs args) => SetExpanded(false);
    private void DragSheet(object sender, ManipulationDeltaRoutedEventArgs args)
    {
        if (sheetAnimation != null) return;
        SheetOffset.Y = Math.Clamp(args.Cumulative.Translation.Y, 0, Sheet.ActualHeight - 94);
        Shade.Opacity = .36 * (1 - SheetOffset.Y / (Sheet.ActualHeight - 94));
    }
    private void FinishDrag(object sender, ManipulationCompletedRoutedEventArgs args)
    {
        if (SheetOffset.Y > 46) SetExpanded(false);
        else if (sheetAnimation == null) { SheetOffset.Y = 0; Shade.Opacity = .36; }
    }

    // Motion Prompt #1-003 · MIT License (c) 2026 Shohei Ohtaki · https://showheyohtaki.github.io/motion-prompt/#051
    private void SetExpanded(bool open, bool animate = true)
    {
        bool wasCompact = Handle.Visibility == Visibility.Collapsed;
        var start = SheetOffset.Y;
        var opacity = Shade.Opacity;
        sheetAnimation?.Stop();
        sheetAnimation = null;
        expanded = open;
        Expand.Content = open ? "收起播放器" : "展开播放器";
        if (open) LayoutSheet(true);
        void Finish()
        {
            sheetAnimation?.Stop();
            sheetAnimation = null;
            if (!open) LayoutSheet(false);
            SheetOffset.Y = 0;
            Shade.Opacity = open ? .36 : 0;
        }
        if (!animate || !services.AnimationsEnabled) { Finish(); return; }
        Sheet.UpdateLayout();
        double delta = Math.Max(0, Sheet.ActualHeight - 94);
        int duration = open ? 400 : 600;
        var easing = open ? EasingMode.EaseOut : EasingMode.EaseInOut;
        var story = sheetAnimation = new Storyboard();
        Tween(story, SheetOffset, "Y", wasCompact ? delta : start, open ? 0 : delta, duration, easing);
        Tween(story, Shade, "Opacity", opacity, open ? .36 : 0, duration, easing);
        story.Completed += (_, _) => { if (sheetAnimation == story) Finish(); };
        story.Begin();
    }

    private void LayoutSheet(bool open)
    {
        Shade.Visibility = Handle.Visibility = Details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(Timeline, open ? 0 : 1);
        Grid.SetColumnSpan(Timeline, open ? 3 : 1);
        Grid.SetRow(Controls, open ? 1 : 0);
        Grid.SetRow(Options, open ? 1 : 0);
        Track.Height = open ? 122 : 44;
    }

    // Motion Prompt #1-247 · MIT License (c) 2026 Lorenzo Cabra · https://github.com/cabralorenzo/bencho
    // Morph the two halves of the play icon; actual media time drives the segmented waveform.
    private void Morph(bool pause, bool animate = true)
    {
        iconTimer.Stop();
        iconFrom = iconValue;
        iconTarget = pause ? 1 : 0;
        iconStart = Environment.TickCount64;
        if (animate && services.AnimationsEnabled) iconTimer.Start();
        else DrawIcon(iconTarget);
    }
    private void DrawIcon(double t)
    {
        iconValue = t;
        Point Blend(double x, double y, double endX, double endY) => new(x + (endX - x) * t, y + (endY - y) * t);
        LeftShape.Points = new PointCollection { Blend(6.5,4,6,4), Blend(13.25,8,10,4), Blend(13.25,16,10,20), Blend(6.5,20,6,20) };
        RightShape.Points = new PointCollection { Blend(13.25,8,14,4), Blend(20,12,18,4), Blend(20,12,18,20), Blend(13.25,16,14,20) };
    }
}
