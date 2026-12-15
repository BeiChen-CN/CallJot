using CallJot.Plugins;
using CallJot.Shell;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace CallJot;

public sealed partial class MainWindow
{
    private readonly PluginCatalog plugins = new();
    private IPlayerPlugin? activePlayer;
    private IAiPlugin? ai;
    private bool captureBusy;
    private void ShowPlugins(object sender, RoutedEventArgs args) => Nav.SelectedItem = PluginsItem;
    private void GetPlugins(object sender, RoutedEventArgs args)
    {
        var path = Path.Combine(AppContext.BaseDirectory, PluginCatalog.Package(ExtensionId.AI));
        Launch(new(File.Exists(path) ? AppContext.BaseDirectory : $"{Updates.Repository}/releases") { UseShellExecute = true });
    }

    private async void CheckRelease(object sender, RoutedEventArgs args)
    {
        CheckUpdates.IsEnabled = false;
        UpdateResult.Text = "正在检查 GitHub Releases…";
        try
        {
            var latest = await Updates.LatestAsync();
            if (exiting) return;
            UpdateResult.Text = latest > Updates.Current ? $"发现新版 {latest}，可前往下载。" :
                latest == Updates.Current ? "已是最新版本" : $"当前版本高于已发布版本 {latest}";
            Motion.Reveal(UpdateResult, offset: 5);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
            or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            if (!exiting) UpdateResult.Text = "检查失败，请稍后重试或直接查看发布页。";
        }
        finally { if (!exiting) CheckUpdates.IsEnabled = true; }
    }

    private void RefreshPlugins()
    {
        PluginRows.Children.Clear();
        foreach (var id in Enum.GetValues<ExtensionId>())
        {
            bool installed = plugins.Installed(id);
            var name = PluginCatalog.Name(id);
            var (glyph, hint) = id switch
            {
                ExtensionId.AudioPlayer => ("\uE8D6", "波形回听、倍速、书签与区间循环"),
                ExtensionId.VideoPlayer => ("\uE714", "回放视频、定位片段与书签"),
                _ => ("\uE8D2", "本地识别、远程转写与通话整理")
            };
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new Border { Background = DesktopWindow.Brush("Mint"), CornerRadius = new(14), Width = 50, Height = 50,
                Child = new FontIcon { Glyph = glyph, FontSize = 22, Foreground = DesktopWindow.Brush("Accent") } });
            var info = new StackPanel { Spacing = 4 };
            info.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 16 });
            info.Children.Add(new TextBlock { Text = hint, Style = (Style)Application.Current.Resources["Hint"] });
            info.Children.Add(new TextBlock { Text = installed ? "已安装" : PluginCatalog.Package(id), FontSize = 12,
                Foreground = DesktopWindow.Brush(installed ? "Accent" : "Subtle") });
            Grid.SetColumn(info, 1);
            row.Children.Add(info);
            var button = new Button { Content = installed ? "卸载" : "安装插件", VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(button, (installed ? "卸载" : "安装") + name);
            if (!installed) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            button.Click += async (_, _) =>
            {
                button.IsEnabled = false;
                try
                {
                    if (installed)
                    {
                        if (await ShowDialogAsync(new ContentDialog { Title = $"卸载{name}？", Content = "保留录制文件、书签和设置。",
                            PrimaryButtonText = "卸载", CloseButtonText = "取消" }) != ContentDialogResult.Primary) return;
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
                    else
                    {
                        string path = Path.Combine(AppContext.BaseDirectory, PluginCatalog.Package(id));
                        if (!File.Exists(path))
                        {
                            var picker = new FileOpenPicker();
                            picker.FileTypeFilter.Add(".zip");
                            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                            var file = await picker.PickSingleFileAsync();
                            if (file == null || exiting) return;
                            path = file.Path;
                        }
                        await Task.Run(() => plugins.Install(id, path));
                    }
                    UpdateModelStatus();
                    RefreshPlugins();
                    ShowError(name + (installed ? "已卸载" : "已安装"));
                }
                catch (Exception ex) { ShowError("插件操作失败 · " + ex.Message); }
                finally { button.IsEnabled = true; }
            };
            Motion.Press(button);
            Grid.SetColumn(button, 2);
            row.Children.Add(button);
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
        AiHint.Text = installed ? "已安装" : "未安装插件";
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
