using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NAudio.CoreAudioApi;
using CallJot.Detection;
using CallJot.Diagnostics;
using CallJot.Recording;
using CallJot.Settings;
using CallJot.Shell;
using CallJot.Storage;
using CallJot.Plugins;

namespace CallJot;

public sealed partial class MainWindow : Window
{
    private sealed record Device(string? Id, string Name)
    {
        public override string ToString() => Name;
    }
    private readonly RecordingCoordinator coordinator;
    private readonly RecordingStore store;
    private LibraryDatabase? Database => store.Library;
    private static void SetLegacyMode(bool enabled)
    {
        Directory.CreateDirectory(UserPaths.Data);
        string marker = Path.Combine(UserPaths.Data, "legacy-mode");
        if (enabled) File.WriteAllText(marker, "");
        else File.Delete(marker);
    }
    private RecorderSnapshot current;
    private readonly Dictionary<CallIdentity, CallView> views = [];
    private readonly RecordingIsland island = new();
    private readonly CallDetector detector;
    private IslandEditor? islandEditor;
    private TrayPanel? panel;
    private string idle = "等待通话";
    private RecordingStatus? islandCall;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private int listVersion;
    private RecordingFile[] recordings = [];
    private readonly Dictionary<string, Guid> automaticTranscripts = new(StringComparer.OrdinalIgnoreCase);
    private bool directoryFailed;
    private bool updating, exiting;
    private FrameworkElement? activePage;
    private readonly Motion pageMotion = new();
    private ThemeMode? displayedMode;
    private ConfirmationWindow? prompt;
    private ConfirmationWindow? previewPrompt;
    private CallDiagnostics? diagnostics;
    private CallJot.Devices.DeviceWindow? deviceWindow;
    private bool trialStopping;
    private bool? offlineApplied;
    internal Task Transcription { get; private set; } = Task.CompletedTask;
    internal event Action? HiddenToTray;
    internal event Action<bool, bool, string, bool>? TrayChanged;

