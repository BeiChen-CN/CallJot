using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using CallJot.Detection;
using CallJot.Recording;
using CallJot.Diagnostics;
using Windows.System;
using Forms = System.Windows.Forms;

namespace CallJot.Shell;

internal enum TrayTarget { Home, Library, Settings }

public sealed partial class TrayPanel : Window
{
    private readonly MainWindow owner;
    private RecordingStatus? selected;
    internal CallIdentity? SelectedId => selected?.Id;
    private RecordingStatus[] sessions = [];
    private bool updating, shuttingDown;
    private string idle = "等待通话";
    private string? result;
    private string savedFiles = "暂无录制";
    private long dismissedAt;

    internal TrayPanel(MainWindow owner)
    {
        this.owner = owner;
        InitializeComponent();
        foreach (var button in new[] { CloseButton, Primary, PauseButton, Mark, NextCall, LibraryButton, SettingsButton, HomeButton })
            Motion.Press(button);
        Pin.Click += (_, _) =>
        {
            PinIcon.Glyph = Pin.IsChecked == true ? "\uE77A" : "\uE718";
            Motion.Reveal(PinIcon, offset: 4);
        };
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        AppWindow.IsShownInSwitchers = false;
        Appearance.Attach(this);
        AppWindow.Closing += (_, e) =>
        {
            if (shuttingDown) return;
            e.Cancel = true;
            Hide();
        };
        Activated += (_, e) =>
        {
            if (!shuttingDown && e.WindowActivationState == WindowActivationState.Deactivated &&
                Pin.IsChecked != true && AppWindow.IsVisible)
            {
                dismissedAt = Environment.TickCount64;
                Hide();
            }
        };
    }

    internal void Toggle(bool fromIsland)
    {
        if (AppWindow.IsVisible && !fromIsland) { Hide(); return; }
        // Clicking the taskbar can deactivate the panel before the tray mouse-up arrives.
        if (!fromIsland && Environment.TickCount64 - dismissedAt < 250) return;
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        var work = screen.WorkingArea;
        AppWindow.Move(new(work.Right - 40, work.Bottom - 40));
        double scale = DesktopWindow.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        int gap = (int)Math.Round(12 * scale);
        int width = Math.Min(work.Width - gap * 2, (int)Math.Round(372 * scale));
        int height = Math.Min(work.Height - gap * 2, (int)Math.Round((sessions.Length > 1 ? 474 : 458) * scale));
        AppWindow.MoveAndResize(new(work.Right - width - gap, work.Bottom - height - gap, width, height));
        Appearance.ShowArtwork(Art, Appearance.CurrentScene);
        AppWindow.Show();
        Activate();
        PanelRoot.Focus(FocusState.Programmatic);
        Motion.Reveal(Dashboard, offset: 15);
        Motion.Reveal(Actions, 40);
        Motion.Reveal(Shortcuts, 80);
        Motion.Pulse(Pulse, selected?.State == RecordingState.Recording);
    }

    internal void Refresh(RecorderSnapshot snapshot, string idleText)
    {
        idle = idleText;
        result = snapshot.Result;
        sessions = snapshot.Sessions;
        updating = true;
        Reminder.IsOn = snapshot.Settings.AutoRecordEnabled;
        updating = false;
        Reminder.IsEnabled = !sessions.Any(s => CallView.ShowPause(s.State) || s.State is RecordingState.Starting or RecordingState.Stopping);
        NextCall.Visibility = sessions.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        Select(Array.Find(sessions, s => s.Id == SelectedId) ?? Array.Find(sessions, s => s.State == RecordingState.Recording)
            ?? Array.Find(sessions, s => CallView.ShowPause(s.State)) ?? sessions.FirstOrDefault());
        if (AppWindow.IsVisible) Appearance.ShowArtwork(Art, Appearance.CurrentScene);
    }

    internal void UpdateFiles(int count, string? latest, bool failed)
    {
        savedFiles = failed ? "无法读取录制目录" : count == 0 ? "暂无录制" : $"共 {count} 条 · 最近 {latest}";
        if (selected == null && result == null) Info.Text = savedFiles;
    }

    private Storage.RecordingFile? recent;
    internal void Recent(Storage.RecordingFile[] files)
    {
        recent = Array.Find(files, f => f.Playable && !Settings.NetworkPolicy.IsNetworkPath(f.Path) && File.Exists(f.Path));
        RecentLabel.Text = recent == null ? "暂无本机录制" : "播放 · " + recent.Name;
        RecentPlay.IsEnabled = recent != null && !sessions.Any(s => s.Busy);
    }

    private void OpenRecent(object sender, RoutedEventArgs e)
    {
        if (recent == null || sessions.Any(s => s.Busy)) return;
        Hide();
        owner.PlayRecent(recent);
    }

    private void ChangeInput(object sender, RoutedEventArgs e)
    {
        Hide();
        owner.OpenFromTray(TrayTarget.Settings);
        if (selected is { State: RecordingState.Recording }) owner.SwitchInput(selected);
        else if (!sessions.Any(s => s.Busy)) owner.OpenSources();
    }

