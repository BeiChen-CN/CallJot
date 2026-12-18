using CallJot.Plugins;
using CallJot.Shell;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using System.Runtime.InteropServices;

namespace CallJot;

public sealed partial class MainWindow
{
    private PluginCatalog plugins;
    private async void ChangePluginChannel(object sender, RoutedEventArgs args)
    {
        if (captureBusy || batchUpdate != null || installationTokens.Count != 0 || exiting) return;
        bool preview = !plugins.Preview;
        if (!await ConfirmLibrary(preview ? "切换到插件测试通道？" : "返回插件稳定通道？",
            "将停止当前播放器、字幕与转写，切换到独立的插件和 AI 配置。录制库仍共用，主程序只接收正式版更新。", "确认切换") ||
            captureBusy || batchUpdate != null || installationTokens.Count != 0 || exiting) return;
        PluginChannel.IsEnabled = PluginRows.IsHitTestVisible = UpdatePlugins.IsEnabled = false;
        try
        {
            var next = new PluginCatalog(preview: preview);
            StopCaptions();
            diagnostics?.Close();
            foreach (var id in Enum.GetValues<ExtensionId>()) await ReleasePlugin(id);
            if (exiting || !await Configure(current.Settings with { PreviewPlugins = preview })) return;
            plugins = next;
            PluginHint.Text = preview ? "测试通道 · 仅接受签名测试插件" : "稳定通道 · 已恢复原有插件";
            UpdateModelStatus();
        }
        catch (Exception error) when (LibraryError(error)) { ShowError("通道切换失败 · " + error.Message); }
        finally
        {
            if (!exiting)
            {
                PluginRows.IsHitTestVisible = true;
                foreach (var refresh in pluginControls.Values) refresh();
                RefreshBatchButton();
            }
        }
    }
    private IPlayerPlugin? activePlayer;
    private IAiPlugin? ai;
    private bool captureBusy;
    private void ShowPlugins(object sender, RoutedEventArgs args) => Nav.SelectedItem = PluginsItem;
    private readonly Dictionary<ExtensionId, CancellationTokenSource> installationTokens = [];
    private readonly Dictionary<ExtensionId, Task> installationTasks = [];
    private readonly List<Action> networkControls = [];
    private readonly Dictionary<ExtensionId, Action> pluginControls = [];
    private readonly List<Control> pluginButtons = [];
    private CancellationTokenSource? batchUpdate;
    private Task bulkWork = Task.CompletedTask;

    private void RefreshBatchButton()
    {
        bool ready = installationTokens.Count == 0 && batchUpdate == null;
        PluginChannel.IsEnabled = ready && !captureBusy;
        PluginChannel.Content = plugins.Preview ? "测试通道" : "稳定通道";
        var pending = plugins.LegacyPending();
        UpdatePlugins.Content = batchUpdate != null ? "取消" : pending.Count > 0 ? "更新及补齐插件" : "更新全部插件";
        UpdatePlugins.IsEnabled = batchUpdate != null || (ready && !Settings.NetworkPolicy.Offline &&
            (pending.Count > 0 || Enum.GetValues<ExtensionId>().Any(plugins.Installed)));
        if (!ready) return;
        if (pending.Count > 0 && !PluginHint.Text.Contains('·')) PluginHint.Text = $"旧版有 {pending.Count} 个插件需要重新安装。";
        if (pending.Count == 0)
        {
            if (PluginHint.Text.StartsWith("旧版有", StringComparison.Ordinal)) PluginHint.Text = "已补齐所有插件";
            if (Footer.Text.StartsWith("检测到旧插件", StringComparison.Ordinal)) Footer.Visibility = Visibility.Collapsed;
        }
    }

    private async Task ReleasePlugin(ExtensionId id)
    {
        if (id == ExtensionId.StatusAdapter) diagnostics?.Close();
        if (id is ExtensionId.Notion or ExtensionId.FeishuNotes) cloudWrite?.Cancel();
        if (id == ExtensionId.AI && ai != null)
        {
            StopCaptions();
            await Task.WhenAll(captionWork, ai.ShutdownAsync());
            AiHost.Children.Clear();
            ai = null;
        }
        else if (activePlayer != null && plugins.IsActive(id, activePlayer)) DetachPlayer();
        plugins.Forget(id);
    }

