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
        bool en = current.Settings.English;
        bool ready = installationTokens.Count == 0 && batchUpdate == null;
        PluginChannel.IsEnabled = ready && !captureBusy;
        PluginChannel.Content = plugins.Preview ? (en ? "Preview channel" : "测试通道") : (en ? "Stable channel" : "稳定通道");
        var pending = plugins.LegacyPending();
        UpdatePlugins.Content = batchUpdate != null
            ? (en ? "Cancel" : "取消")
            : pending.Count > 0 ? (en ? "Update & restore" : "更新及补齐插件") : (en ? "Update all" : "更新全部插件");
        UpdatePlugins.IsEnabled = batchUpdate != null || (ready && !Settings.NetworkPolicy.Offline &&
            (pending.Count > 0 || Enum.GetValues<ExtensionId>().Any(plugins.Installed)));
        if (!ready) return;
        if (pending.Count > 0 && !PluginHint.Text.Contains('·')) PluginHint.Text = en ? $"{pending.Count} legacy plugin(s) need reinstall." : $"旧版有 {pending.Count} 个插件需要重新安装。";
        if (pending.Count == 0)
        {
            if (PluginHint.Text.StartsWith("旧版有", StringComparison.Ordinal)) PluginHint.Text = en ? "All plugins restored" : "已补齐所有插件";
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
        bool en = current.Settings.English;
        var installed = Enum.GetValues<ExtensionId>().Where(plugins.Installed).Select(PluginCatalog.Name).ToArray();
        VersionLabel.Text = $"v{Updates.Current}  ·  {HostInstallation.Detect().DisplayLabel(en)}  ·  {RuntimeInformation.ProcessArchitecture}";
        SystemInfo.Text = $"Windows {Environment.OSVersion.Version}\n{RuntimeInformation.FrameworkDescription}";
        ComponentInfo.Text = en
            ? $"{installed.Length} / {Enum.GetValues<ExtensionId>().Length} plugins installed\n" +
              (installed.Length == 0 ? "Core app only" : string.Join(", ", installed))
            : $"已安装 {installed.Length} / {Enum.GetValues<ExtensionId>().Length} 个插件\n" +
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

    private sealed record PluginCardEntry(ExtensionId Id, string Category, Border Card, string SearchBlob, Action RefreshText);
    private readonly List<PluginCardEntry> pluginCards = [];
    private string activePluginCategory = "all";
    private int pluginColumns = 2;
    private static readonly ExtensionId[] MarketplaceOrder =
    [
        ExtensionId.AI, ExtensionId.AudioPlayer, ExtensionId.VideoPlayer,
        ExtensionId.Notion, ExtensionId.FeishuNotes, ExtensionId.TextCleanup, ExtensionId.StatusAdapter
    ];

    private static (string Glyph, string Category, string CatZh, string CatEn, string DescZh, string DescEn, string HighlightsZh, string HighlightsEn) PluginMeta(ExtensionId id) => id switch
    {
        ExtensionId.AI => ("\uE8D2", "ai", "AI 转写", "AI",
            "多模型本地语音识别、远程转写与通话纪要整理",
            "Local speech models, remote transcription, and call summaries",
            "Whisper · SenseVoice · Ollama / API", "Whisper · SenseVoice · Ollama / API"),
        ExtensionId.AudioPlayer => ("\uE8D6", "playback", "回放", "Playback",
            "波形回听、倍速播放、书签定位与 A/B 区间循环",
            "Waveform playback, variable speed, bookmarks, and A/B looping",
            "波形 · 倍速 · 书签 · 片段导出", "Waveform · Speed · Bookmarks · Export"),
        ExtensionId.VideoPlayer => ("\uE714", "playback", "回放", "Playback",
            "同步回放视频通话画面，快速定位片段与书签",
            "Synchronized video call replay with clip and bookmark navigation",
            "逐句联动 · 书签 · 片段导出", "Timeline sync · Bookmarks · Export"),
        ExtensionId.Notion => ("\uE70B", "notes", "笔记与导出", "Notes",
            "手动预览确认后，将通话笔记追加到指定 Notion 页面",
            "Preview and append call notes to a Notion page on confirmation",
            "手动确认 · 单次令牌", "Manual confirm · One-time token"),
        ExtensionId.FeishuNotes => ("\uE70B", "notes", "笔记与导出", "Notes",
            "手动预览确认后，将通话笔记追加到指定飞书文档",
            "Preview and append call notes to a Feishu doc on confirmation",
            "手动确认 · 单次令牌", "Manual confirm · One-time token"),
        ExtensionId.TextCleanup => ("\uE8A5", "utility", "工具", "Utilities",
            "在逐字稿中手动整理多余空格，核对后另存为新版本",
            "Tidy extra whitespace in transcripts and save as a new revision",
            "可对照原稿 · 本机运行", "Diff-safe · Local only"),
        _ => ("\uE9D9", "utility", "工具", "Utilities",
            "在诊断页显示脱敏通话状态，不读取联系人或录音内容",
            "Show redacted call state in diagnostics without reading contacts or audio",
            "脱敏只读 · 诊断辅助", "Redacted · Read-only")
    };

    private void PluginSearchChanged(object sender, TextChangedEventArgs e) => FilterPluginCards();
    private void ClearPluginFilters(object sender, RoutedEventArgs e)
    {
        activePluginCategory = "all";
        PluginSearch.Text = "";
        RenderPluginCategories();
        FilterPluginCards();
    }
    private void PluginGridResized(object sender, SizeChangedEventArgs e)
    {
        int next = e.NewSize.Width < 680 ? 1 : 2;
        if (next == pluginColumns) return;
        pluginColumns = next;
        PluginRows.ColumnDefinitions[1].Width = next == 1 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        PluginRows.ColumnSpacing = next == 1 ? 0 : 12;
        FilterPluginCards();
    }

    private void RenderPluginCategories()
    {
        bool en = current.Settings.English;
        PluginCategories.Children.Clear();
        int installedCount = MarketplaceOrder.Count(plugins.Installed);
        var chips = new (string Key, string Label)[]
        {
            ("all", en ? $"All ({MarketplaceOrder.Length})" : $"全部 ({MarketplaceOrder.Length})"),
            ("installed", en ? $"Installed ({installedCount})" : $"已安装 ({installedCount})"),
            ("ai", en ? "AI" : "AI 转写"),
            ("playback", en ? "Playback" : "回放"),
            ("notes", en ? "Notes" : "笔记与导出"),
            ("utility", en ? "Utilities" : "工具")
        };
        foreach (var (key, label) in chips)
        {
            bool active = key == activePluginCategory;
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = label, FontSize = 12.5,
                    FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = DesktopWindow.Brush(active ? "AccentText" : "TimerInk")
                },
                Padding = new(12, 4, 12, 4), MinHeight = 0, CornerRadius = new(14),
                Background = DesktopWindow.Brush(active ? "Accent" : "PanelFill"),
                BorderBrush = DesktopWindow.Brush(active ? "Accent" : "Line"),
                BorderThickness = new(1)
            };
            btn.Click += (_, _) => { activePluginCategory = key; RenderPluginCategories(); FilterPluginCards(); };
            PluginCategories.Children.Add(btn);
        }
        PluginSummary.Text = en
            ? $"{installedCount} of {MarketplaceOrder.Length} installed"
            : $"已安装 {installedCount} / {MarketplaceOrder.Length}";
    }

    private void FilterPluginCards()
    {
        if (pluginCards.Count == 0) return;
        string query = PluginSearch.Text.Trim();
        int visibleIndex = 0;
        PluginRows.RowDefinitions.Clear();
        foreach (var entry in pluginCards)
        {
            bool catOk = activePluginCategory switch
            {
                "all" => true,
                "installed" => plugins.Installed(entry.Id),
                _ => entry.Category == activePluginCategory
            };
            bool queryOk = query.Length == 0 || entry.SearchBlob.Contains(query, StringComparison.OrdinalIgnoreCase);
            bool show = catOk && queryOk;
            entry.Card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;
            int row = visibleIndex / pluginColumns;
            int col = visibleIndex % pluginColumns;
            while (PluginRows.RowDefinitions.Count <= row) PluginRows.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(entry.Card, row);
            Grid.SetColumn(entry.Card, col);
            visibleIndex++;
        }
        PluginEmpty.Visibility = visibleIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyPluginLanguage(bool en)
    {
        PluginSearch.PlaceholderText = en ? "Search plugins by name, feature, or category" : "搜索插件名称、功能或分类";
        AutomationProperties.SetName(PluginSearch, en ? "Search plugins" : "搜索插件");
        PluginEmptyText.Text = en ? "No matching plugins" : "没有匹配的插件";
        PluginClearFilter.Content = en ? "Clear filters" : "清除筛选";
        if (pluginCards.Count == 0) return;
        RefreshBatchButton();
        foreach (var card in pluginCards) card.RefreshText();
        RenderPluginCategories();
        FilterPluginCards();
    }

    private void RefreshPlugins()
    {
        if (PluginRows.Children.Count != 0)
        {
            RenderPluginCategories();
            FilterPluginCards();
            return;
        }
        networkControls.Add(RefreshBatchButton);
        RefreshBatchButton();
        foreach (var id in MarketplaceOrder)
        {
            bool installed = plugins.Installed(id);
            var meta = PluginMeta(id);
            var cardGrid = new Grid { RowSpacing = 10 };
            cardGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            cardGrid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            cardGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });

            // Header row: icon + title/meta + enable switch
            var header = new Grid { ColumnSpacing = 12 };
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new());
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.Children.Add(new Border
            {
                Background = DesktopWindow.Brush("MeterTrack"),
                CornerRadius = new(8), Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Top,
                Child = new FontIcon { Glyph = meta.Glyph, FontSize = 18, Foreground = DesktopWindow.Brush("Accent") }
            });
            var titleBlock = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14.5, TextTrimming = TextTrimming.CharacterEllipsis };
            var status = new TextBlock { FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(titleBlock);
            titleStack.Children.Add(status);
            Grid.SetColumn(titleStack, 1);
            header.Children.Add(titleStack);
            var enabled = new ToggleSwitch { MinWidth = 0, OffContent = "", OnContent = "", VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(enabled, 2);
            header.Children.Add(enabled);
            cardGrid.Children.Add(header);

            // Body: description + subtle highlights + download progress
            var descBlock = new TextBlock { Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap, LineHeight = 19, FontSize = 12.5 };
            var highlightsBlock = new TextBlock { FontSize = 11.5, Foreground = DesktopWindow.Brush("Subtle"), Opacity = 0.82, TextTrimming = TextTrimming.CharacterEllipsis };
            var progress = new ProgressBar { Maximum = 100, MinHeight = 4, Foreground = DesktopWindow.Brush("Accent"), Visibility = Visibility.Collapsed };
            var body = new StackPanel { Spacing = 6 };
            body.Children.Add(descBlock);
            body.Children.Add(highlightsBlock);
            body.Children.Add(progress);
            Grid.SetRow(body, 1);
            cardGrid.Children.Add(body);

            // Footer action bar
            var footer = new Grid { BorderBrush = DesktopWindow.Brush("Line"), BorderThickness = new(0, 1, 0, 0), Padding = new(0, 10, 0, 0), ColumnSpacing = 8 };
            footer.ColumnDefinitions.Add(new());
            footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var local = new Button { Style = (Style)Application.Current.Resources["QuietButton"], Padding = new(6, 4, 6, 4), FontSize = 12 };
            var pkgLabel = new TextBlock { Text = PluginCatalog.Package(id), FontSize = 11.5, Foreground = DesktopWindow.Brush("Subtle"), Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var leftFooter = new Grid { Children = { local, pkgLabel } };
            footer.Children.Add(leftFooter);
            var main = new Button { MinWidth = 88, Padding = new(14, 5, 14, 5), FontSize = 12.5 };
            Grid.SetColumn(main, 1);
            footer.Children.Add(main);
            Grid.SetRow(footer, 2);
            cardGrid.Children.Add(footer);

            pluginButtons.AddRange(new Control[] { enabled, main, local });
            bool syncing = false;
            void State(string? message = null, bool error = false)
            {
                bool en = current.Settings.English;
                var name = PluginCatalog.DisplayName(id, en);
                string catLabel = en ? meta.CatEn : meta.CatZh;
                titleBlock.Text = name;
                descBlock.Text = en ? meta.DescEn : meta.DescZh;
                highlightsBlock.Text = en ? meta.HighlightsEn : meta.HighlightsZh;
                local.Content = en ? "Offline ZIP" : "离线安装";
                AutomationProperties.SetName(local, (en ? "Install offline: " : "离线安装") + name);
                ToolTipService.SetToolTip(local, PluginCatalog.Package(id));
                AutomationProperties.SetName(enabled, (en ? "Enable " : "启用") + name);
                AutomationProperties.SetName(progress, name + (en ? " download progress" : "下载进度"));
                installed = plugins.Installed(id);
                syncing = true;
                enabled.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
                enabled.IsOn = plugins.Enabled(id);
                syncing = false;
                string stateText;
                if (message != null) stateText = message;
                else if (installed)
                {
                    try { stateText = $"{(enabled.IsOn ? (en ? "Enabled" : "已启用") : (en ? "Disabled" : "已禁用"))} · v{plugins.Inspect(id).PluginVersion}"; }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    { stateText = (en ? "Update needed · " : "需要更新 · ") + ex.Message; error = true; }
                }
                else stateText = en ? "Not installed" : "未安装";
                status.Text = message != null ? stateText : $"{catLabel} · {stateText}";
                status.Foreground = DesktopWindow.Brush(error ? "Danger" : installed && message == null ? "Accent" : "Subtle");
                main.Content = installed ? (en ? "Uninstall" : "卸载") : (en ? "Install" : "下载安装");
                main.IsEnabled = installed || !Settings.NetworkPolicy.Offline;
                main.Style = (Style)Application.Current.Resources[installed ? "DefaultButtonStyle" : "AccentButtonStyle"];
                AutomationProperties.SetName(main, (installed ? (en ? "Uninstall " : "卸载") : (en ? "Install " : "下载安装")) + name);
                local.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
                pkgLabel.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
                progress.Visibility = Visibility.Collapsed;
                UpdateModelStatus();
                if (PluginCategories.Children.Count > 0) RenderPluginCategories();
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
                bool en = current.Settings.English;
                var name = PluginCatalog.DisplayName(id, en);
                string? message = null;
                bool error = false;
                bool remove = installed;
                try
                {
                    main.IsEnabled = !offline && !remove;
                    local.Visibility = Visibility.Collapsed;
                    if (remove)
                    {
                        if (await ShowDialogAsync(new ContentDialog
                        {
                            Title = en ? $"Uninstall {name}?" : $"卸载{name}？",
                            Content = en ? "Recordings, bookmarks and settings are kept." : "保留录制文件、书签和设置。",
                            PrimaryButtonText = en ? "Uninstall" : "卸载", CloseButtonText = en ? "Cancel" : "取消"
                        }) != ContentDialogResult.Primary || exiting) return;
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
                        main.Content = en ? "Cancel" : "取消";
                        AutomationProperties.SetName(main, (en ? "Cancel download: " : "取消下载") + name);
                        status.Text = en ? "Connecting to GitHub…" : "正在连接 GitHub…";
                        status.Foreground = DesktopWindow.Brush("Subtle");
                        progress.IsIndeterminate = true;
                        progress.Visibility = Visibility.Visible;
                        var reporter = new Progress<int>(percent =>
                        {
                            if (exiting || installationTokens.GetValueOrDefault(id) != cancellation) return;
                            progress.IsIndeterminate = false;
                            progress.Value = percent;
                            status.Text = percent < 100
                                ? (en ? $"Downloading · {percent}%" : $"正在下载 · {percent}%")
                                : (en ? "Installing…" : "正在安装…");
                        });
                        await plugins.DownloadAsync(id, reporter, cancellation.Token);
                    }
                    if (!exiting && activePage == AiPage && id == ExtensionId.AI && !remove) LoadAi();
                }
                catch (OperationCanceledException) { message = cancellation.IsCancellationRequested ? (en ? "Cancelled" : "已取消") : (en ? "Download timed out. Retry or install offline." : "下载超时，请重试或离线安装。"); }
                catch (HttpRequestException) { message = en ? "Cannot reach GitHub. Retry or install offline." : "无法连接 GitHub，请重试或离线安装。"; error = true; }
                catch (Exception ex) { message = ex.Message; error = true; }
                finally
                {
                    installationTokens.Remove(id);
                    cancellation.Dispose();
                    if (!exiting)
                    {
                        State(message, error);
                        RefreshBatchButton();
                        FilterPluginCards();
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
            var card = new Border { Style = (Style)Application.Current.Resources["Card"], Padding = new(16, 14, 16, 12), Child = cardGrid };
            string blob = $"{PluginCatalog.Name(id)} {PluginCatalog.DisplayName(id, true)} {id} {meta.CatZh} {meta.CatEn} {meta.DescZh} {meta.DescEn} {meta.HighlightsZh} {meta.HighlightsEn} {PluginCatalog.Package(id)}";
            pluginCards.Add(new(id, meta.Category, card, blob, () => State()));
            PluginRows.Children.Add(card);
            Motion.EnterCard(card, pluginCards.Count * 40);
        }
        RenderPluginCategories();
        FilterPluginCards();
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
        bool enAi = current.Settings.English;
        AiHint.Text = installed
            ? current.Settings.Offline ? (enAi ? "Full offline · local only" : "完全离线 · 仅限本机") : (enAi ? "Installed" : "已安装")
            : plugins.Installed(ExtensionId.AI) ? (enAi ? "Disabled" : "已禁用") : (enAi ? "Not installed" : "未安装插件");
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