    private void Select(RecordingStatus? session)
    {
        if (selected?.Id != session?.Id || session?.State != RecordingState.Recording)
            Voice.Value = Mic.Value = 0;
        bool changed = selected?.State != session?.State || selected?.Id != session?.Id;
        selected = session;
        RecentPlay.IsEnabled = recent != null && !sessions.Any(s => s.Busy);
        SourceControl.Content = session?.State == RecordingState.Recording ? "切换麦克风" : "通话来源";
        SourceControl.IsEnabled = !sessions.Any(s => s.Busy) || session?.State == RecordingState.Recording;
        var state = session?.State;
        Status.Text = session == null ? idle : $"{session.Id.Source.Label()} · {CallView.Label(session)}";
        Dot.Fill = DesktopWindow.Brush(state is RecordingState.Recording or RecordingState.Failed ? "Danger" : "Accent");
        Mark.Visibility = PauseButton.Visibility = CallView.ShowPause(state) ? Visibility.Visible : Visibility.Collapsed;
        Mark.IsEnabled = state == RecordingState.Recording;
        PauseButton.Content = CallView.PauseLabel(state);
        PauseButton.IsEnabled = CallView.CanTogglePause(session);
        Primary.IsEnabled = state is not (RecordingState.Starting or RecordingState.Stopping or RecordingState.Pausing or RecordingState.Resuming);
        PrimaryText.Text = state switch
        {
            RecordingState.Recording or RecordingState.Paused => "停止并保存",
            RecordingState.Starting or RecordingState.Stopping or RecordingState.Pausing or RecordingState.Resuming => Status.Text,
            RecordingState.AwaitingConfirmation => "查看确认窗口",
            RecordingState.Failed when session!.Active => "重试录制",
            RecordingState.Suppressed => "开始录制",
            _ => "打开录制目录"
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Primary, PrimaryText.Text);
        PrimaryIcon.Glyph = state switch
        {
            RecordingState.Recording or RecordingState.Paused => "\uE71A",
            RecordingState.AwaitingConfirmation => "\uE8BD",
            RecordingState.Suppressed or RecordingState.Failed when session!.Active => "\uE7C8",
            RecordingState.Starting or RecordingState.Stopping or RecordingState.Pausing or RecordingState.Resuming => "\uE823",
            _ => "\uED25"
        };
        InfoIcon.Glyph = result?.Contains("磁盘") == true ? "\uE7BA" : "\uE917";
        if (AppWindow.IsVisible && changed)
        {
            Motion.Reveal(Status, offset: 5);
            Motion.Reveal(Actions);
            Motion.Pulse(Pulse, state == RecordingState.Recording);
        }
        Time.Text = CallView.TimeText(session);
        var hint = session is { Alert: not CaptureAlert.None } ? session.Alert.Detail() : CallView.ResumeHint(session);
        Info.Text = result?.Contains("磁盘") == true ? result : sessions.Length > 1 ? $"{session!.Id.Source.Label()}进程 {session.Id.RootProcessId} · {hint ?? $"共 {sessions.Length} 路"}" :
            session?.Error ?? hint ?? (session?.Stale == true ? "通话状态暂不可读" : result ??
            (session?.Path != null ? Path.GetFileName(session.Path) : savedFiles));
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(Info, Info.Text);
    }

    internal void Tick(CallIdentity id, string elapsed)
    {
        if (SelectedId == id && Time.Text != elapsed) Time.Text = elapsed;
    }

    internal void Levels(CallIdentity id, float voice, float mic)
    {
        if (selected?.Id != id || selected.State != RecordingState.Recording) return;
        Voice.Value = voice;
        Mic.Value = mic;
    }

    private void SwitchCall(object sender, RoutedEventArgs args)
    {
        if (sessions.Length > 1) Select(sessions[(Array.IndexOf(sessions, selected) + 1) % sessions.Length]);
    }

    private void InvokePrimary(object sender, RoutedEventArgs args)
    {
        if (selected is { Active: true } call)
        {
            if (call.State is not (RecordingState.Recording or RecordingState.Paused)) Hide();
            owner.ControlCall(call);
        }
        else { Hide(); owner.ShowRecordingFolder(); }
    }

    private void TogglePause(object sender, RoutedEventArgs args)
    {
        if (selected is { } call && CallView.CanTogglePause(call)) owner.TogglePause(call);
    }

    private void Bookmark(object sender, RoutedEventArgs args)
    {
        if (selected is { State: RecordingState.Recording } call) owner.MarkCall(call);
    }

    internal void Feedback(RecordingStatus call, string message)
    {
        if (selected != call) return;
        Info.Text = message;
        InfoIcon.Glyph = "\uE734";
        if (AppWindow.IsVisible) Motion.Reveal(Info, offset: 5);
    }

    private void ToggleReminder(object sender, RoutedEventArgs args)
    {
        if (!updating) owner.SetAutomatic(Reminder.IsOn);
    }

    private void OpenHome(object sender, RoutedEventArgs args) => Navigate(TrayTarget.Home);
    private void OpenLibrary(object sender, RoutedEventArgs args) => Navigate(TrayTarget.Library);
    private void OpenSettings(object sender, RoutedEventArgs args) => Navigate(TrayTarget.Settings);
    private void Navigate(TrayTarget target) { Hide(); owner.OpenFromTray(target); }
    private void Dismiss(object sender, RoutedEventArgs args) => Hide();
    private void Hide()
    {
        Motion.Pulse(Pulse, false);
        AppWindow.Hide();
    }
    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) { args.Handled = true; Hide(); }
    }
    internal void Shutdown() { shuttingDown = true; Close(); }
}
