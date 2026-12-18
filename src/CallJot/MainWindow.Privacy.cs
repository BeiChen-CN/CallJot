using CallJot.Shell;
using CallJot.Recording;
using CallJot.Settings;
using Microsoft.Win32;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Security.Credentials.UI;

namespace CallJot;

public sealed partial class MainWindow
{
    private bool shielded, verifying;
    private int privacyGeneration;
    private bool CanPresent(int generation) => !shielded && !exiting && generation == privacyGeneration;
    private readonly DispatcherTimer inactivity = new() { Interval = TimeSpan.FromMinutes(5) };
    private void InitializePrivacy()
    {
        inactivity.Tick += (_, _) => Shield();
        void Activity()
        {
            if (!current.Settings.RequireHello || shielded || exiting) return;
            inactivity.Stop();
            inactivity.Start();
        }
        Root.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Activity()), true);
        Root.PreviewKeyDown += (_, _) => Activity();
        var queue = DispatcherQueue;
        void SessionChanged(object? sender, SessionSwitchEventArgs args)
        {
            if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
                queue.TryEnqueue(() => { if (current.Settings.RequireHello) Shield(); });
        }
        SystemEvents.SessionSwitch += SessionChanged;
        Closed += (_, _) => { SystemEvents.SessionSwitch -= SessionChanged; inactivity.Stop(); };
        if (current.Settings.RequireHello) Shield();
    }

    private void UpdatePrivacyLabel(bool english)
    {
        bool hello = current.Settings.RequireHello;
        HelloButton.Content = english ? hello ? "Disable Windows Hello" : "Enable Windows Hello" : hello ? "关闭 Windows Hello" : "启用 Windows Hello";
        PrivacyHint.Text = english ? hello ? "Lock on startup, minimize to tray, Windows lock or after 5 minutes of inactivity. Files are not encrypted." : "Hide the library, search and captions. Files are not encrypted." :
            hello ? "启动、关闭到托盘、Windows 锁屏或 5 分钟未操作后锁定。不会加密磁盘文件。" : "隐藏资料库、搜索和字幕。界面锁不会加密磁盘文件。";
        PrivacyHeading.Text = english ? "Privacy mode" : "隐私模式";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShieldButton, PrivacyHeading.Text);
        ToolTipService.SetToolTip(ShieldButton, PrivacyHeading.Text);
        PrivacyMessage.Text = english ? hello ? "Verify your identity with Windows Hello" : "Library and previews hidden" : hello ? "使用 Windows Hello 验证身份" : "资料库和预览已隐藏";
        UnlockButton.Content = english ? hello ? "Unlock" : "Return to app" : hello ? "解锁" : "返回应用";
    }

    private void ShowLockedRecordings()
    {
        LockedRecordings.Children.Clear();
        bool english = current.Settings.English;
        int index = 0;
        foreach (var session in current.Sessions)
        {
            if (!session.Busy) continue;
            bool canStop = session.State is RecordingState.Recording or RecordingState.Paused;
            string label = canStop ? english ? "Stop and save" : "停止并保存" : CallView.Label(session, english);
            var button = new Button { Content = $"{++index} · {label}", IsEnabled = canStop, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => { if (shielded) ControlCall(session); };
            LockedRecordings.Children.Add(button);
        }
    }

    private void Shield()
    {
        if (exiting) return;
        privacyGeneration++;
        if (shielded) return;
        SetMode(DesktopMode.Standard);
        siyuanSync?.Cancel();
        cloudWrite?.Cancel();
        shielded = true;
        RefreshTray();
        reviewQuery?.Cancel();
        reviewFlow?.Cancel();
        grouping?.Cancel();
        inactivity.Stop();
        activeSearch?.Cancel();
        paletteSearch?.Cancel();
        privateOperation?.Cancel();
        clipExport?.Cancel();
        openRequest++;
        Search.Text = "";
        SearchResults.ItemsSource = null;
        FindSentence.Text = "";
        island.Locked = true;
        StopCaptions();
        DetachPlayer();
        panel?.Shutdown();
        panel = null;
        diagnostics?.Close();
        previewPrompt?.Dismiss(true);
        prompt?.Dismiss(true);
        prompt = null;
        deviceWindow?.Close();
        recoveryWindow?.Close();
        if (Root.XamlRoot != null)
            foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot))
            {
                if (popup.Child is ContentDialog dialog) dialog.Hide();
                else popup.IsOpen = false;
            }
        Nav.Visibility = Backdrop.Visibility = PlayerHost.Visibility = Visibility.Collapsed;
        PrivacyCover.Visibility = Visibility.Visible;
        AppTitle.IsPaneToggleButtonVisible = false;
        UpdatePrivacyLabel(current.Settings.English);
        ShowLockedRecordings();
        UnlockButton.Focus(FocusState.Programmatic);
    }
    private void ShieldNow(object sender, RoutedEventArgs e) => Shield();

    private async Task<bool> VerifyUserAsync()
    {
        if (verifying || exiting) return false;
        verifying = true;
        int generation = privacyGeneration;
        try
        {
            if (await UserConsentVerifier.CheckAvailabilityAsync() != UserConsentVerifierAvailability.Available || generation != privacyGeneration || exiting) return false;
            var result = await Windows.Security.Credentials.UI.UserConsentVerifierInterop.RequestVerificationForWindowAsync(
                WinRT.Interop.WindowNative.GetWindowHandle(this), current.Settings.English ? "Verify to access your CallJot library" : "验证身份以访问声笺资料库");
            return result == UserConsentVerificationResult.Verified && generation == privacyGeneration && !exiting;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
        { return false; }
        finally { verifying = false; }
    }

    private async void ToggleHello(object sender, RoutedEventArgs args)
    {
        if (verifying || shielded || exiting) return;
        if (!await VerifyUserAsync()) { ShowError(current.Settings.English ? "Verification failed. Check Windows sign-in options." : "未通过验证。请在 Windows 登录选项中检查 PIN 或生物识别设置。"); return; }
        bool enable = !current.Settings.RequireHello;
        HelloButton.IsEnabled = false;
        try
        {
            await Task.Run(() => coordinator.SetHelloAsync(enable, AppSettings.DefaultPath));
            if (enable && !shielded) inactivity.Start(); else inactivity.Stop();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { ShowError((current.Settings.English ? "Lock setting not saved · " : "锁定设置未保存 · ") + error.Message); }
        finally { HelloButton.IsEnabled = true; }
    }

    private async void Unlock(object sender, RoutedEventArgs args)
    {
        if (!shielded || verifying || exiting) return;
        int generation = privacyGeneration;
        if (current.Settings.RequireHello && !await VerifyUserAsync())
        {
            PrivacyMessage.Text = current.Settings.English ? "Verification failed. Check Windows sign-in options and retry." : "验证未通过。请检查 Windows 登录选项后重试。";
            return;
        }
        if (exiting || generation != privacyGeneration) return;
        shielded = false;
        island.Locked = false;
        LockedRecordings.Children.Clear();
        PrivacyCover.Visibility = Visibility.Collapsed;
        Nav.Visibility = Backdrop.Visibility = PlayerHost.Visibility = Visibility.Visible;
        AppTitle.IsPaneToggleButtonVisible = true;
        if (current.Settings.RequireHello) inactivity.Start();
        Nav.SelectedItem = HomeItem;
        Render(current);
        ReloadList();
    }
}
