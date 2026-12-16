using CallJot.Detection;
using CallJot.Recording;
using CallJot.Recovery;
using CallJot.Settings;
using CallJot.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private readonly ShortcutManager shortcuts;
    private ShortcutSettings? appliedShortcuts;
    private RecoveryWindow? recoveryWindow;
    private CallIdentity? pauseTarget;
    private long lastPause;
    private int recoveryScan;

    internal Task ToggleMuteAsync(RecordingStatus call) => coordinator.ToggleMuteAsync(call);

    internal async void TogglePause(RecordingStatus call)
    {
        if (exiting || !current.Sessions.Contains(call)) return;
        long now = Environment.TickCount64;
        if (pauseTarget == call.Id && now - lastPause < System.Windows.Forms.SystemInformation.DoubleClickTime) return;
        pauseTarget = call.Id;
        lastPause = now;
        await Task.Run(() => coordinator.TogglePauseAsync(call));
    }

    private void HandleShortcut(ShortcutAction action)
    {
        if (exiting) return;
        if (action == ShortcutAction.Panel) { ToggleTrayPanel(); return; }
        if (action == ShortcutAction.Search)
        {
            OpenFromTray(TrayTarget.Library);
            Search.Focus(FocusState.Keyboard);
            Search.SelectAll();
            return;
        }
        var calls = current.Sessions.Where(s => s.Active).ToArray();
        var selected = calls.Length == 1 ? calls[0] : calls.FirstOrDefault(c => c.Id == panel?.SelectedId);
        if (selected == null) { ShowPanel(true); return; }
        switch (action)
        {
            case ShortcutAction.Start when selected.State is RecordingState.AwaitingConfirmation or RecordingState.Suppressed or RecordingState.Failed:
            case ShortcutAction.Stop when selected.State is RecordingState.Recording or RecordingState.Paused:
                ControlCall(selected);
                break;
            case ShortcutAction.Pause when selected.State is RecordingState.Recording or RecordingState.Paused:
                TogglePause(selected);
                break;
            case ShortcutAction.Bookmark when selected.State == RecordingState.Recording:
                MarkCall(selected);
                break;
        }
    }

    private void ApplyShortcuts(ShortcutSettings settings)
    {
        if (appliedShortcuts == settings) return;
        try
        {
            shortcuts.Apply(settings);
            appliedShortcuts = settings;
            ToolTipService.SetToolTip(PaletteButton, settings.Palette == System.Windows.Forms.Keys.None ? "命令面板" :
                $"命令面板 · {ShortcutSettings.Modifiers[settings.Palette & System.Windows.Forms.Keys.Modifiers]} + {ShortcutSettings.KeyNames[settings.Palette & System.Windows.Forms.Keys.KeyCode]}");
            ShortcutStatus.Text = settings.Enabled ? "已启用" : "未启用";
        }
        catch (InvalidOperationException error) { ShortcutStatus.Text = error.Message; }
    }

    private async void EditShortcuts(object sender, RoutedEventArgs args)
    {
        var dialog = new ShortcutDialog(current.Settings.Shortcuts);
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting) return;
        try
        {
            shortcuts.Apply(dialog.Value);
            if (!await Configure(current.Settings with { Shortcuts = dialog.Value }))
                ShortcutStatus.Text = "设置未保存";
        }
        catch (InvalidOperationException e) { ShowError(e.Message); }
    }

    private async void CheckRecovery()
    {
        int version = ++recoveryScan;
        string folder = current.Settings.OutputDirectory;
        try
        {
            NetworkPolicy.RequireLocal(folder);
            var files = await Task.Run(() => RecoveryService.Scan(folder));
            if (exiting || version != recoveryScan) return;
            RecoveryNotice.Message = $"发现 {files.Length} 条未完成的录制";
            RecoveryStatus.Text = files.Length == 0 ? "暂无待恢复项目" : RecoveryNotice.Message;
            RecoveryNotice.IsOpen = files.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (version == recoveryScan && !exiting) RecoveryStatus.Text = ex.Message;
        }
    }

    private void ShowRecovery(object sender, RoutedEventArgs args)
    {
        if (NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(current.Settings.OutputDirectory))
        {
            ShowError("离线模式下请选择本地录制目录");
            return;
        }
        if (recoveryWindow == null)
        {
            recoveryWindow = new RecoveryWindow(current.Settings.OutputDirectory, _ => { ReloadList(); CheckRecovery(); });
            recoveryWindow.PreviewEnabled = !captureBusy;
            recoveryWindow.Closed += (_, _) => { recoveryWindow = null; if (!exiting) CheckRecovery(); };
        }
        recoveryWindow.Activate();
    }
}