    internal MainWindow(RecordingCoordinator coordinator, RecordingStore store, CallDetector detector)
    {
        this.detector = detector;
        this.coordinator = coordinator;
        this.store = store;
        current = coordinator.Snapshot;
        plugins = new PluginCatalog(preview: current.Settings.PreviewPlugins);
        InitializeComponent();
        shortcuts = new(HandleShortcut);
        InitializeTranscript();
        Root.PreviewKeyDown += PaletteKeyDown;
        Root.PreviewKeyDown += WorkspaceKey;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitle);
        DesktopWindow.Center(this, 1080, 780);
        Nav.SelectedItem = HomeItem;
        Motion.TraceBorder(AllRecordings, Outline);
        Motion.Press(AllRecordings);
        Look.Owner = this;
        ContentFrame.SizeChanged += (_, e) => StudioSourcesLabel.Visibility = e.NewSize.Width < 760 ? Visibility.Collapsed : Visibility.Visible;
        Studio.SizeChanged += (_, _) => ApplyStudio();
        Root.AddHandler(UIElement.PreviewKeyDownEvent, (Microsoft.UI.Xaml.Input.KeyEventHandler)((sender, e) => activePlayer?.HandleKey(sender, e)), false);
        activePage = Studio;
        Appearance.Changed += RefreshAppearance;
        Closed += (_, _) => Appearance.Changed -= RefreshAppearance;
        Look.Selected += ChooseAppearance;
        Root.AddHandler(UIElement.PointerMovedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)MoveReflection, true);
        RefreshAppearance();
        Recent.SizeChanged += (_, _) => RefreshEmptyArtwork();
        DesktopWindow.SetMinimumSize(this, 800, 640, () => desktopMode switch
        {
            DesktopMode.Mini => (458, 410), DesktopMode.Compact => (690, 535), _ => (800, 640)
        });
        AppWindow.Closing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            diagnostics?.Close();
            activePlayer?.Pause();
            if (current.Settings.RequireHello) Shield();
            AppWindow.Hide();
            HiddenToTray?.Invoke();
        };
        var queue = DispatcherQueue;
        coordinator.Changed += snapshot => queue.TryEnqueue(() => { if (!exiting) Render(snapshot); });
        coordinator.RecordingSaved += (id, path) => queue.TryEnqueue(() =>
        {
            if (exiting || !current.Settings.ActiveAi.AutoTranscribe || !plugins.Enabled(ExtensionId.AI)) return;
            automaticTranscripts[path] = id;
            ReloadList();
        });
        coordinator.Levels += (id, voice, mic) => queue.TryEnqueue(() =>
        {
            if (exiting || !views.TryGetValue(id, out var view)) return;
            view.Levels(voice, mic);
            panel?.Levels(id, voice, mic);
            if (islandCall?.Id == id) island.Levels(voice, mic);
        });
        island.Configure(current.Settings.Island);
        island.Moved += async value =>
        {
            if (islandEditor != null) islandEditor.LoadValue(value);
            else await Configure(current.Settings with { Island = value });
        };
        island.ShowPanel += () => ShowPanel(true);
        island.StopRequested += () => { if (islandCall != null) ControlCall(islandCall); };
        island.MarkRequested += () => { if (!shielded && islandCall != null) MarkCall(islandCall); };
        island.NoteRequested += () => AddIslandBookmark(false);
        island.SnapshotRequested += () => AddIslandBookmark(true);
        island.CaptionRequested += ToggleCaptions;
        island.PauseRequested += () => { if (islandCall != null) TogglePause(islandCall); };
        clock.Tick += (_, _) => UpdateTime();
    }

    internal async void Initialize(string? warning)
    {
        Render(current);
        ApplyLanguage(current.Settings.English);
        InitializeHostUpdate();
        InitializePrivacy();
        compressionTimer.Tick += CompressNext;
        RefreshCompression();
        StartWatching();
        CheckRecovery();
        if (plugins.LegacyPending().Count > 0) ShowError("检测到旧插件，请在插件页一键补齐兼容版本。");
        ReloadList();
        if (warning != null) ShowError(warning);
        bool first = warning == null && !File.Exists(AppSettings.DefaultPath);
        var devices = new List<Device> { new(null, "系统默认输入") };
        try
        {
            await Task.Run(() =>
            {
                using var enumerator = new MMDeviceEnumerator();
                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                    using (device) devices.Add(new(device.ID, device.FriendlyName));
            });
        }
        catch (Exception e) { ShowError("无法枚举麦克风 · " + e.Message); }
        if (exiting) return;
        string? id = current.Settings.MicrophoneDeviceId;
        if (!devices.Any(d => d.Id == id)) devices.Add(new(id, "已选设备不可用，请重新选择"));
        Devices.ItemsSource = devices;
        Devices.SelectedItem = devices.First(d => d.Id == id);
        GuideButton.IsEnabled = true;
        if (!AppWindow.IsVisible || captureBusy || shielded) return;
        if (first) await RecordingGuideAsync();
        if (!exiting) OfferSetupPlugins();
    }

    private void Render(RecorderSnapshot snapshot)
    {
        bool reload = current.Settings.OutputDirectory != snapshot.Settings.OutputDirectory || current.Settings.Offline != snapshot.Settings.Offline ||
            current.Sessions.Any(s => s.State == RecordingState.Stopping) || current.Result != snapshot.Result;
        bool checkRecovery = current.Settings.OutputDirectory != snapshot.Settings.OutputDirectory || current.Settings.Offline != snapshot.Settings.Offline ||
            snapshot.Sessions.Any(s => s.State == RecordingState.Failed) && current.Sessions.Any(s => s.Busy);
        bool watchChanged = current.Settings.OutputDirectory != snapshot.Settings.OutputDirectory || current.Settings.WatchFolder != snapshot.Settings.WatchFolder ||
            current.Settings.Vault.Folder != snapshot.Settings.Vault.Folder || !current.Settings.Contacts.Equals(snapshot.Settings.Contacts);
        bool helloChanged = current.Settings.RequireHello != snapshot.Settings.RequireHello;
        current = snapshot;
        if (helloChanged) UpdatePrivacyLabel(current.Settings.English);
        if (watchChanged) StartWatching();
        IslandDescription.Text = IslandEditor.Describe(snapshot.Settings.Island);
        if (checkRecovery) CheckRecovery();
        ApplyShortcuts(snapshot.Settings.Shortcuts);
        var sources = detector.Sources = snapshot.Settings.Sources;
        string sourceNames = sources.Labels;
        bool enSources = snapshot.Settings.English;
        int sourceCount = new[] { sources.Weixin, sources.QQ, sources.TencentMeeting, sources.Feishu, sources.DingTalk, sources.Discord, sources.Teams }.Count(x => x);
        SourceInfo.Text = sourceNames.Length == 0
            ? (enSources ? "Monitoring off" : "监听已关闭")
            : (enSources ? $"{sources.DisplayLabels(true)} · {sources.Rules.Length} ignore rule(s)" : $"{sourceNames} · {sources.Rules.Length} 条忽略规则");
        SourcesMenuSummary.Text = SourceInfo.Text;
        SourcesDot.Fill = DesktopWindow.Brush(sourceCount == 0 ? "Subtle" : "Accent");
        StudioSourcesLabel.Text = sourceCount == 0
            ? (enSources ? "Sources off" : "未开启来源")
            : (enSources ? $"{sourceCount} source(s)" : $"监听 {sourceCount} 个来源");
        ToolTipService.SetToolTip(StudioSources, SourceInfo.Text);
        UpdateModelStatus();
        updating = true;
        ApplyNetworkMode(snapshot.Settings.Offline);
        SettingsReminder.IsOn = ReminderMenuItem.IsChecked = snapshot.Settings.AutoRecordEnabled;
        updating = false;
        Folder.Text = snapshot.Settings.OutputDirectory;
        ToolTipService.SetToolTip(Folder, Folder.Text);
        var sessions = snapshot.Sessions;
        bool busy = sessions.Any(s => s.Busy);
        if (recoveryWindow != null) recoveryWindow.PreviewEnabled = !busy;
        ManageSourcesMenuItem.IsEnabled = ReminderMenuItem.IsEnabled = SourceButton.IsEnabled = Devices.IsEnabled = Choose.IsEnabled = PreviewIsland.IsEnabled = EditProfile.IsEnabled = !busy;
        var preset = snapshot.Settings.Recording;
        RecordingProfile.Text = $"{preset.Audio.ToString().ToUpperInvariant()} · {preset.OutputSampleRate / 1000d:G} kHz    {preset.Video.ToString().ToUpperInvariant()} · {preset.Height}p · {preset.FrameRate} fps";
        if (busy != captureBusy && ai is IBackgroundTranscriber background) background.SetRecording(busy);
        if (busy != captureBusy) PluginChannel.IsEnabled = !busy && installationTokens.Count == 0 && batchUpdate == null;
        captureBusy = busy;
        if (busy) clipExport?.Cancel();
        if (busy) compression?.Cancel();
        if (busy) privateOperation?.Cancel();
        if (busy) reviewFlow?.Cancel();
        if (busy) grouping?.Cancel();
        activePlayer?.SetCaptureActive(busy);
        bool en = snapshot.Settings.English;
        island.English = en;
        idle = en ? snapshot.Phase switch
        {
            CallPhase.SourceUnavailable => sourceNames.Length == 0 ? "Monitoring off" : "Call app not running",
            CallPhase.DetectionUnavailable => "Restore the call window",
            CallPhase.Pending => "Waiting for connection",
            _ => "Waiting for a call"
        } : snapshot.Phase switch
        {
            CallPhase.SourceUnavailable => sourceNames.Length == 0 ? "监听已关闭" : $"未检测到{sourceNames}",
            CallPhase.DetectionUnavailable => "请恢复通话窗口",
            CallPhase.Pending => "等待接通",
            _ => "等待通话"
        };
        if (busy && snapshot.Result != null) ShowError(snapshot.Result);
        else if (busy) Footer.Visibility = Visibility.Collapsed;
        else if (reload && snapshot.Result != null) ShowError(snapshot.Result);
        string summary = sessions.Length switch { 0 => idle, 1 => sessions[0].Id.Source.DisplayName(en) + " · " + CallView.Label(sessions[0], en),
            _ => en ? $"{sessions.Length} calls" : $"{sessions.Length} 路通话" };
        trayStatus = summary;
        RefreshTray();
        panel?.Refresh(snapshot, idle);
        GoToCall.Content = summary + (en ? " · Recorder" : " · 返回录音台");
        UpdateShortcut();
        Calls.Children.Clear();
        views.Clear();
        if (sessions.Length == 0) AddCall(null, idle);
        foreach (var s in sessions) AddCall(s, idle);
        ApplyStudio();
        if (busy) clock.Start(); else clock.Stop();
        UpdateTime();
        if (reload) ReloadList();
        var pending = Array.Find(sessions, s => s.State == RecordingState.AwaitingConfirmation);
        PreviewConfirmation.IsEnabled = !busy && pending == null;
        if (!PreviewConfirmation.IsEnabled) previewPrompt?.Dismiss();
        if (shielded) { ShowLockedRecordings(); return; }
        if (prompt?.Request == pending?.Request) return;
        prompt?.Dismiss(immediately: pending != null);
        prompt = null;
        if (pending == null) return;
        prompt = new(pending, sessions.Length > 1, async (accepted, video, name) =>
        {
            trialStopping = accepted;
            try
            {
                if (accepted && deviceWindow != null) await deviceWindow.StopTrialAsync();
                if (accepted && recoveryWindow != null) await recoveryWindow.StopPreviewAsync();
                if (!exiting) await Task.Run(() => coordinator.AnswerAsync(pending.Id, pending.Request, accepted, video, name));
            }
            finally { trialStopping = false; }
        }, snapshot.Settings, MicrophoneLabel());
        prompt.Activate();
        if (Database is { } db && ContactProfile.Resolve(snapshot.Settings, pending.Id, pending.Details) is { AllowRecall: true } profile &&
            profile.Name == pending.Details?.Contact)
            _ = RecallAsync(db, profile, prompt, snapshot.Settings.English);
    }

    private string trayStatus = "";
    private void RefreshTray() => TrayChanged?.Invoke(current.Settings.AutoRecordEnabled, shielded || captureBusy,
        shielded ? current.Settings.English ? "Privacy mode" : "隐私模式" : trayStatus, current.Settings.English);

    private void AddCall(RecordingStatus? s, string idle)
    {
        var view = new CallView();
        view.Bind(s, current.Sessions.Length > 1, this, idle, current.Settings.English);
        Calls.Children.Add(view);
        if (s != null) views.Add(s.Id, view);
    }

    private RecordingStatus? captionOwner;
    private CancellationTokenSource? captionCancel;
    private Audio.CallAudioSession? captionSource;
    private Task captionWork = Task.CompletedTask;
    private long captionUntil;

    private void StopCaptions()
    {
        if (captionSource != null) captionSource.Captions = null;
        captionSource = null;
        captionOwner = null;
        captionCancel?.Cancel();
        captionCancel = null;
        island.Caption = null;
    }

    private void ToggleCaptions()
    {
        if (shielded) return;
        if (captionOwner != null) { StopCaptions(); return; }
        if (!captionWork.IsCompleted || islandCall is not { State: RecordingState.Recording, Stale: false } call) return;
        if (ai == null && plugins.Enabled(ExtensionId.AI)) LoadAi();
        if (ai is not ILocalCaptions engine) { island.Feedback(island.English ? "Install AI" : "缺 AI 插件"); return; }
        if (engine is ILocalSpeechEngine speech && speech.Negotiate(SpeechFeatures.Captions | SpeechFeatures.Cancellation) == null)
        { island.Feedback(island.English ? "No model" : "缺少模型"); return; }
        captionWork = ShowCaptionsAsync(call, engine);
    }

    private async Task ShowCaptionsAsync(RecordingStatus call, ILocalCaptions engine)
    {
        using var cancel = captionCancel = new();
        captionOwner = call;
        try
        {
            var source = await coordinator.CaptionSourceAsync(call);
            if (source == null || cancel.IsCancellationRequested) return;
            captionSource = source;
            var buffer = source.Captions = new Audio.CaptionBuffer();
            island.Caption = island.English ? "Listening…" : "等待语音…";
            var display = new Progress<string>(text =>
            {
                if (captionCancel != cancel || exiting || shielded) return;
                island.Caption = text;
                captionUntil = Environment.TickCount64 + 5400;
            });
            await Task.Run(() => engine.RecognizeAsync(buffer.Read(cancel.Token), buffer.WithGaps(display), cancel.Token), cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!exiting && !cancel.IsCancellationRequested) { island.Feedback(island.English ? "CC failed" : "字幕失败"); ShowError((island.English ? "Captions · " : "本机字幕 · ") + error.Message); }
        }
        finally { if (captionCancel == cancel) StopCaptions(); }
    }

    private async Task RecallAsync(LibraryDatabase db, ContactProfile profile, ConfirmationWindow target, bool english)
    {
        try
        {
            var notes = await Task.Run(() => db.Recall(profile, english));
            if (!shielded && !exiting && target == prompt && notes.Length > 0 && current.Settings.Contacts.Contains(profile))
                target.ShowRecall(profile.Name, notes);
        }
        catch (Exception e) when (LibraryError(e)) { if (!exiting && target == prompt) ShowError("未能读取历史承诺"); }
    }

    private void UpdateTime()
    {
        RecordingStatus? visible = null;
        int count = 0;
        string elapsed = "00:00:00";
        foreach (var s in current.Sessions)
        {
            if (!s.Busy) continue;
            var time = views[s.Id].Tick(s);
            panel?.Tick(s.Id, time);
            if (s.State is RecordingState.Recording or RecordingState.Paused) count++;
            if (visible == null || (visible.State != RecordingState.Recording && s.State == RecordingState.Recording))
            {
                visible = s;
                elapsed = time;
            }
        }
        islandCall = count == 1 && visible?.State is RecordingState.Recording or RecordingState.Paused ? visible : null;
        if (captionOwner != null && (islandCall is not { State: RecordingState.Recording, Stale: false } ||
            islandCall.Id != captionOwner.Id || islandCall.Request != captionOwner.Request || islandCall.Started != captionOwner.Started))
        {
            bool interrupted = current.Sessions.Any(s => s.Id == captionOwner.Id && s.Request == captionOwner.Request && s.Busy);
            StopCaptions();
            if (interrupted && !shielded) island.Feedback(island.English ? "CC off" : "字幕中断");
        }
        if (island.Caption != null && Environment.TickCount64 > captionUntil) island.Caption = island.English ? "Listening…" : "等待语音…";
        var warning = CaptureAlert.None;
        foreach (var s in current.Sessions) if (s.Alert > warning) warning = s.Alert;
        island.SnapshotEnabled = islandCall is { Video: true, Stale: false, State: RecordingState.Recording } && Database != null;
        string? state = visible == null ? null : count > 1 ? island.English ? $"{count} calls" : $"{count} 路通话" :
            !island.English && visible.Video && visible.State == RecordingState.Recording ? "录制视频" : CallView.Label(visible, island.English);
        island.Update(state, elapsed, islandCall != null, islandCall?.State == RecordingState.Paused,
            islandCall?.CanResume == true, warning.Short(island.English));
    }

    private async void ReloadList()
    {
        int version = ++listVersion;
        var snapshot = current;
        try
        {
            var files = await Task.Run(() => store.List(snapshot.Settings.OutputDirectory,
                snapshot.Sessions.Where(s => s.Busy).Select(s => s.Path).OfType<string>()));
            if (version != listVersion || exiting) return;
            SetRecordings(files, false);
        }
        catch (Exception ex) when (store.Library != null && ex is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (version != listVersion || exiting) return;
            store.Fallback("迁移未完成，已回退到文件夹模式 · " + ex.Message);
            ShowError(store.LibraryWarning!);
            ReloadList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (version != listVersion || exiting) return;
            SetRecordings([], true);
            ShowError("无法打开录制目录 · " + e.Message);
        }
    }

    private void ShowAppearance(object sender, RoutedEventArgs e) => Nav.SelectedItem = AppearanceItem;

    private async void ChooseAppearance(AppearanceSettings value)
    {
        Appearance.Apply(value);
        await Configure(current.Settings with { Appearance = value });
    }

    private void RefreshAppearance()
    {
        var settings = Appearance.Current;
        Backdrop.Refresh();
        foreach (CallView call in Calls.Children) call.ApplyStyle();
        ApplyStudio();
        RefreshEmptyArtwork();
        bool tiles = settings.LibraryTiles;
        SetSearchLayout(SearchResults.Visibility == Visibility.Visible, tiles);
        string layout = tiles ? "切换到列表" : "切换到卡片";
        ViewIcon.Glyph = tiles ? "\uE8FD" : "\uE80A";
        ToolTipService.SetToolTip(SwitchView, layout);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SwitchView, layout);
        Look.Refresh(displayedMode.HasValue && displayedMode != settings.Mode);
        displayedMode = settings.Mode;
        ThemeHint.Text = Look.Description;
        var material = Appearance.EffectiveMaterial;
        bool liquid = material == WindowMaterial.Liquid;
        bool frosted = material == WindowMaterial.Frosted;
        bool pearl = material == WindowMaterial.Pearl;
        bool smoke = material == WindowMaterial.Smoked;
        GlassLayer.Visibility = liquid || frosted || pearl || smoke ? Visibility.Visible : Visibility.Collapsed;
        Reflection.Visibility = liquid ? Visibility.Visible : Visibility.Collapsed;
        Pearl.Visibility = pearl ? Visibility.Visible : Visibility.Collapsed;
        Grain.Visibility = frosted || smoke ? Visibility.Visible : Visibility.Collapsed;
        Grain.Opacity = frosted ? .075 : .035;
        GlassLayer.Opacity = settings.Density switch { SurfaceDensity.Airy => 1, SurfaceDensity.Dense => .46, _ => .82 };
        if (GlassLayer.Visibility == Visibility.Collapsed) return;
        var palette = Appearance.Colors[settings.Accent];
        int hue = settings.UseCustom && settings.CustomRgb is int custom ? custom : Appearance.Dark ? palette.Dark : palette.Light;
        if (smoke) hue = 0x1A293C;
        else if (pearl) hue = 0xFEB1DB;
        TintLight.Color = Appearance.Rgb(hue, liquid ? (byte)112 : (byte)52);
        TintFade.Color = Appearance.Rgb(hue, 0);
        int second = hue;
        if (smoke) second = 0x67748D;
        else if (pearl) second = 0x8BD9FF;
        LowerLight.Color = Appearance.Rgb(second, liquid ? (byte)98 : (byte)42);
        LowerFade.Color = Appearance.Rgb(second, 0);
        Glint.Color = Appearance.Rgb(0xFFFFFF, Appearance.Dark ? (byte)36 : (byte)162);
    }

    private void MoveReflection(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (Appearance.EffectiveMaterial != WindowMaterial.Liquid || !Appearance.Animations ||
            GlassLayer.ActualWidth == 0 || GlassLayer.ActualHeight == 0) return;
        var point = args.GetCurrentPoint(GlassLayer).Position;
        Shine.GradientOrigin = Shine.Center = new(point.X / GlassLayer.ActualWidth, point.Y / GlassLayer.ActualHeight);
    }

    private void TogglePane(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;
    private void ShowLibrary(object sender, RoutedEventArgs e) => Nav.SelectedItem = LibraryItem;
    private void RefreshEmptyArtwork()
    {
        bool compact = Appearance.HighContrast || Appearance.Current.Style == VisualStyle.Minimal;
        EmptyArt.Visibility = !compact && Recent.ActualHeight >= 144 ? Visibility.Visible : Visibility.Collapsed;
        LibraryArt.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SwitchLibraryView(object sender, RoutedEventArgs args)
    {
        Motion.Pop(SwitchView);
        ChooseAppearance(Appearance.Current with { LibraryTiles = !Appearance.Current.LibraryTiles });
        Motion.StaggerIn(Appearance.Current.LibraryTiles ? Tiles : Files);
    }

    private void ResizeTiles(object sender, SizeChangedEventArgs args)
    {
        if (Tiles.ItemsPanelRoot is not ItemsWrapGrid grid) return;
        double width = Math.Max(1, args.NewSize.Width - 16);
        int columns = Math.Max(1, (int)(width / 260));
        grid.ItemWidth = Math.Floor(width / columns);
    }
    private void GoHome(object sender, RoutedEventArgs e) => Nav.SelectedItem = HomeItem;
    private void InvokeNavigation(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is "diagnose") OpenDiagnostics();
        else if (activePage == TranscriptPage && args.InvokedItemContainer == LibraryItem) ReturnToLibrary();
    }

    private void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (PageTitle == null || args.SelectedItem is not NavigationViewItem item) return;
        if (item != HomeItem && desktopMode is DesktopMode.Compact or DesktopMode.Mini) SetMode(DesktopMode.Standard);
        PageTitle.Text = item.Content.ToString();
        FrameworkElement next = item == HomeItem ? Studio : item == LibraryItem ? Library :
            item == AiItem ? AiPage : item == AppearanceItem ? LookPage : item == PluginsItem ? PluginsPage :
            item == AboutItem ? AboutPage : Preferences;
        if (activePage != null && activePage != next)
        {
            pageMotion.Navigate(activePage, next);
            Motion.Reveal(PageTitle, offset: 6);
        }
        if (activePage == TranscriptPage && next != TranscriptPage && plugins.IsActive(ExtensionId.VideoPlayer, activePlayer)) DetachPlayer();
        activePage = next;
        if (dockVisible) ShowDock(true);
        UpdateShortcut();
        if (item == SettingsItem) RefreshStartup();
        if (item == PluginsItem) RefreshPlugins();
        if (item == AiItem) LoadAi();
        if (item == AboutItem) RefreshAbout();
        if (item == LibraryItem)
        {
            Motion.Reveal(Stats, offset: 6);
            ReloadList();
        }
    }

    private void UpdateShortcut() => GoToCall.Visibility = activePage != Studio && current.Sessions.Length > 0
        ? Visibility.Visible : Visibility.Collapsed;

    private void OpenDirectory(object sender, RoutedEventArgs e) => ShowRecordingFolder();
    private void RefreshFiles(object sender, RoutedEventArgs e)
    {
        Motion.Spin(RefreshIcon);
        ReloadList();
    }
    private void PreviewRecordingIsland(object sender, RoutedEventArgs e) => island.Preview();

    private string MicrophoneLabel() => Devices.SelectedItem is Device device ? device.Name :
        current.Settings.MicrophoneDeviceId == null ? "系统默认输入" : "已选麦克风（尚未就绪）";

    private void InspectDevices(object sender, RoutedEventArgs args)
    {
        if (deviceWindow == null)
        {
            deviceWindow = new(current.Settings, () => captureBusy || trialStopping || exiting);
            deviceWindow.Closed += (_, _) => deviceWindow = null;
        }
        deviceWindow.Activate();
    }

    private async void OfflineChanged(object sender, RoutedEventArgs args)
    {
        if (updating) return;
        bool value = Offline.IsOn;
        Offline.IsEnabled = false;
        if (value) NetworkPolicy.Apply(true);
        try { await Configure(current.Settings with { Offline = value }); }
        finally { Offline.IsEnabled = true; }
    }

    private void ApplyNetworkMode(bool offline)
    {
        if (offlineApplied == offline) return;
        offlineApplied = offline;
        NetworkPolicy.Apply(offline);
        Offline.IsOn = offline;
        CheckUpdates.IsEnabled = !offline;
        UpdateBanner.IsOpen = false;
        foreach (var update in networkControls) update();
        if (offline)
        {
            activePlayer?.Pause();
            ShowError("完全离线模式 · 仅允许本地处理");
        }
        else if (Footer.Text.StartsWith("完全离线模式", StringComparison.Ordinal)) Footer.Visibility = Visibility.Collapsed;
    }

    private void VisitWebsite(object sender, RoutedEventArgs args)
    {
        if (NetworkPolicy.Offline) { ShowError("完全离线模式下无法打开网站"); return; }
        Launch(new((string)((HyperlinkButton)sender).Tag) { UseShellExecute = true });
    }

    private void PreviewRecordingPrompt(object sender, RoutedEventArgs args)
    {
        if (previewPrompt == null)
        {
            previewPrompt = new ConfirmationWindow(null, false, null, current.Settings, MicrophoneLabel());
            previewPrompt.Closed += (_, _) => previewPrompt = null;
        }
        previewPrompt.Activate();
    }

    private async void CustomizeIsland(object sender, RoutedEventArgs args)
    {
        var editor = islandEditor = new IslandEditor(current.Settings.Island);
        var dialog = new ContentDialog
        {
            Title = "录音灵动岛", Content = new ScrollViewer { Content = editor },
            PrimaryButtonText = "保存", CloseButtonText = "取消"
        };
        editor.PreviewChanged += island.Configure;
        island.BeginDesign();
        bool save = false;
        try
        {
            save = await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
            if (save && !exiting) await Configure(current.Settings with { Island = editor.Value });
        }
        finally
        {
            islandEditor = null;
            if (!exiting)
            {
                if (!save) island.Configure(current.Settings.Island);
                island.EndDesign();
            }
        }
    }
    private void FilterChanged(object sender, TextChangedEventArgs e) => FilterFiles();
    private void FilterSelected(object sender, SelectionChangedEventArgs e) { if (!updating) FilterFiles(); }

    private void SetRecordings(RecordingFile[] files, bool failed)
    {
        directoryFailed = failed;
        recordings = files;
        UpdateRecentLabels(current.Settings.English);
        panel?.UpdateFiles(files.Length, files.FirstOrDefault()?.Duration, failed);
        panel?.Recent(files);
        Recent.ItemsSource = files.Length <= 3 ? files : files[..3];
        if (current.Settings.Contacts.Count > 0)
            for (int i = 0; i < files.Length; i++)
                if (files[i].ContactProfileId != null) files[i] = ContactProfile.Apply(files[i], current.Settings.Contacts);
        ai?.SetFiles(files);
        if (automaticTranscripts.Count != 0 && !failed)
        {
            if (current.Settings.ActiveAi.AutoTranscribe && Database != null && plugins.Enabled(ExtensionId.AI))
            {
                LoadAi();
                if (ai is IAutomaticTranscriber automatic)
                    foreach (var file in files)
                        if (file.Playable && file.Status == "已保存" && automaticTranscripts.Remove(file.Path, out var id) && id == file.RecordingId)
                            automatic.EnqueueLocal(file);
            }
            if (!current.Sessions.Any(s => s.State == RecordingState.Stopping)) automaticTranscripts.Clear();
        }
        NoRecent.Visibility = files.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterFiles();
    }

    private async void FilterFiles()
    {
        if (SearchResults == null || shielded) return;
        activeSearch?.Cancel();
        using var search = activeSearch = new();
        string query = Search.Text.Trim();
        Dictionary<Guid, LibraryHit>? hits = null;
        try
        {
            if (query.Length > 0 && Database is { } db)
            {
                await Task.Delay(150, search.Token);
                hits = await Task.Run(() => db.Search(query, search.Token).ToDictionary(h => h.MediaId), search.Token);
                if (search.IsCancellationRequested || exiting) return;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (LibraryError(e))
        {
            if (search.IsCancellationRequested || exiting) return;
            ShowError("全文检索暂不可用，已改用文件名搜索 · " + e.Message);
        }
        finally { if (activeSearch == search) activeSearch = null; }
        var status = Filter.SelectedIndex > 0 ? Filter.SelectedItem as string : null;
        var matches = query.Length == 0 && status == null && !labelFilter.Active ? recordings : Array.FindAll(recordings,
            f => (status == null || f.Status == status) && labelFilter.Matches(f) &&
                (hits?.ContainsKey(f.MediaId) ?? f.Name.Contains(query, StringComparison.OrdinalIgnoreCase)));
        var sorted = SortOrder.SelectedIndex switch
        {
            1 => matches.Reverse().ToArray(),
            2 => matches.OrderByDescending(f => f.Length).ToArray(),
            3 => matches.OrderByDescending(f => f.Bytes).ToArray(),
            _ => matches
        };
        if (sorted.Any(f => f.Pinned)) sorted = sorted.OrderByDescending(f => f.Pinned).ToArray();
        visibleFiles = sorted;
        SetSearchLayout(hits != null, current.Settings.Appearance.LibraryTiles);
        SearchResults.ItemsSource = hits == null ? null : sorted.Select(f => new SearchRow(f, hits[f.MediaId])).ToArray();
        Tiles.ItemsSource = Files.ItemsSource = hits == null ? sorted : null;
        bool en = current.Settings.English;
        FileCount.Text = directoryFailed ? "—" : en ? $"{matches.Length:N0} recordings" : $"共 {matches.Length:N0} 条";
        TotalTime.Text = directoryFailed ? "—" : RecordingFile.FormatDuration(TimeSpan.FromTicks(matches.Sum(f => f.Playable ? f.Length!.Value.Ticks : 0)));
        TotalSize.Text = directoryFailed ? "—" : RecordingFile.FormatSize(matches.Sum(f => f.Missing ? 0 : f.Bytes));
        RefreshFilterChips();
        Motion.RollNumber(FileCount);
        Motion.RollNumber(TotalTime);
        Motion.RollNumber(TotalSize);
        if (activePage == Library) Motion.StaggerIn(current.Settings.Appearance.LibraryTiles ? Tiles : Files);
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = directoryFailed
            ? (en ? "Recording folder unavailable" : "无法打开录制目录")
            : recordings.Length == 0
                ? (en ? "No recordings yet" : "暂无录制")
                : (en ? "No matching recordings" : "没有符合条件的录制");
    }

    internal SourceSettings ActiveSources => current.Settings.Sources;
    internal void OpenSourcesShortcut() { if (!exiting && !captureBusy) EditSources(SourceButton, new RoutedEventArgs()); }
    internal void OpenDeviceCheck() { if (!exiting && !captureBusy) InspectDevices(TrialButton, new RoutedEventArgs()); }
    private void ToggleReminderMenu(object sender, RoutedEventArgs e)
    {
        if (!updating && sender is ToggleMenuFlyoutItem toggle) SetAutomatic(toggle.IsChecked);
    }

    private int toastVersion;
    internal async void ShowToast(string message)
    {
        int id = ++toastVersion;
        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        Motion.Toast(ToastBanner);
        await Task.Delay(2800);
        if (id == toastVersion && !exiting) ToastBanner.Visibility = Visibility.Collapsed;
    }

    private void TestMotion(object sender, RoutedEventArgs args)
    {
        Motion.Pop(PreviewMotion);
        ShowToast(current.Settings.English ? "Motion preview playing" : "已按当前速度与强度试播动效");
    }

    internal void ShowError(string message)
    {
        Footer.Visibility = Visibility.Visible;
        Footer.Text = message;
        ToolTipService.SetToolTip(Footer, message);
    }

    private async Task<bool> Configure(AppSettings settings)
    {
        try
        {
            await Task.Run(() => coordinator.ConfigureAsync(settings, AppSettings.DefaultPath));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError("设置未保存 · " + e.Message);
            updating = true;
            SettingsReminder.IsOn = ReminderMenuItem.IsChecked = current.Settings.AutoRecordEnabled;
            Devices.SelectedItem = Devices.Items.OfType<Device>().FirstOrDefault(d => d.Id == current.Settings.MicrophoneDeviceId);
            updating = false;
            return false;
        }
    }
    private void RefreshStartup()
    {
        updating = true;
        try
        {
            StartupToggle.IsOn = StartupRegistration.Enabled;
            StartupToggle.IsEnabled = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            StartupToggle.IsEnabled = false;
            ShowError("无法读取启动设置 · " + ex.Message);
        }
        finally { updating = false; }
    }

    private void StartupToggled(object sender, RoutedEventArgs args)
    {
        if (updating) return;
        try { StartupRegistration.Enabled = StartupToggle.IsOn; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            ShowError("无法更改启动设置 · " + ex.Message);
            RefreshStartup();
        }
    }

    internal async void SwitchInput(RecordingStatus call)
    {
        try
        {
            var available = await Task.Run(() =>
            {
                var result = new List<Device>();
                using var enumerator = new MMDeviceEnumerator();
                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                    using (device) result.Add(new(device.ID, device.FriendlyName));
                return result;
            });
            if (exiting || !current.Sessions.Any(s => s.Id == call.Id && s.State == RecordingState.Recording)) return;
            var list = new ListView { ItemsSource = available, MaxHeight = 260, SelectionMode = ListViewSelectionMode.Single };
            var dialog = new ContentDialog { Title = "切换本次录制的麦克风", Content = list, PrimaryButtonText = "验证并切换",
                IsPrimaryButtonEnabled = false, CloseButtonText = "取消" };
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem != null;
            if (available.Count == 0) { ShowError("没有可用输入设备"); return; }
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && list.SelectedItem is Device selected && !exiting)
                await Task.Run(() => coordinator.SwitchMicrophoneAsync(call, selected.Id!));
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or TimeoutException or
            UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        { ShowError("切换麦克风失败 · " + e.Message); }
    }

    private async void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Devices.SelectedItem is Device device && device.Id != current.Settings.MicrophoneDeviceId)
            await Configure(current.Settings with { MicrophoneDeviceId = device.Id });
    }
    private void UpdateRecentLabels(bool english)
    {
        RecentCount.Text = directoryFailed ? "—" : english ? recordings.Length.ToString("N0") : $"共 {recordings.Length:N0} 条";
        EmptyTip.Text = directoryFailed ? english ? "Recording folder unavailable" : "无法打开录制目录" : english ? "No recordings yet" : "暂无录制";
    }

    private bool settingLanguage;
    private void ApplyLanguage(bool english)
    {
        settingLanguage = true;
        LanguageChoice.SelectedIndex = english ? 1 : 0;
        settingLanguage = false;
        Root.Language = english ? "en-US" : "zh-CN";
        UpdatePrivacyLabel(english);
        UpdateRecentLabels(english);
        if (appliedShortcuts != null) ShortcutLabels(appliedShortcuts, english);
        RecentLabel.Text = english ? "Recent recordings" : "最近录制";
        ViewAllLabel.Text = english ? "View all" : "查看全部";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Recent, RecentLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AllRecordings, english ? "View all recordings" : "查看全部录音");
        ReminderMenuItem.Text = english ? "Ask to record when a call connects" : "接通时提醒录音";
        ManageSourcesMenuItem.Text = english ? "Manage call sources…" : "管理通话来源…";
        WindowModeMenuItem.Text = english ? "Window mode…" : "切换窗口模式…";
        PrivacyMenuItem.Text = english ? "Privacy mode" : "隐私模式";
        HomeItem.Content = english ? "Recorder" : "录音台";
        LibraryItem.Content = english ? "Library" : "录制库";
        AiItem.Content = english ? "Transcription" : "AI 转写";
        PluginsItem.Content = english ? "Plugins" : "插件";
        DiagnosticItem.Content = english ? "Call diagnostics" : "通话识别诊断";
        AppearanceItem.Content = english ? "Appearance" : "外观";
        SettingsItem.Content = english ? "Settings" : "设置";
        AboutItem.Content = english ? "About" : "关于";
        if (Nav.SelectedItem is NavigationViewItem item) PageTitle.Text = item.Content.ToString();
        GuideButton.Content = english ? "Setup guide" : "录制引导";
        TrialButton.Content = english ? "Check devices" : "检测设备";
        TrialHeading.Text = english ? "Device check and test recording" : "设备检测与试录";
        // Header actions & accessibility names
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PaletteButton, english ? "Command palette" : "命令面板");
        ToolTipService.SetToolTip(PaletteButton, english ? "Command palette (Ctrl+K)" : "命令面板 (Ctrl+K)");
        RestoreWindow.Content = english ? "Restore" : "还原";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RestoreWindow, english ? "Restore window" : "还原窗口");
        // Library search & filters
        Search.PlaceholderText = english ? "Search recordings, contacts, transcripts" : "搜索录制、联系人、逐字稿";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Search, english ? "Search recordings and content" : "搜索录制和内容");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Filter, english ? "Recording status filter" : "录制状态");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SortOrder, english ? "Sort recordings" : "录制排序");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LabelFilters, english ? "Combined filters" : "组合筛选");
        ToolTipService.SetToolTip(LabelFilters, english ? "Combined filters" : "组合筛选");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SwitchView, english ? "Switch library view" : "切换视图");
        // Plugins & About actions
        PluginHint.Text = english ? "Only install updates that pass signature and compatibility checks." : "只安装通过签名与兼容性验证的更新。";
        UpdatePlugins.Content = english ? "Update all plugins" : "更新全部插件";
        CheckUpdates.Content = english ? "Check for updates" : "检查更新";
        CheckRules.Content = english ? "Check rules" : "检查规则";
        ResetRules.Content = english ? "Reset bundled rules" : "回退随附规则";
        CopyEnvironment.Content = english ? "Copy environment info" : "复制环境信息";
        // Settings controls
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StartupToggle, english ? "Launch to tray at sign-in" : "开机自启动至托盘");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Offline, english ? "Full offline mode" : "完全离线模式");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Devices, english ? "Microphone" : "麦克风");
        Choose.Content = english ? "Choose folder" : "选择目录";
        EditProfile.Content = english ? "Recording options" : "录制设置";
        SourcesHeading.Text = english ? "Call sources & reminders" : "通话来源与提醒";
        SourcesCardTitle.Text = english ? "Monitored call and meeting apps" : "监听的通话与会议应用";
        SettingsReminderTitle.Text = english ? "Ask to record when a call connects" : "接通时提醒录音";
        SettingsReminderHint.Text = english ? "Turning this off stops any active recording" : "关闭提醒会停止当前录音";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StudioSources, english ? "Call sources and reminders" : "通话来源与提醒");
        SourceButton.Content = english ? "Manage sources" : "管理来源";
        var src = current.Settings.Sources;
        int activeSources = new[] { src.Weixin, src.QQ, src.TencentMeeting, src.Feishu, src.DingTalk, src.Discord, src.Teams }.Count(x => x);
        SourceInfo.Text = src.Labels.Length == 0
            ? (english ? "Monitoring off" : "监听已关闭")
            : (english ? $"{src.DisplayLabels(true)} · {src.Rules.Length} ignore rule(s)" : $"{src.Labels} · {src.Rules.Length} 条忽略规则");
        SourcesMenuSummary.Text = SourceInfo.Text;
        SourcesDot.Fill = DesktopWindow.Brush(activeSources == 0 ? "Subtle" : "Accent");
        StudioSourcesLabel.Text = activeSources == 0
            ? (english ? "Sources off" : "未开启来源")
            : (english ? $"{activeSources} source(s)" : $"监听 {activeSources} 个来源");
        ToolTipService.SetToolTip(StudioSources, SourceInfo.Text);
        PreviewConfirmation.Content = english ? "Preview" : "预览";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PreviewConfirmation, english ? "Preview recording confirmation" : "预览录制确认窗口");
        PreviewIsland.Content = english ? "Preview" : "预览";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PreviewIsland, english ? "Preview recording island" : "预览录制灵动岛");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SettingsReminder, english ? "Ask to record when a call connects" : "接通时提醒录音");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FindSentence, english ? "Find in transcript" : "在稿内查找");
        FindSentence.PlaceholderText = english ? "Find in transcript" : "在稿内查找";
        FollowPlayback.Content = english ? "Follow playback" : "跟随播放";
        ApplyExtendedLanguage(english);
    }

    private async void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (settingLanguage || LanguageChoice.SelectedIndex < 0) return;
        bool english = LanguageChoice.SelectedIndex == 1;
        LanguageChoice.IsEnabled = false;
        bool previous = current.Settings.English;
        ApplyLanguage(await Configure(current.Settings with { English = english }) ? english : previous);
        LanguageChoice.IsEnabled = true;
    }

    private async void ReopenGuide(object sender, RoutedEventArgs args) => await RecordingGuideAsync();

    private async Task RecordingGuideAsync()
    {
        if (exiting || shielded) return;
        if (captureBusy) { ShowError("请在录制结束后调整音源和目录。"); return; }
        var panel = new StackPanel { Spacing = 12, Width = 380 };
        bool en = current.Settings.English;
        var mic = new ComboBox { Header = "我的麦克风", ItemsSource = Devices.ItemsSource, SelectedItem = Devices.SelectedItem,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var folder = new TextBlock { Text = current.Settings.OutputDirectory, TextWrapping = TextWrapping.Wrap };
        var change = new Button { Content = "选择保存目录" };
        var consent = new CheckBox { Content = "通话接通后询问是否录制", IsChecked = current.Settings.AutoRecordEnabled };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "请先征得通话参与者同意。仅在你确认后录制通话应用的声音和麦克风，可能包含该应用的提示音。" };
        if (en)
        {
            mic.Header = "Microphone";
            var inputs = Devices.Items.OfType<Device>().Select(d => d.Id == null ? new Device(null, "Default input") : d).ToArray();
            mic.ItemsSource = inputs;
            mic.SelectedItem = inputs.FirstOrDefault(d => d.Id == current.Settings.MicrophoneDeviceId);
            change.Content = "Choose recording folder";
            consent.Content = "Ask before recording connected calls";
            message.Text = "Get everyone’s consent first. Recording starts only after confirmation and includes the call app’s audio, its alerts and your microphone.";
        }
        panel.Children.Add(message);
        panel.Children.Add(mic);
        panel.Children.Add(change);
        panel.Children.Add(folder);
        panel.Children.Add(consent);
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = en ? "Start the test manually in Check devices. Reopen this guide from Settings." : "试录需在设备检测页手动开始。可随时从设置重新打开引导。" });
        var dialog = new ContentDialog { Title = "准备录制", Content = panel, PrimaryButtonText = "保存并去试录",
            SecondaryButtonText = "仅保存", CloseButtonText = "跳过", DefaultButton = ContentDialogButton.Close };
        if (en)
        {
            dialog.Title = "Recording setup";
            dialog.PrimaryButtonText = "Save and test";
            dialog.SecondaryButtonText = "Save only";
            dialog.CloseButtonText = "Skip";
        }
        change.Click += async (_, _) =>
        {
            try { if (await PickRecordingFolderAsync() is { } path) folder.Text = path; }
            catch (Exception e) when (LibraryError(e)) { message.Text = "无法选择目录 · " + e.Message; }
        };
        var result = await ShowDialogAsync(dialog);
        if (exiting) return;
        if (result == ContentDialogResult.None)
        {
            if (!File.Exists(AppSettings.DefaultPath)) await Configure(current.Settings);
            return;
        }
        if (mic.SelectedItem is not Device device || !await Configure(current.Settings with { OutputDirectory = folder.Text,
            MicrophoneDeviceId = device.Id, AutoRecordEnabled = consent.IsChecked == true })) return;
        Devices.SelectedItem = Devices.Items.OfType<Device>().FirstOrDefault(d => d.Id == device.Id);
        if (result == ContentDialogResult.Primary && !exiting && !shielded) InspectDevices(GuideButton, new RoutedEventArgs());
    }

    private Task<string?> PickRecordingFolderAsync() => PickFolder(current.Settings.English ? "Select folder" : "选择录制目录");

    private async void ChooseDirectory(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickRecordingFolderAsync() is { } folder) await Configure(current.Settings with { OutputDirectory = folder });
        }
        catch (Exception ex) { ShowError("无法选择目录 · " + ex.Message); }
    }
    internal async void SetAutomatic(bool enabled)
    {
        if (shielded || exiting) return;
        await Configure(current.Settings with { AutoRecordEnabled = enabled });
    }
    private void Toggle(object sender, RoutedEventArgs e)
    {
        if (!updating) SetAutomatic(((ToggleSwitch)sender).IsOn);
    }
    private void Launch(ProcessStartInfo info)
    {
        if (shielded || exiting) return;
        try { Process.Start(info)?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { ShowError(e.Message); }
    }
    private void Play(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is RecordingFile file) OpenMedia(file);
    }
    private void ShowFile(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is RecordingFile file) Launch(new("explorer.exe", $"/select,\"{file.Path}\""));
    }
    internal void PlayRecent(RecordingFile file)
    {
        if (shielded || exiting || captureBusy) return;
        OpenFromTray(TrayTarget.Library);
        OpenMedia(file);
    }

    internal void OpenSources()
    {
        if (!exiting && !captureBusy) EditSources(SourceButton, new RoutedEventArgs());
    }

    private async void EditSources(object sender, RoutedEventArgs args)
    {
        var dialog = new SourcesDialog(current.Settings.Sources);
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && !exiting)
            await Configure(current.Settings with { Sources = dialog.Value });
    }

    private async void ConfigureRecording(object sender, RoutedEventArgs args)
    {
        var dialog = new RecordingDialog(current.Settings.Recording);
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && !exiting)
            await Configure(current.Settings with { Recording = dialog.Value });
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (shielded || exiting) return ContentDialogResult.None;
        int generation = privacyGeneration;
        dialog.XamlRoot = Root.XamlRoot;
        void UpdateTheme() => dialog.RequestedTheme = Root.RequestedTheme;
        UpdateTheme();
        Appearance.Changed += UpdateTheme;
        try
        {
            var result = await dialog.ShowAsync();
            return CanPresent(generation) ? result : ContentDialogResult.None;
        }
        finally { Appearance.Changed -= UpdateTheme; }
    }

    private void Diagnose(object sender, RoutedEventArgs e) => OpenDiagnostics();
    private void OpenDiagnostics()
    {
        if (shielded || exiting) return;
        if (diagnostics == null)
        {
            diagnostics = new(detector, plugins);
            diagnostics.Closed += (_, _) => diagnostics = null;
        }
        diagnostics.Activate();
    }
    internal void ToggleTrayPanel() => ShowPanel(false);

    private void ShowPanel(bool fromIsland)
    {
        if (shielded) { OpenFromTray(TrayTarget.Home); return; }
        if (exiting) return;
        if (panel == null)
        {
            panel = new TrayPanel(this);
            panel.UpdateFiles(recordings.Length, recordings.FirstOrDefault()?.Duration, directoryFailed);
            panel.Recent(recordings);
            panel.Refresh(current, idle);
        }
        panel.Toggle(fromIsland);
    }

    internal void ShowRecordingFolder()
    {
        if (shielded) return;
        if (NetworkPolicy.Offline && NetworkPolicy.IsNetworkPath(current.Settings.OutputDirectory))
        {
            ShowError("离线模式下无法打开网络目录");
            return;
        }
        Launch(new(current.Settings.OutputDirectory) { UseShellExecute = true });
    }

    internal async void ControlCall(RecordingStatus call)
    {
        if (exiting || !current.Sessions.Contains(call)) return;
        if (shielded && call.State is not (RecordingState.Recording or RecordingState.Paused)) return;
        if (call.State == RecordingState.AwaitingConfirmation) prompt?.Activate();
        else if (call.State is RecordingState.Recording or RecordingState.Paused) await Task.Run(() => coordinator.StopAsync(call.Id, call.Started));
        else if (call.State is RecordingState.Suppressed or RecordingState.Failed) await Task.Run(() => coordinator.RetryAsync(call.Id));
    }

    internal async void MarkCall(RecordingStatus call)
    {
        if (shielded || exiting || call.State != RecordingState.Recording) return;
        var elapsed = call.Elapsed;
        bool added = await coordinator.MarkAsync(call.Id, call.Started, elapsed);
        if (exiting || !current.Sessions.Contains(call)) return;
        var message = added ? island.English ? "Marked" : "已标记" : island.English ? "Try again" : "稍后再试";
        panel?.Feedback(call, added ? $"{message} {RecordingFile.FormatDuration(elapsed)}" : message);
        if (islandCall?.Id == call.Id && islandCall.Started == call.Started) island.Feedback(message);
    }

    internal void OpenFromTray(TrayTarget target)
    {
        if (exiting) return;
        if (!shielded) Nav.SelectedItem = target switch { TrayTarget.Library => LibraryItem, TrayTarget.Settings => SettingsItem, _ => HomeItem };
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        if (!shielded) ReloadList();
    }
    internal void PrepareExit()
    {
        exiting = true;
        reviewQuery?.Cancel();
        siyuanSync?.Cancel();
        cloudWrite?.Cancel();
        StopCaptions();
        reviewFlow?.Cancel();
        grouping?.Cancel();
        compressionTimer.Stop();
        compression?.Cancel();
        inactivity.Stop();
        clipExport?.Cancel();
        activeSearch?.Cancel();
        shortcuts.Dispose();
        var recovery = recoveryWindow?.Completion ?? Task.CompletedTask;
        recoveryWindow?.Close();
        activePlayer?.Shutdown();
        foreach (var cancellation in installationTokens.Values.ToArray()) cancellation.Cancel();
        var stopTrial = deviceWindow?.StopTrialAsync() ?? Task.CompletedTask;
        deviceWindow?.Close();
        batchUpdate?.Cancel();
        Transcription = Task.WhenAll(installationTasks.Values.Append(ai?.ShutdownAsync() ?? Task.CompletedTask).Append(captionWork).Append(libraryWork).Append(stopTrial).Append(StopHostUpdateAsync()).Append(bulkWork).Append(recovery));
        AppWindow.Hide();
        clock.Stop();
        Transcription = Task.WhenAll(Transcription, AwaitClipShutdownAsync(clipWork), vaultWork, compressionWork, StopWatchingAsync(), candidateWork);
        island.Dispose();
        panel?.Shutdown();
        prompt?.Dismiss();
        previewPrompt?.Dismiss();
        diagnostics?.Close();
    }
}
