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
using CallJot.Transcription;
using Windows.Storage.Pickers;

namespace CallJot;

public sealed partial class MainWindow : Window
{
    private sealed record Device(string? Id, string Name)
    {
        public override string ToString() => Name;
    }
    private readonly RecordingCoordinator coordinator;
    private readonly RecordingStore store;
    private RecorderSnapshot current;
    private readonly Dictionary<CallIdentity, CallView> views = [];
    private readonly RecordingIsland island = new();
    private readonly WeixinCallDetector detector;
    private IslandEditor? islandEditor;
    private TrayPanel? panel;
    private string idle = "等待通话";
    private RecordingStatus? islandCall;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private int listVersion;
    private RecordingFile[] recordings = [];
    private bool directoryFailed;
    private bool updating, exiting;
    private FrameworkElement? activePage;
    private readonly Motion pageMotion = new();
    private ThemeMode? displayedMode;
    private ConfirmationWindow? prompt;
    private ConfirmationWindow? previewPrompt;
    private CallDiagnostics? diagnostics;
    private TranscriptionWindow? transcript;
    private CancellationTokenSource? modelDownload;
    private Task downloadTask = Task.CompletedTask;
    internal Task Transcription => Task.WhenAll(downloadTask, transcript?.Completion ?? Task.CompletedTask);
    internal event Action? HiddenToTray;
    internal event Action<bool, bool, string>? TrayChanged;

