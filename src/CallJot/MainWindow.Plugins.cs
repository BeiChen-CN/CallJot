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
    private readonly PluginCatalog plugins = new();
    private IPlayerPlugin? activePlayer;
    private IAiPlugin? ai;
    private bool captureBusy;
    private void ShowPlugins(object sender, RoutedEventArgs args) => Nav.SelectedItem = PluginsItem;
    private readonly Dictionary<ExtensionId, CancellationTokenSource> installationTokens = [];
    private readonly Dictionary<ExtensionId, Task> installationTasks = [];
    private readonly List<Action> networkControls = [];

    private void RefreshAbout()
    {
        var installed = Enum.GetValues<ExtensionId>().Where(plugins.Installed).Select(PluginCatalog.Name).ToArray();
        bool bundled = File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"));
        VersionLabel.Text = $"v{Updates.Current}  ·  {(bundled ? "标准版" : "精简版")}  ·  {RuntimeInformation.ProcessArchitecture}";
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

    private async void CheckRelease(object sender, RoutedEventArgs args)
    {
        CheckUpdates.IsEnabled = false;
        UpdateBanner.Severity = InfoBarSeverity.Informational;
        UpdateBanner.Message = "正在检查 GitHub Releases…";
        UpdateBanner.IsOpen = true;
        try
        {
            var latest = await Updates.LatestAsync();
            if (exiting) return;
            UpdateBanner.Message = latest > Updates.Current ? $"发现新版 {latest}，可前往下载。" :
                latest == Updates.Current ? "已是最新版本" : $"当前版本高于已发布版本 {latest}";
            UpdateBanner.Severity = latest > Updates.Current ? InfoBarSeverity.Informational : InfoBarSeverity.Success;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            if (!exiting)
            {
                UpdateBanner.Severity = InfoBarSeverity.Warning;
                UpdateBanner.Message = "检查失败，请稍后重试或直接查看发布页。";
            }
        }
        finally
        {
            if (!exiting) { CheckUpdates.IsEnabled = !Settings.NetworkPolicy.Offline; UpdateBanner.IsOpen = !Settings.NetworkPolicy.Offline; }
        }
    }

    private void RefreshPlugins()
    {
        if (PluginRows.Children.Count != 0) return;
        foreach (var id in Enum.GetValues<ExtensionId>())
        {
            bool installed = plugins.Installed(id);
            var name = PluginCatalog.Name(id);
            var (glyph, hint) = id switch
            {
                ExtensionId.AudioPlayer => ("\uE8D6", "波形回听、倍速、书签与区间循环"),
                ExtensionId.VideoPlayer => ("\uE714", "回放视频、定位片段与书签"),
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
            buttons.Children.Add(local);
            buttons.Children.Add(main);
            row.Children.Add(buttons);
            void State(string? message = null, bool error = false)
            {
                installed = plugins.Installed(id);
                status.Text = message ?? (installed ? $"已安装 · v{Updates.Current}" : "未安装");
                status.Foreground = DesktopWindow.Brush(error ? "Danger" : installed ? "Accent" : "Subtle");
                main.Content = installed ? "卸载" : "下载安装";
                main.IsEnabled = installed || !Settings.NetworkPolicy.Offline;
                main.Style = (Style)Application.Current.Resources[installed ? "DefaultButtonStyle" : "AccentButtonStyle"];
                AutomationProperties.SetName(main, (installed ? "卸载" : "下载安装") + name);
                local.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
                progress.Visibility = Visibility.Collapsed;
                UpdateModelStatus();
            }
            State();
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
                        if (id == ExtensionId.AI && ai != null)
                        {
                            await ai.ShutdownAsync();
                            AiHost.Children.Clear();
                            ai = null;
                        }
                        else if (activePlayer != null && plugins.IsActive(id, activePlayer)) DetachPlayer();
                        plugins.Forget(id);
                    }
                    else if (offline)
                    {
                        string path = Path.Combine(AppContext.BaseDirectory, PluginCatalog.Package(id));
                        if (!File.Exists(path))
                        {
                            var picker = new FileOpenPicker();
                            picker.FileTypeFilter.Add(".zip");
                            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                            var file = await picker.PickSingleFileAsync().AsTask(cancellation.Token);
                            if (file == null || exiting) return;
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
                        if (activePage == AboutPage) RefreshAbout();
                    }
                }
            }
            void Begin(bool offline)
            {
                if (installationTokens.TryGetValue(id, out var running))
                {
                    main.IsEnabled = false;
                    running.Cancel();
                    return;
                }
                var cancel = installationTokens[id] = new();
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
        activePlayer.Notify -= ShowError;
        activePlayer.Shutdown();
        activePlayer = null;
        PlayerHost.Children.Clear();
        DockSpace.Visibility = Visibility.Collapsed;
    }

    private void ShowDock(bool visible) => DockSpace.Visibility = visible && plugins.IsActive(ExtensionId.AudioPlayer, activePlayer)
        ? Visibility.Visible : Visibility.Collapsed;

    private void OpenMedia(RecordingFile file)
    {
        if (captureBusy) { ShowError("录制中，暂不可回放"); return; }
        var id = file.IsVideo ? ExtensionId.VideoPlayer : ExtensionId.AudioPlayer;
        if (!plugins.Installed(id))
        {
            Nav.SelectedItem = PluginsItem;
            ShowError("请先安装" + PluginCatalog.Name(id));
            return;
        }
        try
        {
            var player = plugins.Load<IPlayerPlugin>(id);
            if (activePlayer != player)
            {
                DetachPlayer();
                activePlayer = player;
                player.VisibilityChanged += ShowDock;
                player.Notify += ShowError;
                PlayerHost.Children.Add(player.View);
            }
            player.SetCaptureActive(false);
            player.Open(file);
        }
        catch (Exception ex) { DetachPlayer(); ShowError("播放器启动失败 · " + ex.GetBaseException().Message); }
    }

    private void UpdateModelStatus()
    {
        bool installed = plugins.Installed(ExtensionId.AI);
        AiHint.Text = installed ? current.Settings.Offline ? "完全离线 · 仅本地转写" : "已安装" : "未安装插件";
        AiWelcome.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LoadAi()
    {
        if (ai != null || !plugins.Installed(ExtensionId.AI)) return;
        try
        {
            var plugin = plugins.Load<IAiPlugin>(ExtensionId.AI);
            plugin.Initialize(this, current.Settings.Ai, settings => Configure(current.Settings with { Ai = settings }),
                ShowError, () => Nav.SelectedItem = LibraryItem);
            plugin.SetFiles(recordings);
            AiHost.Children.Add(plugin.View);
            ai = plugin;
        }
        catch (Exception ex)
        {
            AiWelcome.Visibility = Visibility.Visible;
            ShowError("转写插件启动失败 · " + ex.GetBaseException().Message);
        }
    }

    private async void ConfigureModel(object sender, RoutedEventArgs args)
    {
        if (!plugins.Installed(ExtensionId.AI)) { Nav.SelectedItem = PluginsItem; return; }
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
