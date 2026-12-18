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
    private bool updating, shuttingDown, english;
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
        Appearance.Changed += RefreshArtwork;
        Closed += (_, _) => Appearance.Changed -= RefreshArtwork;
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

    private void RefreshArtwork() => Appearance.ShowArtwork(Art, Appearance.CurrentScene);

    internal void Refresh(RecorderSnapshot snapshot, string idleText)
    {
        idle = idleText;
        if (english != snapshot.Settings.English) ApplyLanguage(snapshot.Settings.English);
        result = snapshot.Result;
        sessions = snapshot.Sessions;
        updating = true;
        Reminder.IsOn = snapshot.Settings.AutoRecordEnabled;
        updating = false;
        Reminder.IsEnabled = !sessions.Any(s => s.Busy);
        NextCall.Visibility = sessions.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        Select(Array.Find(sessions, s => s.Id == SelectedId) ?? Array.Find(sessions, s => s.State == RecordingState.Recording)
            ?? Array.Find(sessions, s => CallView.ShowPause(s.State)) ?? sessions.FirstOrDefault());
        if (AppWindow.IsVisible) Appearance.ShowArtwork(Art, Appearance.CurrentScene);
    }

    private void ApplyLanguage(bool en)
    {
        english = en;
        PanelRoot.Language = en ? "en-US" : "zh-CN";
        Title = en ? "CallJot · Quick controls" : "声笺 · CallJot · 快捷面板";
        PanelTitle.Text = en ? "Quick controls" : "快捷面板";
        CallLabel.Text = en ? "Call audio" : "通话声音";
        MicLabel.Text = en ? "Microphone" : "我的麦克风";
        MarkText.Text = en ? "Mark" : "加书签";
        ReminderText.Text = en ? "Ask to record" : "接通时提醒录音";
        LibraryText.Text = en ? "Library" : "录制库";
        SettingsText.Text = en ? "Settings" : "设置";
        HomeText.Text = en ? "Home" : "主窗口";
        NextCall.Content = en ? "Next call" : "切换通话";
        static void Name(UIElement element, string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);
        Name(Voice, CallLabel.Text);
        Name(Mic, MicLabel.Text);
        Name(Mark, MarkText.Text);
        Name(Reminder, ReminderText.Text);
        Name(LibraryButton, LibraryText.Text);
        Name(HomeButton, HomeText.Text);
        Name(SettingsButton, SettingsText.Text);
        Name(RecentPlay, en ? "Play latest recording" : "播放最近录制");
        Name(Pin, en ? "Pin quick controls" : "固定面板");
        Name(CloseButton, en ? "Hide quick controls" : "收起面板");
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(Pin, en ? "Pin" : "固定面板");
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(CloseButton, en ? "Hide" : "收起面板");
        UpdateFiles(fileCount, lastDuration, listFailed);
        UpdateRecentLabel();
    }

    private int fileCount;
    private string? lastDuration;
    private bool listFailed;
    internal void UpdateFiles(int count, string? latest, bool failed)
    {
        (fileCount, lastDuration, listFailed) = (count, latest, failed);
        savedFiles = english ? failed ? "Folder unavailable" : count == 0 ? "No recordings" : $"Recordings: {count} · Latest {latest}" :
            failed ? "无法读取录制目录" : count == 0 ? "暂无录制" : $"共 {count} 条 · 最近 {latest}";
        if (selected == null && result == null) Info.Text = savedFiles;
    }

    private Storage.RecordingFile? recent;
    internal void Recent(Storage.RecordingFile[] files)
    {
        recent = Array.Find(files, f => f.Playable && !Settings.NetworkPolicy.IsNetworkPath(f.Path) && File.Exists(f.Path));
        UpdateRecentLabel();
        RecentPlay.IsEnabled = recent != null && !sessions.Any(s => s.Busy);
    }

    private void UpdateRecentLabel() => RecentLabel.Text = recent == null
        ? english ? "No local recordings" : "暂无本机录制" : (english ? "Play · " : "播放 · ") + recent.Name;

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
        SourceControl.Content = session?.State == RecordingState.Recording ? english ? "Switch mic" : "切换麦克风" : english ? "Sources" : "通话来源";
        SourceControl.IsEnabled = !sessions.Any(s => s.Busy) || session?.State == RecordingState.Recording;
        var state = session?.State;
        Status.Text = session == null ? idle : $"{session.Id.Source.DisplayName(english)} · {CallView.Label(session, english)}";
        Dot.Fill = DesktopWindow.Brush(state is RecordingState.Recording or RecordingState.Failed ? "Danger" : "Accent");
        Mark.Visibility = PauseButton.Visibility = CallView.ShowPause(state) ? Visibility.Visible : Visibility.Collapsed;
        Mark.IsEnabled = state == RecordingState.Recording;
        PauseButton.Content = CallView.PauseLabel(state, english);
        PauseButton.IsEnabled = CallView.CanTogglePause(session);
        Primary.IsEnabled = state is not (RecordingState.Starting or RecordingState.Stopping or RecordingState.Pausing or RecordingState.Resuming);
        PrimaryText.Text = state switch
        {
            RecordingState.Recording or RecordingState.Paused => english ? "Save" : "停止并保存",
            RecordingState.Starting or RecordingState.Stopping or RecordingState.Pausing or RecordingState.Resuming => Status.Text,
            RecordingState.AwaitingConfirmation => english ? "Review call" : "查看确认窗口",
            RecordingState.Failed when session!.Active => english ? "Retry" : "重试录制",
            RecordingState.Suppressed => english ? "Record" : "开始录制",
            _ => english ? "Open folder" : "打开录制目录"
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
        string? detail = session?.Error ?? CallView.Hint(session, english);
        if (result?.Contains("磁盘") == true) detail = result;
        if (sessions.Length > 1 && session != null)
        {
            string identity = english ? $"PID {session.Id.RootProcessId} · {sessions.Length} calls" : $"进程 {session.Id.RootProcessId} · 共 {sessions.Length} 路";
            Info.Text = detail == null ? identity : $"{detail} · {identity}";
        }
        else Info.Text = detail ?? result ?? (session?.Busy == true ? Path.GetFileName(session.Path) : null) ?? savedFiles;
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
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(Info, message);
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
