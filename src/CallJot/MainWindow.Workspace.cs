using CallJot.Settings;
using CallJot.Shell;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.System;

namespace CallJot;

public sealed partial class MainWindow
{
    private enum DesktopMode { Standard, Compact, Mini, Borderless }
    private DesktopMode desktopMode;
    private Windows.Graphics.RectInt32 previousBounds;
    private bool previousPane;

    private void ApplyStudio()
    {
        var layout = current.Settings.Workspace;
        bool mini = desktopMode == DesktopMode.Mini;
        bool recent = !mini && layout.ShowRecent;
        bool first = recent && layout.RecentFirst && !captureBusy;
        RecentHeader.Visibility = RecentPanel.Visibility = recent ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(SessionList, first ? 2 : 0);
        Grid.SetRow(RecentHeader, first ? 0 : 1);
        Grid.SetRow(RecentPanel, first ? 1 : 2);
        Studio.RowDefinitions[1].Height = first ? new(1, GridUnitType.Star) : GridLength.Auto;
        Studio.RowDefinitions[2].Height = first ? GridLength.Auto : new(1, GridUnitType.Star);
        SessionList.MaxHeight = mini ? Math.Max(135, Studio.ActualHeight) : Math.Clamp(Studio.ActualHeight - (recent ? 145 : 0), 150, 324);
        foreach (CallView view in Calls.Children) view.SetLayout(layout, desktopMode is DesktopMode.Mini or DesktopMode.Compact);
    }