    private async void UpdateAllPlugins(object sender, RoutedEventArgs args)
    {
        if (batchUpdate != null) { batchUpdate.Cancel(); return; }
        if (Settings.NetworkPolicy.Offline || installationTokens.Count != 0 || exiting) return;
        bulkWork = RunPluginBatch();
        await bulkWork;
    }

    internal static ExtensionId[] SetupChoices(string? flags)
    {
        if (flags is not { Length: 3 } || flags.Any(c => c is not ('0' or '1'))) return [];
        ExtensionId[] ids = [ExtensionId.AudioPlayer, ExtensionId.VideoPlayer, ExtensionId.AI];
        return ids.Where((_, i) => flags[i] == '1').ToArray();
    }

    internal async void OfferSetupPlugins()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(HostInstallation.UninstallKey, true);
            if (key?.GetValue("RequestedPlugins") is not string flags ||
                !HostInstallation.SameFolder(AppContext.BaseDirectory, key.GetValue("InstallLocation") as string)) return;
            var requested = SetupChoices(flags).Where(id => !plugins.Installed(id)).ToArray();
            if (requested.Length == 0) { key.DeleteValue("RequestedPlugins", false); return; }
            if (exiting || captureBusy || !AppWindow.IsVisible) return;
            bool offline = Settings.NetworkPolicy.Offline;
            var choice = await ShowDialogAsync(new ContentDialog
            {
                Title = offline ? "离线安装插件" : "安装所选插件？",
                Content = string.Join("、", requested.Select(PluginCatalog.Name)) + (offline
                    ? "\n当前处于完全离线模式。可在插件页选择本机 ZIP 文件。"
                    : "\n从 GitHub 下载并验证，不下载语音模型。"),
                PrimaryButtonText = offline ? "打开插件页" : "下载安装", CloseButtonText = "跳过"
            });
            if (exiting) return;
            key.DeleteValue("RequestedPlugins", false);
            if (choice != ContentDialogResult.Primary) return;
            Nav.SelectedItem = PluginsItem;
            RefreshPlugins();
            if (offline || Settings.NetworkPolicy.Offline || batchUpdate != null || installationTokens.Count != 0) return;
            bulkWork = RunPluginBatch(requested);
            await bulkWork;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { ShowError("无法读取安装选项，请在插件页单独安装。"); }
    }

    private async Task RunPluginBatch(ExtensionId[]? requested = null)
    {
        using var cancel = batchUpdate = new();
        RefreshBatchButton();
        PluginRows.IsHitTestVisible = false;
        foreach (var button in pluginButtons) button.IsEnabled = false;
        var errors = new List<string>();
        int installed = 0;
        try
        {
            PluginHint.Text = "正在验证发布清单…";
            var release = await ReleaseFeed.LatestAsync(cancel.Token, plugins.Preview);
            var pending = plugins.LegacyPending();
            foreach (var id in requested ?? Enum.GetValues<ExtensionId>().Where(id => plugins.Installed(id) || pending.Contains(id)).ToArray())
            {
                cancel.Token.ThrowIfCancellationRequested();
                try
                {
                    var candidate = PluginCatalog.Compatible(release, id);
                    if (plugins.Installed(id))
                    {
                        ReleaseAsset? existing = null;
                        try { existing = await Task.Run(() => plugins.Inspect(id)); }
                        catch (InvalidDataException) { /* Unverifiable local copy must be replaced. */ }
                        if (existing?.PluginVersion >= candidate.PluginVersion) continue;
                    }
                    PluginHint.Text = "正在更新 · " + PluginCatalog.Name(id);
                    await plugins.DownloadAsync(id, new Progress<int>(), cancel.Token, release: release);
                    await ReleasePlugin(id);
                    installed++;
                    pluginControls[id]();
                }
                catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException)
                { errors.Add(PluginCatalog.Name(id) + " · " + e.Message); }
            }
            PluginHint.Text = errors.Count > 0 ? string.Join("\n", errors) + "\n可单独重试失败的插件。" :
                requested != null ? $"已安装 {installed} 个插件" : installed > 0 ? $"已更新 {installed} 个插件" : "已安装的插件均为最新版";
            if (activePage == AiPage) LoadAi();
        }
        catch (OperationCanceledException) { PluginHint.Text = "已取消 · 已完成的插件仍可用"; }
        catch (Exception e) { PluginHint.Text = "更新失败 · " + e.Message; }
        finally
        {
            batchUpdate = null;
            PluginRows.IsHitTestVisible = true;
            foreach (var button in pluginButtons) button.IsEnabled = true;
            foreach (var refresh in pluginControls.Values) refresh();
            RefreshBatchButton();
            UpdateModelStatus();
        }
    }

    private void RefreshAbout()
    {
        var installed = Enum.GetValues<ExtensionId>().Where(plugins.Installed).Select(PluginCatalog.Name).ToArray();
        VersionLabel.Text = $"v{Updates.Current}  ·  {HostInstallation.Detect().Label}  ·  {RuntimeInformation.ProcessArchitecture}";
        SystemInfo.Text = $"Windows {Environment.OSVersion.Version}\n{RuntimeInformation.FrameworkDescription}";
        ComponentInfo.Text = $"已安装 {installed.Length} / {Enum.GetValues<ExtensionId>().Length} 个插件\n" +
            (installed.Length == 0 ? "仅使用主程序" : string.Join("、", installed));
        Motion.Reveal(VersionLabel, 90, 5);
    }

    private void CopySystemInfo(object sender, RoutedEventArgs args)
    {
        var data = new DataPackage();
        data.SetText($"CallJot {VersionLabel.Text}\n{SystemInfo.Text}\n{ComponentInfo.Text}");
        try { Clipboard.SetContent(data); Motion.CopySuccess(CopyEnvironment); }
        catch (COMException) { ShowError("剪贴板正忙，请稍后再试"); }
    }

    private void RefreshPlugins()
    {
        if (PluginRows.Children.Count != 0) return;
        networkControls.Add(RefreshBatchButton);
        RefreshBatchButton();
        foreach (var id in Enum.GetValues<ExtensionId>())
        {
            bool installed = plugins.Installed(id);
            var name = PluginCatalog.Name(id);
            var (glyph, hint) = id switch
            {
                ExtensionId.AudioPlayer => ("\uE8D6", "波形回听、倍速、书签与区间循环"),
                ExtensionId.VideoPlayer => ("\uE714", "回放视频、定位片段与书签"),
                ExtensionId.StatusAdapter => ("\uE9D9", "诊断页显示脱敏通话状态，不读取联系人或录音"),
                ExtensionId.TextCleanup => ("\uE8A5", "逐字稿中手动整理多余空格，核对后另存版本"),
                ExtensionId.Notion or ExtensionId.FeishuNotes => ("\uE70B", "手动预览、确认后追加到指定文档，令牌只用于本次操作"),
                _ => ("\uE8D2", "多模型本地识别、远程转写与通话整理")
            };
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new Border { Background = DesktopWindow.Brush("Mint"), CornerRadius = new(14), Width = 50, Height = 50,
                Child = new FontIcon { Glyph = glyph, FontSize = 22, Foreground = DesktopWindow.Brush("Accent") } });
            var info = new StackPanel { Spacing = 4 };
            info.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 16 });
            info.Children.Add(new TextBlock { Text = hint, Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap });
            var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            var progress = new ProgressBar { Maximum = 100, Foreground = DesktopWindow.Brush("Accent"), Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(progress, name + "下载进度");
            info.Children.Add(status);
            info.Children.Add(progress);
            Grid.SetColumn(info, 1);
            row.Children.Add(info);
            var main = new Button { MinWidth = 104 };
            var local = new Button { Content = "离线安装", Style = (Style)Application.Current.Resources["QuietButton"] };
            AutomationProperties.SetName(local, "离线安装" + name);
            ToolTipService.SetToolTip(local, PluginCatalog.Package(id));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(buttons, 2);
            var enabled = new ToggleSwitch { MinWidth = 0, OffContent = "", OnContent = "" };
            AutomationProperties.SetName(enabled, "启用" + name);
            buttons.Children.Add(enabled);
            pluginButtons.AddRange(new Control[] { enabled, main, local });
            bool syncing = false;
            buttons.Children.Add(local);
            buttons.Children.Add(main);
            row.Children.Add(buttons);
            void State(string? message = null, bool error = false)
            {
                installed = plugins.Installed(id);
                syncing = true;
                enabled.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
                enabled.IsOn = plugins.Enabled(id);
                syncing = false;
                if (message == null && installed)
                {
                    try { message = $"{(enabled.IsOn ? "已启用" : "已禁用")} · v{plugins.Inspect(id).PluginVersion}"; }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    { message = "需要更新 · " + ex.Message; error = true; }
                }
                status.Text = message ?? "未安装";
                status.Foreground = DesktopWindow.Brush(error ? "Danger" : installed ? "Accent" : "Subtle");
                main.Content = installed ? "卸载" : "下载安装";
                main.IsEnabled = installed || !Settings.NetworkPolicy.Offline;
                main.Style = (Style)Application.Current.Resources[installed ? "DefaultButtonStyle" : "AccentButtonStyle"];
                AutomationProperties.SetName(main, (installed ? "卸载" : "下载安装") + name);
                local.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
                progress.Visibility = Visibility.Collapsed;
                UpdateModelStatus();
            }
            enabled.Toggled += async (_, _) =>
            {
                if (syncing || exiting || batchUpdate != null) return;
                try
                {
                    plugins.SetEnabled(id, enabled.IsOn);
                    if (!enabled.IsOn) await ReleasePlugin(id);
                    State();
                }
                catch (Exception e) { State("切换失败 · " + e.Message, true); }
            };
            State();
            pluginControls[id] = () => State();
            networkControls.Add(() => { if (!installationTokens.ContainsKey(id)) State(); });
            async Task Change(bool offline, CancellationTokenSource cancellation)
            {
                string? message = null;
                bool error = false;
                bool remove = installed;
                try
                {
                    main.IsEnabled = !offline && !remove;
                    local.Visibility = Visibility.Collapsed;
                    if (remove)
                    {
                        if (await ShowDialogAsync(new ContentDialog { Title = $"卸载{name}？", Content = "保留录制文件、书签和设置。",
                            PrimaryButtonText = "卸载", CloseButtonText = "取消" }) != ContentDialogResult.Primary || exiting) return;
                        plugins.Remove(id);
                        await ReleasePlugin(id);
                    }
                    else if (offline)
                    {
                        string path = Path.Combine(AppContext.BaseDirectory, PluginCatalog.Package(id));
                        if (plugins.Preview || !File.Exists(path))
                        {
                            var picker = new FileOpenPicker();
                            picker.FileTypeFilter.Add(".zip");
                            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                            int generation = privacyGeneration;
                            var file = await picker.PickSingleFileAsync().AsTask(cancellation.Token);
                            if (file == null || !CanPresent(generation)) return;
                            path = file.Path;
                        }
                        await Task.Run(() => plugins.Install(id, path), cancellation.Token);
                    }
                    else
                    {
                        main.Content = "取消";
                        AutomationProperties.SetName(main, "取消下载" + name);
                        status.Text = "正在连接 GitHub…";
                        status.Foreground = DesktopWindow.Brush("Subtle");
                        progress.IsIndeterminate = true;
                        progress.Visibility = Visibility.Visible;
                        var reporter = new Progress<int>(percent =>
                        {
                            if (exiting || installationTokens.GetValueOrDefault(id) != cancellation) return;
                            progress.IsIndeterminate = false;
                            progress.Value = percent;
                            status.Text = percent < 100 ? $"正在下载 · {percent}%" : "正在安装…";
                        });
                        await plugins.DownloadAsync(id, reporter, cancellation.Token);
                    }
                    if (!exiting && activePage == AiPage && id == ExtensionId.AI && !remove) LoadAi();
                }
                catch (OperationCanceledException) { message = cancellation.IsCancellationRequested ? "已取消" : "下载超时，请重试或离线安装。"; }
                catch (HttpRequestException) { message = "无法连接 GitHub，请重试或离线安装。"; error = true; }
                catch (Exception ex) { message = ex.Message; error = true; }
                finally
                {
                    installationTokens.Remove(id);
                    cancellation.Dispose();
                    if (!exiting)
                    {
                        State(message, error);
                        RefreshBatchButton();
                        if (activePage == AboutPage) RefreshAbout();
                    }
                }
            }
            void Begin(bool offline)
            {
                if (batchUpdate != null) return;
                if (installationTokens.TryGetValue(id, out var running))
                {
                    main.IsEnabled = false;
                    running.Cancel();
                    return;
                }
                var cancel = installationTokens[id] = new();
                RefreshBatchButton();
                installationTasks[id] = Change(offline, cancel);
            }
            main.Click += (_, _) => Begin(false);
            local.Click += (_, _) => Begin(true);
            Motion.Press(main);
            var card = new Border { Style = (Style)Application.Current.Resources["Card"], Child = row };
            PluginRows.Children.Add(card);
            Motion.EnterCard(card, (int)id * 55);
        }
    }

    private void DetachPlayer()
    {
        if (activePlayer == null) return;
        activePlayer.VisibilityChanged -= ShowDock;
        if (activePlayer is ITimelinePlayer timeline) timeline.PositionChanged -= ShowPosition;
        activePlayer.Notify -= ShowError;
        activePlayer.Shutdown();
        activePlayer = null;
        PlayerHost.Children.Clear();
        ShowDock(false);
    }

    private bool dockVisible;
    private void ShowDock(bool visible)
    {
        dockVisible = visible;
        if (!visible) ClearPlayingLines();
        bool audio = visible && plugins.IsActive(ExtensionId.AudioPlayer, activePlayer);
        bool inlineVideo = visible && !audio && activePage == TranscriptPage &&
            AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped;
        DockSpace.Height = inlineVideo ? Math.Clamp(Root.ActualHeight * .42, 246, 420) : 94;
        PlayerHost.Height = inlineVideo ? DockSpace.Height : double.NaN;
        DockSpace.Visibility = audio || inlineVideo ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(PlayerHost, inlineVideo ? 2 : 1);
        Grid.SetRowSpan(PlayerHost, inlineVideo ? 1 : 2);
    }

    private CancellationTokenSource? clipExport;
    private Task clipWork = Task.CompletedTask;
    private static async Task AwaitClipShutdownAsync(Task work)
    {
        try { await work; }
        catch (Exception error) when (error is OperationCanceledException || LibraryError(error)) { /* ExportClip reports the error. */ }
    }
    private async void ExportClip(RecordingFile file, TimeSpan start, TimeSpan end)
    {
        if (exiting || captureBusy || shielded || clipExport != null) return;
        using var cancel = clipExport = new();
        try
        {
            if (await PickFolder("导出 A/B 片段") is not { } folder || exiting || captureBusy || shielded) return;
            string name = $"{Path.GetFileNameWithoutExtension(file.Name)}-{(long)start.TotalMilliseconds}-{(long)end.TotalMilliseconds}" + (file.IsVideo ? ".mp4" : ".wav");
            string path = Path.Combine(folder, name);
            ShowError("正在导出片段…");
            clipWork = Task.Run(() => ClipExport.SaveAsync(file, start, end, path, cancel.Token));
            await clipWork;
            if (!exiting && !shielded) ShowError("已导出片段 · " + path);
        }
        catch (OperationCanceledException) { if (!exiting) ShowError("片段导出已取消"); }
        catch (Exception error) when (LibraryError(error)) { if (!exiting) ShowError("片段导出失败 · " + error.Message); }
        finally { clipExport = null; clipWork = Task.CompletedTask; }
    }

    private void OpenMedia(RecordingFile file, TimeSpan? position = null)
    {
        if (shielded) return;
        if (captureBusy) { ShowError("录制中，暂不可回放"); return; }
        if (Settings.NetworkPolicy.Offline && Settings.NetworkPolicy.IsNetworkPath(file.Path)) { ShowError("完全离线模式下仅可回放本机文件。"); return; }
        if (!file.Playable || !File.Exists(file.Path)) { ShowError("文件缺失或不可读取，请在录制库重新关联原文件。"); return; }
        var id = file.IsVideo ? ExtensionId.VideoPlayer : ExtensionId.AudioPlayer;
        if (!plugins.Enabled(id))
        {
            if (position == null) Nav.SelectedItem = PluginsItem;
            ShowError((position == null ? "请先安装并启用" : "回听需在插件页安装并启用") + PluginCatalog.Name(id));
            return;
        }
        try
        {
            var player = plugins.Load<IPlayerPlugin>(id, new PluginServices(exportClip: ExportClip, preview: plugins.Preview));
            if (position != null && player is not ITimelinePlayer)
            {
                ShowError("请在插件页更新对应播放器以使用逐句回听。");
                return;
            }
            if (activePlayer != player)
            {
                DetachPlayer();
                activePlayer = player;
                player.VisibilityChanged += ShowDock;
                if (player is ITimelinePlayer timeline) timeline.PositionChanged += ShowPosition;
                player.Notify += ShowError;
                PlayerHost.Children.Add(player.View);
            }
            player.SetCaptureActive(false);
            if (position == null) player.Open(file);
            else ((ITimelinePlayer)player).OpenAt(file, position.Value);
        }
        catch (Exception ex) { DetachPlayer(); ShowError("播放器启动失败 · " + ex.GetBaseException().Message); }
    }

    private void UpdateModelStatus()
    {
        bool installed = plugins.Enabled(ExtensionId.AI);
        AiHint.Text = installed ? current.Settings.Offline ? "完全离线 · 仅限本机" : "已安装" : plugins.Installed(ExtensionId.AI) ? "已禁用" : "未安装插件";
        AiWelcome.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
    }

    internal event Action<Action>? TranscriptReady;
    private readonly HashSet<Guid> completedTranscripts = [];
    private Task candidateWork = Task.CompletedTask;
    private async Task GenerateCandidatesAsync(Task previous, LibraryDatabase db, RecordingFile file, Guid version)
    {
        await previous;
        try { await Task.Run(() => db.ProposeReview(file, version)); }
        catch (Exception e) when (LibraryError(e)) { if (!exiting && !shielded) ShowError("未能生成本机候选 · " + e.Message); }
    }
    private void TranscriptionFinished(RecordingFile file, Guid version)
    {
        if (exiting || !completedTranscripts.Add(version)) return;
        if (current.Settings.ActiveAi.AutoReview && Database is { } library)
            candidateWork = GenerateCandidatesAsync(candidateWork, library, file, version);
        if (current.Settings.Vault.Enabled && Database is { } db)
            vaultWork = ArchiveAfterAsync(vaultWork, db, current.Settings.Vault, file, version);
        int generation = privacyGeneration;
        if (!shielded && activePage != AiPage) TranscriptReady?.Invoke(() =>
        {
            if (!CanPresent(generation) || !recordings.Any(f => f.MediaId == file.MediaId)) { OpenFromTray(TrayTarget.Home); return; }
            OpenFromTray(TrayTarget.Library);
            _ = OpenTranscriptAsync(file, version);
        });
    }

    private void LoadAi()
    {
        if (ai != null || !plugins.Enabled(ExtensionId.AI)) return;
        try
        {
            var plugin = plugins.Load<IAiPlugin>(ExtensionId.AI, new PluginServices(() => Database,
                () => { if (!exiting) ReloadList(); }, (file, version) => _ = OpenTranscriptAsync(file, version), preview: plugins.Preview,
                currentSession: () => shielded || exiting ? null : privacyGeneration));
            bool preview = plugins.Preview;
            plugin.Initialize(this, preview ? current.Settings.PreviewAi : current.Settings.Ai, async settings =>
            {
                var value = preview ? current.Settings with { PreviewAi = settings } : current.Settings with { Ai = settings };
                if (preview != plugins.Preview || !await Configure(value)) throw new IOException("请检查本机设置目录是否可写。");
            },
                ShowError, () => Nav.SelectedItem = LibraryItem);
            plugin.SetFiles(recordings);
            AiHost.Children.Add(plugin.View);
            ai = plugin;
            if (plugin is IBackgroundTranscriber background)
            {
                background.SetRecording(captureBusy);
                background.Completed -= TranscriptionFinished;
                background.Completed += TranscriptionFinished;
            }
        }
        catch (Exception ex)
        {
            AiWelcome.Visibility = Visibility.Visible;
            ShowError("转写插件启动失败 · " + ex.GetBaseException().Message);
        }
    }

    private async void ConfigureModel(object sender, RoutedEventArgs args)
    {
        if (!plugins.Enabled(ExtensionId.AI)) { Nav.SelectedItem = PluginsItem; return; }
        Nav.SelectedItem = AiItem;
        if (ai != null) await ai.ConfigureAsync();
    }

    private async void Transcribe(object sender, RoutedEventArgs args)
    {
        if (((Button)sender).DataContext is not RecordingFile file) return;
        Nav.SelectedItem = AiItem;
        if (ai != null) await ai.TranscribeAsync(file);
    }
}
