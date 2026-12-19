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
    internal Task<Windows.Graphics.Imaging.SoftwareBitmap?> PreviewFrameAsync(RecordingStatus call) => coordinator.PreviewAsync(call);

    internal async void TogglePause(RecordingStatus call)
    {
        if (exiting || !current.Sessions.Contains(call)) return;
        long now = Environment.TickCount64;
        if (pauseTarget == call.Id && now - lastPause < System.Windows.Forms.SystemInformation.DoubleClickTime) return;
        pauseTarget = call.Id;
        lastPause = now;
        await Task.Run(() => coordinator.TogglePauseAsync(call));
    }

    private bool marking;
    private async void AddIslandBookmark(bool capture)
    {
        if (shielded || marking || exiting || islandCall is not { State: RecordingState.Recording } call) return;
        var time = call.Elapsed;
        marking = true;
        try
        {
            string? note = null;
            byte[]? png = null;
            if (capture)
            {
                using var frame = await coordinator.PreviewAsync(call, true);
                if (frame == null) { island.Feedback(island.English ? "No video" : "暂无画面"); return; }
                using var output = new MemoryStream();
                using var stream = output.AsRandomAccessStream();
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
                encoder.SetSoftwareBitmap(frame);
                await encoder.FlushAsync();
                png = output.ToArray();
            }
            else
            {
                OpenFromTray(TrayTarget.Home);
                var input = new TextBox { Header = Storage.RecordingFile.FormatDuration(time), MaxLength = 2048, AcceptsReturn = true,
                    MinWidth = 300, MinHeight = 90, TextWrapping = TextWrapping.Wrap };
                var dialog = new ContentDialog { Title = island.English ? "Add call note" : "添加通话备注", Content = input,
                    PrimaryButtonText = island.English ? "Add bookmark" : "添加书签", CloseButtonText = island.English ? "Cancel" : "取消" };
                dialog.Opened += (_, _) => input.Focus(FocusState.Keyboard);
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
                note = input.Text.Trim();
            }
            if (exiting || shielded) return;
            bool added = await coordinator.MarkAsync(call.Id, call.Started, time, note, png);
            if (exiting || shielded || islandCall?.Id != call.Id || islandCall.Started != call.Started) return;
            if (!added) ShowError("添加失败，请检查录制状态、资料库、书签间隔及截帧容量。");
            island.Feedback(island.English ? added ? capture ? "Captured" : "Noted" : "Not saved" : added ? capture ? "已截帧" : "已备注" : "未添加");
        }
        catch (Exception e) when (LibraryError(e) || e is InvalidOperationException)
        { if (!exiting) ShowError("添加失败 · " + e.Message); }
        finally { marking = false; }
    }

    private void HandleShortcut(ShortcutAction action)
    {
        if (shielded && action != ShortcutAction.Stop) return;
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
            ShortcutLabels(settings, current.Settings.English);
        }
        catch (InvalidOperationException error) { ShortcutStatus.Text = error.Message; }
    }

    private void ShortcutLabels(ShortcutSettings settings, bool en)
    {
        string name = en ? "Command palette" : "命令面板";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PaletteButton, name);
        ToolTipService.SetToolTip(PaletteButton, settings.Palette == System.Windows.Forms.Keys.None ? name :
            $"{name} · {ShortcutSettings.Modifiers[settings.Palette & System.Windows.Forms.Keys.Modifiers]} + {ShortcutSettings.KeyNames[settings.Palette & System.Windows.Forms.Keys.KeyCode]}");
        ShortcutStatus.Text = en ? settings.Enabled ? "Enabled" : "Disabled" : settings.Enabled ? "已启用" : "未启用";
    }

    private async void EditShortcuts(object sender, RoutedEventArgs args)
    {
        var dialog = new ShortcutDialog(current.Settings.Shortcuts);
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting) return;
        try
        {
            shortcuts.Apply(dialog.Value);
            if (!await Configure(current.Settings with { Shortcuts = dialog.Value }))
            {
                shortcuts.Apply(current.Settings.Shortcuts);
                ShortcutStatus.Text = current.Settings.English ? "Changes not saved" : "设置未保存";
            }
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
            RecoveryStatus.Text = files.Length == 0
                ? (current.Settings.English ? "No interrupted recordings" : "暂无待恢复项目")
                : RecoveryNotice.Message;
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