    private async void ChooseMode(object sender, RoutedEventArgs args)
    {
        var panel = new StackPanel { Spacing = 4, MinWidth = 265 };
        var picker = new ContentDialog { Title = "窗口模式", Content = panel, CloseButtonText = "取消" };
        DesktopMode? selection = null;
        foreach (var mode in Enum.GetValues<DesktopMode>())
        {
            var option = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = mode != desktopMode,
                Content = mode switch { DesktopMode.Compact => "紧凑窗口", DesktopMode.Mini => "迷你录音台", DesktopMode.Borderless => "无边框窗口", _ => "标准窗口" } };
            option.Click += (_, _) => { selection = mode; picker.Hide(); };
            panel.Children.Add(option);
        }
        await ShowDialogAsync(picker);
        if (!exiting && selection.HasValue) SetMode(selection.Value);
    }
    private void RestoreMode(object sender, RoutedEventArgs args) => SetMode(DesktopMode.Standard);

    private void WorkspaceKey(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (desktopMode != DesktopMode.Standard && args.Key == VirtualKey.Escape && !shielded &&
            !Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Any(p =>
                p.Child is ContentDialog or MenuFlyoutPresenter or FlyoutPresenter))
        {
            args.Handled = true;
            SetMode(DesktopMode.Standard);
        }
    }

    private void SetMode(DesktopMode mode)
    {
        if (mode == desktopMode || shielded || AppWindow.Presenter is not OverlappedPresenter presenter ||
            presenter.Kind != AppWindowPresenterKind.Overlapped) return;
        if (desktopMode != DesktopMode.Standard) ResetMode(presenter);
        if (mode != DesktopMode.Standard)
        {
            DetachPlayer();
            if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
            previousBounds = new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
            previousPane = Nav.IsPaneOpen;
            desktopMode = mode;
            Nav.SelectedItem = HomeItem;
            RestoreWindow.Visibility = Visibility.Visible;
            if (mode == DesktopMode.Borderless) presenter.SetBorderAndTitleBar(false, false);
            else
            {
                bool mini = mode == DesktopMode.Mini;
                Nav.IsPaneOpen = false;
                Nav.IsPaneVisible = !mini;
                Nav.CompactPaneLength = mini ? 0 : 52;
                AppTitle.IsPaneToggleButtonVisible = !mini;
                Reminder.Visibility = Visibility.Collapsed;
                ContentFrame.Padding = new Thickness(12);
                var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                double scale = Root.XamlRoot.RasterizationScale;
                int w = Math.Min(area.Width, (int)Math.Round((mini ? 488 : 730) * scale));
                int h = Math.Min(area.Height, (int)Math.Round((mini ? 426 : 585) * scale));
                AppWindow.MoveAndResize(new(Math.Clamp(previousBounds.X, area.X, area.X + area.Width - w),
                    Math.Clamp(previousBounds.Y, area.Y, area.Y + area.Height - h), w, h));
            }
        }
        ApplyStudio();
        (mode == DesktopMode.Standard ? WindowModes : RestoreWindow).Focus(FocusState.Keyboard);
    }

    private void ResetMode(OverlappedPresenter presenter)
    {
        if (desktopMode == DesktopMode.Borderless) presenter.SetBorderAndTitleBar(true, true);
        desktopMode = DesktopMode.Standard;
        RestoreWindow.Visibility = Visibility.Collapsed;
        Nav.CompactPaneLength = 52;
        Nav.IsPaneVisible = AppTitle.IsPaneToggleButtonVisible = true;
        Nav.IsPaneOpen = previousPane;
        Reminder.Visibility = activePage == Studio ? Visibility.Visible : Visibility.Collapsed;
        ContentFrame.Padding = new Thickness(30, 22, 30, 16);
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min(work.Width, previousBounds.Width), height = Math.Min(work.Height, previousBounds.Height);
        AppWindow.MoveAndResize(new(Math.Clamp(previousBounds.X, work.X, work.X + work.Width - width),
            Math.Clamp(previousBounds.Y, work.Y, work.Y + work.Height - height), width, height));
    }

    private async void EditWorkspace(object sender, RoutedEventArgs args)
    {
        var layout = current.Settings.Workspace;
        var appearance = current.Settings.Appearance;
        var recent = new CheckBox { Content = "显示最近录制", IsChecked = layout.ShowRecent };
        var first = new CheckBox { Content = "空闲时将最近录制置于状态上方", IsChecked = layout.RecentFirst };
        var levels = new CheckBox { Content = "显示双路音量", IsChecked = layout.ShowLevels };
        var art = new CheckBox { Content = "显示录音台插画", IsChecked = layout.ShowDecorations };
        var motion = new CheckBox { Content = "允许应用动效（遵循系统设置）", IsChecked = appearance.MotionEnabled };
        var speed = new Slider { Header = "动效速度 (%)", Minimum = 50, Maximum = 200, Value = appearance.MotionSpeed, StepFrequency = 10 };
        var intensity = new Slider { Header = "位移动效强度 (%)", Minimum = 0, Maximum = 100, Value = appearance.MotionIntensity, StepFrequency = 10 };
        var dialog = new ContentDialog { Title = "录音台布局与动效", Content = new ScrollViewer { MaxHeight = 390, Content = new StackPanel { Width = 360, Spacing = 7, Children =
            { recent, first, levels, art, motion, speed, intensity, LibraryText("录制时状态和停止操作始终优先。按 Esc 退出特殊窗口模式。") } } },
            PrimaryButtonText = "保存", SecondaryButtonText = "恢复默认", CloseButtonText = "取消" };
        var choice = await ShowDialogAsync(dialog);
        if (choice == ContentDialogResult.None || exiting || shielded) return;
        bool reset = choice == ContentDialogResult.Secondary;
        var next = reset ? new WorkspaceSettings() : new() { ShowRecent = recent.IsChecked == true, ShowLevels = levels.IsChecked == true,
            RecentFirst = first.IsChecked == true, ShowDecorations = art.IsChecked == true };
        var style = appearance with { MotionSpeed = reset ? 100 : (int)speed.Value, MotionEnabled = reset || motion.IsChecked == true,
            MotionIntensity = reset ? 100 : (int)intensity.Value };
        if (await Configure(current.Settings with { Workspace = next, Appearance = style })) Appearance.Apply(style);
    }

    private async void ThemeFile(object sender, RoutedEventArgs args)
    {
        try
        {
            if (ReferenceEquals(sender, ImportTheme))
            {
                if (await PickFile(".json") is not { } path) return;
                NetworkPolicy.RequireLocal(path);
                if (new FileInfo(path).Length > 65536) throw new InvalidDataException("主题文件不能超过 64 KB。");
                var theme = WorkspaceTheme.Parse(await File.ReadAllTextAsync(path));
                if (!await ConfirmLibrary("导入主题与布局？", $"{Appearance.Scenes[theme.Appearance.Style].Name} · {theme.Appearance.Mode} · {theme.Appearance.Material}\n保留当前背景图和录制设置。", "应用")) return;
                var style = theme.Appearance with { BackgroundPath = current.Settings.Appearance.BackgroundPath };
                if (await Configure(current.Settings with { Workspace = theme.Layout, Appearance = style })) Appearance.Apply(style);
            }
            else
            {
                var picker = new FileSavePicker { SuggestedFileName = "CallJot-theme" };
                picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                int generation = privacyGeneration;
                if (await picker.PickSaveFileAsync() is not { } file || !CanPresent(generation)) return;
                NetworkPolicy.RequireLocal(file.Path);
                await File.WriteAllTextAsync(file.Path, WorkspaceTheme.Export(current.Settings.Appearance, current.Settings.Workspace));
                ShowError("已导出主题与布局");
            }
        }
        catch (Exception e) when (LibraryError(e)) { if (!exiting) ShowError(e.Message); }
    }
}
