using CallJot.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Security.Credentials.UI;

namespace CallJot;

public sealed partial class MainWindow
{
    private bool shielded, verifying;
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
        Closed += (_, _) => inactivity.Stop();
        if (current.Settings.RequireHello) Shield();
        UpdatePrivacyLabel();
    }

    private void UpdatePrivacyLabel()
    {
        HelloButton.Content = current.Settings.RequireHello ? "关闭 Windows Hello" : "启用 Windows Hello";
        PrivacyHint.Text = current.Settings.RequireHello ? "启动、关闭到托盘或 5 分钟未操作后锁定。不会加密磁盘文件。" : "隐藏资料库、搜索和字幕。界面锁不会加密磁盘文件。";
    }

    private void Shield()
    {
        if (shielded || exiting) return;
        SetMode(DesktopMode.Standard);
        siyuanSync?.Cancel();
        cloudWrite?.Cancel();
        shielded = true;
        reviewQuery?.Cancel();
        reviewFlow?.Cancel();
        grouping?.Cancel();
        inactivity.Stop();
        activeSearch?.Cancel();
        openRequest++;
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
        PrivacyMessage.Text = current.Settings.RequireHello ? "使用 Windows Hello 验证身份" : "资料库和预览已隐藏";
        UnlockButton.Focus(FocusState.Programmatic);
    }
    private void ShieldNow(object sender, RoutedEventArgs e) => Shield();

    private async Task<bool> VerifyUserAsync()
    {
        if (verifying || exiting) return false;
        verifying = true;
        try
        {
            if (await UserConsentVerifier.CheckAvailabilityAsync() != UserConsentVerifierAvailability.Available) return false;
            var result = await Windows.Security.Credentials.UI.UserConsentVerifierInterop.RequestVerificationForWindowAsync(
                WinRT.Interop.WindowNative.GetWindowHandle(this), "验证身份以访问声笺资料库");
            return result == UserConsentVerificationResult.Verified && !exiting;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
        { return false; }
        finally { verifying = false; }
    }

    private async void ToggleHello(object sender, RoutedEventArgs args)
    {
        if (!await VerifyUserAsync()) { ShowError("未通过验证。请在 Windows 登录选项中检查 PIN 或生物识别设置。"); return; }
        if (await Configure(current.Settings with { RequireHello = !current.Settings.RequireHello }))
        {
            UpdatePrivacyLabel();
            if (current.Settings.RequireHello) inactivity.Start(); else inactivity.Stop();
        }
    }

    private async void Unlock(object sender, RoutedEventArgs args)
    {
        if (current.Settings.RequireHello && !await VerifyUserAsync())
        {
            PrivacyMessage.Text = "验证未通过。请检查 Windows 登录选项后重试。";
            return;
        }
        if (exiting) return;
        shielded = false;
        PrivacyCover.Visibility = Visibility.Collapsed;
        Nav.Visibility = Backdrop.Visibility = PlayerHost.Visibility = Visibility.Visible;
        AppTitle.IsPaneToggleButtonVisible = true;
        if (current.Settings.RequireHello) inactivity.Start();
        Nav.SelectedItem = HomeItem;
        Render(coordinator.Snapshot);
        ReloadList();
    }
}
