using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace CallJot.Plugins;

internal sealed partial class VideoPlayerPlugin
{
    private AppWindow? owner;
    private bool compact;
    private SubtitleTrack? subtitles;
    private int offsetMs;
    private bool subtitlesHidden;
    private readonly TextBlock subtitleLine;
    private readonly Border subtitleBox;
    private void DisplaySubtitle()
    {
        string text = subtitlesHidden ? "" : subtitles?.At((long)position.TotalMilliseconds - offsetMs) ?? "";
        if (subtitleLine.Text == text) return;
        subtitleLine.Text = text;
        subtitleBox.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private async void ConfigureSubtitles(object sender, RoutedEventArgs args)
    {
        if (file is not { } selected || View.XamlRoot is not { } root) return;
        var offset = new NumberBox { Header = "偏移（毫秒，正数延后）", Value = offsetMs, Minimum = -600000, Maximum = 600000,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, SmallChange = 100 };
        var hide = new CheckBox { Content = "隐藏字幕", IsChecked = subtitlesHidden };
        var dialog = new ContentDialog { XamlRoot = root, Title = "字幕", Content = new StackPanel { Width = 320, Spacing = 12, Children = { offset, hide } },
            PrimaryButtonText = "加载 SRT / VTT", SecondaryButtonText = "应用", CloseButtonText = "取消" };
        try
        {
            var decision = await dialog.ShowAsync();
            if (file != selected || decision == ContentDialogResult.None) return;
            if (decision == ContentDialogResult.Primary)
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add(".srt"); picker.FileTypeFilter.Add(".vtt");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId));
                if (await picker.PickSingleFileAsync() is not { } chosen || selected != file) return;
                Settings.NetworkPolicy.RequireLocal(chosen.Path);
                var path = chosen.Path;
                var parsed = await Task.Run(() =>
                {
                    if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("字幕文件超过 8 MB");
                    return SubtitleTrack.Parse(File.ReadAllBytes(path));
                });
                if (selected != file) return;
                subtitles = parsed;
            }
            subtitlesHidden = hide.IsChecked == true;
            offsetMs = double.IsFinite(offset.Value) ? (int)offset.Value : 0;
            DisplaySubtitle();
        }
        catch (Exception error) when (error is COMException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        { ShowNotice("字幕加载失败 · " + error.Message); }
    }
    private AppWindowPresenter? previousPresenter;
    private Windows.Graphics.RectInt32? overlayRestore;
    private TitleBar? hiddenTitle;
    private long lastInput;
    private bool overTools;

    private bool Choosing => rate.IsDropDownOpen || scale.IsDropDownOpen || markList.IsOpen || timeEntry.IsOpen || help.IsOpen;

    private void CloseFlyouts()
    {
        rate.IsDropDownOpen = scale.IsDropDownOpen = false;
        if (timeEntry.IsOpen) timeEntry.Hide();
        if (markList.IsOpen) markList.Hide();
        if (help.IsOpen) help.Hide();
    }

    private void ConfigureDisplay()
    {
        fullScreen.Click += (_, _) => ToggleFullScreen();
        Find<Button>("Overlay").Click += (_, _) => ToggleFullScreen(true);
        Find<Button>("ReturnOverlay").Click += (_, _) => ExitFullScreen();
        Find<Button>("Subtitle").Click += ConfigureSubtitles;
        video.DoubleTapped += (_, args) => { ToggleFullScreen(); args.Handled = true; };
        video.Tapped += (_, _) => { RevealControls(); video.Focus(FocusState.Pointer); };
        video.PointerMoved += (_, _) => RevealControls();
        foreach (var bar in new[] { header, footer })
        {
            bar.PointerEntered += (_, _) => overTools = true;
            bar.PointerExited += (_, _) => { overTools = false; RevealControls(); };
        }
    }

    private void RevealControls()
    {
        if (compact) return;
        lastInput = Environment.TickCount64;
        if (header.Visibility == Visibility.Collapsed) header.Visibility = footer.Visibility = Visibility.Visible;
        if (owner != null && !playing)
        {
            Grid.SetRow(stage, 1);
            Grid.SetRowSpan(stage, 1);
        }
    }

    private void HideIdleControls()
    {
        if (owner == null || header.Visibility == Visibility.Collapsed || overTools || Choosing ||
            Environment.TickCount64 - lastInput < 3000) return;
        if (FocusManager.GetFocusedElement(View.XamlRoot) is Control { FocusState: FocusState.Keyboard }) return;
        video.Focus(FocusState.Programmatic);
        Grid.SetRow(stage, 0);
        Grid.SetRowSpan(stage, 3);
        header.Visibility = footer.Visibility = Visibility.Collapsed;
    }

    private void ToggleFullScreen(bool overlay = false)
    {
        if (owner != null) { ExitFullScreen(); return; }
        var root = View.XamlRoot;
        var window = AppWindow.GetFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        try
        {
            previousPresenter = window.Presenter;
            if (overlay)
            {
                overlayRestore = window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }
                    ? new(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height) : null;
                var presenter = CompactOverlayPresenter.Create();
                presenter.InitialSize = CompactOverlaySize.Small;
                window.SetPresenter(presenter);
                // Native size changes can fire before the new presenter is visible to the host.
                var work = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Primary).WorkArea;
                int width = Math.Min(work.Width / 2, (int)Math.Round(360 * root.RasterizationScale));
                int height = width * 9 / 16;
                window.MoveAndResize(new(work.X + work.Width - width - 16, work.Y + work.Height - height - 16, width, height));
            }
            else window.SetPresenter(AppWindowPresenterKind.FullScreen);
            compact = overlay;
            if (compact)
            {
                header.Visibility = footer.Visibility = Visibility.Collapsed;
                Find<Button>("ReturnOverlay").Visibility = Visibility.Visible;
            }
            owner = window;
            owner.Changed += WindowChanged;
            // A custom XAML title bar still occupies a layout row in the full-screen presenter.
            if (root.Content is Panel panel)
            {
                hiddenTitle = panel.Children.OfType<TitleBar>().FirstOrDefault(t => t.Visibility == Visibility.Visible);
                if (hiddenTitle != null) hiddenTitle.Visibility = Visibility.Collapsed;
            }
            Find<FontIcon>("FullIcon").Glyph = "\uE73F";
            AutomationProperties.SetName(fullScreen, "退出全屏");
            RevealControls();
            video.Focus(FocusState.Programmatic);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            ExitFullScreen();
            ShowNotice("无法切换全屏 · " + ex.Message);
        }
    }

    private void WindowChanged(AppWindow window, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange && window.Presenter.Kind != (compact ? AppWindowPresenterKind.CompactOverlay : AppWindowPresenterKind.FullScreen)) ExitFullScreen();
    }

    private void ExitFullScreen()
    {
        if (owner is not { } window) return;
        owner = null;
        window.Changed -= WindowChanged;
        compact = false;
        Find<Button>("ReturnOverlay").Visibility = Visibility.Collapsed;
        RevealControls();
        Grid.SetRow(stage, 1);
        Grid.SetRowSpan(stage, 1);
        if (hiddenTitle != null) hiddenTitle.Visibility = Visibility.Visible;
        hiddenTitle = null;
        Find<FontIcon>("FullIcon").Glyph = "\uE740";
        AutomationProperties.SetName(fullScreen, "全屏");
        if (window.Presenter.Kind is AppWindowPresenterKind.FullScreen or AppWindowPresenterKind.CompactOverlay) window.SetPresenter(previousPresenter!);
        if (overlayRestore is { } bounds && window.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            var work = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Primary).WorkArea;
            bounds.Width = Math.Min(bounds.Width, work.Width);
            bounds.Height = Math.Min(bounds.Height, work.Height);
            bounds.X = Math.Clamp(bounds.X, work.X, work.X + work.Width - bounds.Width);
            bounds.Y = Math.Clamp(bounds.Y, work.Y, work.Y + work.Height - bounds.Height);
            window.MoveAndResize(bounds);
        }
        overlayRestore = null;
        previousPresenter = null;
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    public void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || file == null || Choosing || Down(VirtualKey.Control) || Down(VirtualKey.Menu) ||
            Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
        if (openPosition.HasValue && owner == null)
        {
            var source = args.OriginalSource as DependencyObject;
            while (source != null && source != View) source = VisualTreeHelper.GetParent(source);
            if (source == null) return;
        }
        RevealControls();
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            if (args.KeyStatus.WasKeyDown) return;
            if (dragging != null) CancelDrag(true);
            else if (owner != null) ExitFullScreen();
            else Shutdown();
            return;
        }
        if (dragging != null)
        {
            args.Handled = args.Key is VirtualKey.Space or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or
                VirtualKey.Down or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown;
            return;
        }
        if (player == null || loading.IsActive) return;
        bool direction = args.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down;
        for (var node = args.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox or PasswordBox or RichEditBox ||
                node is ComboBox && args.Key is not (VirtualKey.F1 or VirtualKey.F11) ||
                node is Slider && direction || node is ButtonBase && args.Key == VirtualKey.Space) return;
        }
        if (args.KeyStatus.WasKeyDown && !direction) return;
        switch (args.Key)
        {
            case VirtualKey.Space: Toggle(); break;
            case VirtualKey.Left or VirtualKey.Right when seekBar.IsEnabled:
                Skip((args.Key == VirtualKey.Left ? -1 : 1) * (Down(VirtualKey.Shift) ? .1 : 10));
                break;
            case VirtualKey.Up: volume.Value = Math.Min(100, volume.Value + 5); break;
            case VirtualKey.Down: volume.Value = Math.Max(0, volume.Value - 5); break;
            case VirtualKey.M: ToggleMute(); break;
            case VirtualKey.F or VirtualKey.F11: ToggleFullScreen(); break;
            case VirtualKey.F1: help.ShowAt(Find<Button>("Help")); break;
            case VirtualKey.K when add.IsEnabled: AddBookmark(); break;
            case VirtualKey.G when goTo.IsEnabled: timeEntry.ShowAt(goTo); break;
            case VirtualKey.A when start.IsEnabled: SetStart(); break;
            case VirtualKey.B when start.IsEnabled: SetEnd(); break;
            case VirtualKey.C when clear.IsEnabled: review.Clear(); UpdateLoop(); break;
            default: return;
        }
        args.Handled = true;
    }
}
