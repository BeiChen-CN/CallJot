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
    private AppWindowPresenter? previousPresenter;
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

    private void ToggleFullScreen()
    {
        if (owner != null) { ExitFullScreen(); return; }
        var root = View.XamlRoot;
        var window = AppWindow.GetFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        try
        {
            previousPresenter = window.Presenter;
            window.SetPresenter(AppWindowPresenterKind.FullScreen);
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
        if (args.DidPresenterChange && window.Presenter.Kind != AppWindowPresenterKind.FullScreen) ExitFullScreen();
    }

    private void ExitFullScreen()
    {
        if (owner is not { } window) return;
        owner = null;
        window.Changed -= WindowChanged;
        RevealControls();
        Grid.SetRow(stage, 1);
        Grid.SetRowSpan(stage, 1);
        if (hiddenTitle != null) hiddenTitle.Visibility = Visibility.Visible;
        hiddenTitle = null;
        Find<FontIcon>("FullIcon").Glyph = "\uE740";
        AutomationProperties.SetName(fullScreen, "全屏");
        if (window.Presenter.Kind == AppWindowPresenterKind.FullScreen) window.SetPresenter(previousPresenter!);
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