    internal MainWindow(RecordingCoordinator coordinator, RecordingStore store, WeixinCallDetector detector)
    {
        this.detector = detector;
        this.coordinator = coordinator;
        this.store = store;
        current = coordinator.Snapshot;
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitle);
        DesktopWindow.Center(this, 1080, 780);
        Nav.SelectedItem = HomeItem;
        Motion.TraceBorder(AllRecordings, Outline);
        Motion.Press(AllRecordings);
        Player.VisibilityChanged += visible => DockSpace.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Studio.SizeChanged += (_, e) => SessionList.MaxHeight = Math.Clamp(e.NewSize.Height - 145, 150, 324);
        Player.Notify += ShowError;
        Root.AddHandler(UIElement.PreviewKeyDownEvent, (Microsoft.UI.Xaml.Input.KeyEventHandler)Player.HandleKey, false);
        activePage = Studio;
        Appearance.Changed += RefreshAppearance;
        Closed += (_, _) => Appearance.Changed -= RefreshAppearance;
        Look.Selected += ChooseAppearance;
        foreach (var (style, scene) in Appearance.Scenes)
        {
            var option = new RadioMenuFlyoutItem { Text = scene.Name, GroupName = "StudioStyle" };
            option.Click += (_, _) => ChooseAppearance(Appearance.Current with { Style = style });
            StyleMenu.Items.Add(option);
        }
        Root.AddHandler(UIElement.PointerMovedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)MoveReflection, true);
        RefreshAppearance();
        Recent.SizeChanged += (_, _) => RefreshEmptyArtwork();
        DesktopWindow.SetMinimumSize(this, 800, 640);
        AppWindow.Closing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            diagnostics?.Close();
            Player.Pause();
            AppWindow.Hide();
            HiddenToTray?.Invoke();
        };
        var queue = DispatcherQueue;
        coordinator.Changed += snapshot => queue.TryEnqueue(() => { if (!exiting) Render(snapshot); });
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
        island.MarkRequested += () => { if (islandCall != null) MarkCall(islandCall); };
        clock.Tick += (_, _) => UpdateTime();
    }

    internal async void Initialize(string? warning)
    {
        Render(current);
        ReloadList();
        if (warning != null) ShowError(warning);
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
    }

    private void Render(RecorderSnapshot snapshot)
    {
        bool reload = current.Settings.OutputDirectory != snapshot.Settings.OutputDirectory ||
            current.Sessions.Any(s => s.State == RecordingState.Stopping) || current.Result != snapshot.Result;
        current = snapshot;
        IslandDescription.Text = IslandEditor.Describe(snapshot.Settings.Island);
        UpdateModelStatus();
        updating = true;
        SettingsReminder.IsOn = Automatic.IsOn = snapshot.Settings.AutoRecordEnabled;
        updating = false;
        Folder.Text = snapshot.Settings.OutputDirectory;
        ToolTipService.SetToolTip(Folder, Folder.Text);
        var sessions = snapshot.Sessions;
        bool busy = sessions.Any(s => s.State is RecordingState.Starting or RecordingState.Recording or RecordingState.Stopping);
        Devices.IsEnabled = Choose.IsEnabled = PreviewIsland.IsEnabled = !busy;
        Player.SetCaptureActive(busy);
        idle = snapshot.Phase switch
        {
            CallPhase.WeixinUnavailable => "未检测到微信",
            CallPhase.DetectionUnavailable => "请恢复微信通话窗口",
            CallPhase.Pending => "等待接通",
            _ => "等待通话"
        };
        if (busy) Footer.Visibility = Visibility.Collapsed;
        else if (reload && snapshot.Result != null) ShowError(snapshot.Result);
        string summary = sessions.Length switch { 0 => idle, 1 => CallView.Label(sessions[0]), _ => $"{sessions.Length} 个微信通话" };
        bool recording = sessions.Any(s => s.State == RecordingState.Recording);
        TrayChanged?.Invoke(snapshot.Settings.AutoRecordEnabled, recording, summary);
        panel?.Refresh(snapshot, idle);
        GoToCall.Content = $"{summary} · 返回录音台";
        UpdateShortcut();
        Calls.Children.Clear();
        views.Clear();
        if (sessions.Length == 0) AddCall(null, idle);
        foreach (var s in sessions) AddCall(s, idle);
        if (busy) clock.Start(); else clock.Stop();
        UpdateTime();
        if (reload) ReloadList();
        var pending = Array.Find(sessions, s => s.State == RecordingState.AwaitingConfirmation);
        PreviewConfirmation.IsEnabled = !busy && pending == null;
        if (!PreviewConfirmation.IsEnabled) previewPrompt?.Dismiss();
        if (prompt?.Request == pending?.Request) return;
        prompt?.Dismiss(immediately: pending != null);
        prompt = null;
        if (pending == null) return;
        prompt = new(pending, sessions.Length > 1, async accepted => await Task.Run(() => coordinator.AnswerAsync(pending.Id, pending.Request, accepted)));
        prompt.Activate();
    }

    private void AddCall(RecordingStatus? s, string idle)
    {
        var view = new CallView();
        view.Bind(s, current.Sessions.Length > 1, coordinator, idle);
        Calls.Children.Add(view);
        if (s != null) views.Add(s.Id, view);
    }

    private void UpdateTime()
    {
        RecordingStatus? visible = null;
        int count = 0;
        string elapsed = "00:00:00";
        foreach (var s in current.Sessions)
        {
            if (s.State is not (RecordingState.Starting or RecordingState.Recording or RecordingState.Stopping)) continue;
            var time = views[s.Id].Tick(s);
            panel?.Tick(s.Id, time);
            if (s.State == RecordingState.Recording) count++;
            if (visible == null || (visible.State != RecordingState.Recording && s.State == RecordingState.Recording))
            {
                visible = s;
                elapsed = time;
            }
        }
        islandCall = count == 1 ? visible : null;
        island.Update(visible == null ? null : count > 1 ? $"{count} 路录音" : CallView.Label(visible), elapsed, islandCall != null);
    }

    private async void ReloadList()
    {
        int version = ++listVersion;
        var snapshot = current;
        try
        {
            var files = await Task.Run(() => store.List(snapshot.Settings.OutputDirectory,
                snapshot.Sessions.Where(s => s.State is RecordingState.Recording or RecordingState.Stopping or RecordingState.Starting).Select(s => s.Path).OfType<string>()));
            if (version != listVersion || exiting) return;
            SetRecordings(files, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (version != listVersion || exiting) return;
            SetRecordings([], true);
            ShowError("无法打开录音目录 · " + e.Message);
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
        StyleLabel.Text = Appearance.CurrentScene.Name;
        ((RadioMenuFlyoutItem)StyleMenu.Items[(int)settings.Style]).IsChecked = true;
        Appearance.ShowArtwork(AiArtwork, Appearance.CurrentScene);
        foreach (CallView call in Calls.Children) call.ApplyStyle();
        RefreshEmptyArtwork();
        bool tiles = settings.LibraryTiles;
        ListPanel.Visibility = tiles ? Visibility.Collapsed : Visibility.Visible;
        Tiles.Visibility = tiles ? Visibility.Visible : Visibility.Collapsed;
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
        int second = settings.Style switch
        {
            VisualStyle.Classic => settings.Accent is AccentTone.Ocean or AccentTone.Cyan or AccentTone.Jade ? 0x9D76F5 : 0x28BBD2,
            VisualStyle.Minimal => hue,
            _ => Appearance.Dark ? Appearance.CurrentScene.Shadow : Appearance.CurrentScene.Highlight
        };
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
        bool compact = Appearance.Current.Style == VisualStyle.Minimal;
        EmptyArt.Visibility = !compact && Recent.ActualHeight >= 144 ? Visibility.Visible : Visibility.Collapsed;
        LibraryArt.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SwitchLibraryView(object sender, RoutedEventArgs args) =>
        ChooseAppearance(Appearance.Current with { LibraryTiles = !Appearance.Current.LibraryTiles });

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
    }

    private void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (PageTitle == null || args.SelectedItem is not NavigationViewItem item) return;
        PageTitle.Text = item.Content.ToString();
        Reminder.Visibility = item == HomeItem ? Visibility.Visible : Visibility.Collapsed;
        FrameworkElement next = item == HomeItem ? Studio : item == LibraryItem ? Library :
            item == AiItem ? AiPage : item == AppearanceItem ? LookPage : Preferences;
        if (activePage != null && activePage != next)
        {
            pageMotion.Navigate(activePage, next);
            Motion.Reveal(PageTitle, offset: 6);
        }
        activePage = next;
        UpdateShortcut();
        if (item == SettingsItem) RefreshStartup();
        if (item == LibraryItem)
        {
            Motion.RevealStats(Stats);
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

    private void PreviewRecordingPrompt(object sender, RoutedEventArgs args)
    {
        if (previewPrompt == null)
        {
            previewPrompt = new ConfirmationWindow();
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
    private void FilterSelected(object sender, SelectionChangedEventArgs e) => FilterFiles();

    private void SetRecordings(RecordingFile[] files, bool failed)
    {
        directoryFailed = failed;
        recordings = files;
        RecentCount.Text = failed ? "—" : $"共 {files.Length:N0} 条";
        panel?.UpdateFiles(files.Length, files.FirstOrDefault()?.Duration, failed);
        AiRecent.ItemsSource = Recent.ItemsSource = files.Length <= 3 ? files : files[..3];
        NoRecent.Visibility = files.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTip.Text = failed ? "无法打开录音目录" : "暂无录音";
        FilterFiles();
    }

    private void FilterFiles()
    {
        if (Tiles == null) return;
        string query = Search.Text.Trim();
        var status = Filter.SelectedIndex > 0 ? Filter.SelectedItem as string : null;
        var matches = query.Length == 0 && status == null ? recordings : Array.FindAll(recordings,
            f => (status == null || f.Status == status) && f.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        Tiles.ItemsSource = Files.ItemsSource = SortOrder.SelectedIndex switch
        {
            1 => matches.Reverse().ToArray(),
            2 => matches.OrderByDescending(f => f.Length).ToArray(),
            3 => matches.OrderByDescending(f => f.Bytes).ToArray(),
            _ => matches
        };
        FileCount.Text = directoryFailed ? "—" : $"{matches.Length:N0} 条";
        TotalTime.Text = directoryFailed ? "—" : RecordingFile.FormatDuration(TimeSpan.FromTicks(matches.Sum(f => f.Length?.Ticks ?? 0)));
        TotalSize.Text = directoryFailed ? "—" : RecordingFile.FormatSize(matches.Sum(f => f.Bytes));
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = directoryFailed ? "无法打开录音目录" : recordings.Length == 0 ? "还没有录音" : "没有符合条件的录音";
    }

    internal void ShowError(string message)
    {
        Footer.Visibility = Visibility.Visible;
        Footer.Text = message;
        ToolTipService.SetToolTip(Footer, message);
    }

    private async Task Configure(AppSettings settings)
    {
        try
        {
            await Task.Run(() => coordinator.ConfigureAsync(settings));
            settings.Save(AppSettings.DefaultPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError("设置未保存 · " + e.Message);
            updating = true;
            SettingsReminder.IsOn = Automatic.IsOn = current.Settings.AutoRecordEnabled;
            Devices.SelectedItem = Devices.Items.OfType<Device>().FirstOrDefault(d => d.Id == current.Settings.MicrophoneDeviceId);
            updating = false;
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

    private async void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Devices.SelectedItem is Device device && device.Id != current.Settings.MicrophoneDeviceId)
            await Configure(current.Settings with { MicrophoneDeviceId = device.Id });
    }
    private async void ChooseDirectory(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is { } folder) await Configure(current.Settings with { OutputDirectory = folder.Path });
        }
        catch (Exception ex) { ShowError("无法选择目录 · " + ex.Message); }
    }
    internal async void SetAutomatic(bool enabled) => await Configure(current.Settings with { AutoRecordEnabled = enabled });
    private void Toggle(object sender, RoutedEventArgs e)
    {
        if (!updating) SetAutomatic(((ToggleSwitch)sender).IsOn);
    }
    private void Launch(ProcessStartInfo info)
    {
        try { Process.Start(info)?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { ShowError(e.Message); }
    }
    private void Play(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is RecordingFile file) Player.Open(file);
    }
    private void ShowFile(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is RecordingFile file) Launch(new("explorer.exe", $"/select,\"{file.Path}\""));
    }
    private void UpdateModelStatus()
    {
        var ai = current.Settings.Ai;
        bool missing = WhisperModel.Find() == null;
        DownloadModel.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        ModelName.Text = ai.Mode == ModelMode.Local ? "本地 Whisper" : ai.Model;
        AiHint.Text = PrivacyHint.Text = ai.Mode switch
        {
            ModelMode.Audio => "远程转写，上传录音",
            _ when missing => "本地模型未安装 · 141 MiB",
            ModelMode.Chat => "本地转写，仅上传文字",
            _ => "本地转写，不上传"
        };
    }

    private async void DownloadModelClick(object sender, RoutedEventArgs args) => await EnsureModelAsync();

    private async Task<bool> EnsureModelAsync()
    {
        if (WhisperModel.Find() != null) return true;
        if (modelDownload != null) return false;
        var choice = await ShowDialogAsync(new ContentDialog
        {
            Title = "下载本地转写模型？",
            Content = "Whisper Base · 约 141 MiB，来自 Hugging Face。录音和回听无需下载，也可在 AI 设置中配置远程语音转写。",
            PrimaryButtonText = "下载模型", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        });
        if (choice != ContentDialogResult.Primary || exiting) return false;
        using var cancel = modelDownload = new CancellationTokenSource();
        var status = new TextBlock { Text = "正在连接…" };
        var dialog = new ContentDialog { Title = "下载 Whisper Base", Content = status, CloseButtonText = "取消" };
        var progress = new Progress<long>(bytes => status.Text = $"已下载 {bytes / 1048576d:F1} MiB");
        var visible = ShowDialogAsync(dialog);
        dialog.Closing += (_, _) => cancel.Cancel();
        downloadTask = FetchModelAsync(progress, cancel.Token);
        await downloadTask;
        dialog.Hide();
        await visible;
        modelDownload = null;
        if (exiting) return false;
        UpdateModelStatus();
        return WhisperModel.Find() != null;
    }

    private async Task FetchModelAsync(IProgress<long> progress, CancellationToken token)
    {
        try { await WhisperModel.DownloadAsync(progress, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!exiting) ShowError("模型下载失败 · " + ex.Message);
        }
    }

    private async void ConfigureModel(object sender, RoutedEventArgs e)
    {
        var dialog = new ModelDialog(current.Settings.Ai);
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting) return;
        var settings = current.Settings with { Ai = dialog.Value };
        try
        {
            settings.Save(AppSettings.DefaultPath);
            await coordinator.ConfigureAsync(settings);
            ShowError("AI 设置已保存");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError("AI 设置未保存 · " + ex.Message);
        }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = Root.XamlRoot;
        void UpdateTheme() => dialog.RequestedTheme = Root.RequestedTheme;
        UpdateTheme();
        Appearance.Changed += UpdateTheme;
        try { return await dialog.ShowAsync(); }
        finally { Appearance.Changed -= UpdateTheme; }
    }

    private async void Transcribe(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not RecordingFile file) return;
        if (transcript is { ClosedByUser: true, Completion.IsCompleted: false })
        {
            ShowError("正在取消上一次转写，请稍后再试。");
            return;
        }
        var ai = current.Settings.Ai;
        if (transcript is { ClosedByUser: false } previous && (previous.SourcePath != file.Path || previous.Settings != ai))
        {
            if (!previous.Completion.IsCompleted)
            {
                ShowError("请先完成或取消当前转写");
                previous.Activate();
                return;
            }
            previous.Close();
        }
        if (transcript == null || transcript.ClosedByUser)
        {
            if (ai.Mode != ModelMode.Audio && !await EnsureModelAsync()) return;
            if (ai.Mode != ModelMode.Local)
            {
                Uri endpoint;
                try { endpoint = ai.Endpoint(); }
                catch (ArgumentException ex) { ShowError(ex.Message); return; }
                bool audio = ai.Mode == ModelMode.Audio;
                var confirm = new ContentDialog
                {
                    Title = audio ? "上传完整录音进行转写？" : "仅上传文字供 AI 整理？",
                    Content = $"{file.Name}\n\n{ai.Model}\n{endpoint.AbsoluteUri}\n\n请确认服务可信且已获分享授权。",
                    PrimaryButtonText = audio ? "上传录音" : "上传文字",
                    SecondaryButtonText = "仅本地转写",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                var decision = await ShowDialogAsync(confirm);
                if (exiting || decision == ContentDialogResult.None) return;
                if (decision == ContentDialogResult.Secondary)
                {
                    if (!await EnsureModelAsync()) return;
                    ai = new();
                }
            }
            transcript = new(file, ai);
        }
        transcript.Activate();
    }
    private void Diagnose(object sender, RoutedEventArgs e) => OpenDiagnostics();
    private void OpenDiagnostics()
    {
        if (diagnostics == null)
        {
            diagnostics = new(detector);
            diagnostics.Closed += (_, _) => diagnostics = null;
        }
        diagnostics.Activate();
    }
    internal void ToggleTrayPanel() => ShowPanel(false);

    private void ShowPanel(bool fromIsland)
    {
        if (exiting) return;
        if (panel == null)
        {
            panel = new TrayPanel(this);
            panel.UpdateFiles(recordings.Length, recordings.FirstOrDefault()?.Duration, directoryFailed);
            panel.Refresh(current, idle);
        }
        panel.Toggle(fromIsland);
    }

    internal void ShowRecordingFolder() => Launch(new(current.Settings.OutputDirectory) { UseShellExecute = true });

    internal async void ControlCall(RecordingStatus call)
    {
        if (exiting || !current.Sessions.Contains(call)) return;
        if (call.State == RecordingState.AwaitingConfirmation) prompt?.Activate();
        else if (call.State == RecordingState.Recording) await Task.Run(() => coordinator.StopAsync(call.Id, call.Started));
        else if (call.State is RecordingState.Suppressed or RecordingState.Failed) await Task.Run(() => coordinator.RetryAsync(call.Id));
    }

    internal async void MarkCall(RecordingStatus call)
    {
        if (exiting || call.State != RecordingState.Recording) return;
        var elapsed = Stopwatch.GetElapsedTime(call.Started);
        bool added = await coordinator.MarkAsync(call.Id, call.Started, elapsed);
        if (exiting || !current.Sessions.Contains(call)) return;
        var message = added ? $"已标记 {RecordingFile.FormatDuration(elapsed)}" : "请稍后再试";
        panel?.Feedback(call, message);
        if (islandCall?.Started == call.Started) island.Feedback(added ? "已标记" : "稍后再试");
    }

    internal void OpenFromTray(TrayTarget target)
    {
        if (exiting) return;
        Nav.SelectedItem = target switch { TrayTarget.Library => LibraryItem, TrayTarget.Settings => SettingsItem, _ => HomeItem };
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        ReloadList();
    }
    internal void PrepareExit()
    {
        exiting = true;
        modelDownload?.Cancel();
        Player.Shutdown();
        AppWindow.Hide();
        clock.Stop();
        island.Dispose();
        panel?.Shutdown();
        prompt?.Dismiss();
        previewPrompt?.Dismiss();
        diagnostics?.Close();
        if (transcript is { ClosedByUser: false }) transcript.Close();
    }
}
