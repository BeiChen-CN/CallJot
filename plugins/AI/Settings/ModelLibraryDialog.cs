using CallJot.Plugins;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Settings;

internal sealed class ModelLibraryDialog : ContentDialog
{
    private readonly ComboBox models = new() { Header = "多语言模型", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock filename = new() { FontSize = 13, Foreground = PluginUi.Brush("Subtle"), IsTextSelectionEnabled = true };
    private readonly CheckBox replace = new() { Content = "重新下载此模型" };
    private readonly ComboBox source = new() { Header = "模型来源", HorizontalAlignment = HorizontalAlignment.Stretch,
        ItemsSource = new[] { "Hugging Face 官方", "国内镜像 · hf-mirror.com（第三方）" }, SelectedIndex = 0 };
    private readonly Button remove = new() { Content = "移除本机模型" };
    internal bool Removing { get; private set; }
    internal bool ConfigureBackend { get; private set; }
    internal bool ConfigureChineseEngine { get; private set; }
    private readonly WhisperModel active;
    private readonly ModelLibrary library;

    internal WhisperModel Model => WhisperModel.All[models.SelectedIndex];
    internal bool Download => source.Visibility == Visibility.Visible;
    internal bool Mirror => source.SelectedIndex == 1;

    internal ModelLibraryDialog(ModelLibrary library, InferenceHardware hardware)
    {
        this.library = library;
        active = library.Selected;
        Title = "本地 Whisper 模型";
        SecondaryButtonText = "导入本地文件";
        CloseButtonText = "取消";
        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        var chinese = new CheckBox { Content = "以中文通话为主", IsChecked = true };
        var suggestion = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 385 };
        void Recommend()
        {
            var model = hardware.Recommend(chinese.IsChecked == true, m => library.Find(m) != null && !library.IsInvalid(m));
            suggestion.Text = model == null ? "磁盘空间不足或不可用，请检查模型目录。" :
                $"建议 {model.Name} · {(chinese.IsChecked == true ? "中文优先" : "多语言")} · {(hardware.Accelerated ? "已加载加速库" : "按 CPU 估算")}\n可用内存 {WhisperModel.FormatSize(hardware.Memory)} · 磁盘可用 {WhisperModel.FormatSize(hardware.Free)}";
        }
        chinese.Click += (_, _) => Recommend();
        Recommend();
        panel.Children.Add(chinese);
        panel.Children.Add(suggestion);
        var accelerator = new Button { Content = "推理后端 · " + (library.Preferred?.Name ?? "CPU") };
        accelerator.Click += (_, _) => { ConfigureBackend = true; Hide(); };
        var chineseEngine = new Button { Content = "中文引擎 · " + (new SherpaAsrEngine(library.DataDirectory).Active?.Name ?? "未启用（使用 Whisper）") };
        chineseEngine.Click += (_, _) => { ConfigureChineseEngine = true; Hide(); };
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { accelerator, chineseEngine } });
        var devices = string.Join("\n", hardware.Devices.GroupBy(d => d).Select(group =>
        {
            var d = group.Key;
            string count = group.Count() > 1 ? $"（{group.Count()} 个适配器条目）" : "";
            return $"{d.Name}{count}\n专用显存 {WhisperModel.FormatSize(d.Dedicated)} · 共享上限 {WhisperModel.FormatSize(d.Shared)}";
        }));
        panel.Children.Add(new TextBlock { MaxWidth = 385, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 13,
            Text = $"Whisper 后端 · {hardware.Backend}\nDXGI · {(devices.Length == 0 ? "未发现可用显卡" : devices)}" });
        foreach (var item in new FrameworkElement[] { models, hint, filename, replace, source }) panel.Children.Add(item);
        filename.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(remove);
        remove.Click += (_, _) => { Removing = true; Hide(); };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(models, "多语言模型");
        AutomationProperties.SetName(source, "模型来源");
        foreach (var model in WhisperModel.All)
        {
            string state = library.Find(model) == null ? "未下载" : library.IsInvalid(model) ? "校验失败" : model == active ? "使用中" : "已安装";
            models.Items.Add($"{model.Name}   ·   {model.Size}   ·   {state}");
            if (model == active) models.SelectedIndex = models.Items.Count - 1;
        }
        models.SelectionChanged += (_, _) => Refresh();
        replace.Click += (_, _) => UpdateAction();
        Refresh();
    }

    private void Refresh()
    {
        hint.Text = Model.Hint + (Model.Capabilities.Supports(SpeechFeatures.EnglishTranslation) ? "" : "不支持英文翻译，实时字幕仅显示原文。");
        var path = library.Find(Model);
        filename.Text = path == null ? $"{Model.FileName}  ·  SHA-256 校验" :
            $"{path}\n实际占用 {WhisperModel.FormatSize(new FileInfo(path).Length)} · {(Model == active ? "当前模型" : "已安装")}";
        if (library.PartialSize(Model) is long bytes && bytes > 0) filename.Text += $"\n已下载 {WhisperModel.FormatSize(bytes)}，支持时自动续传";
        remove.Visibility = library.CanRemove(Model) ? Visibility.Visible : Visibility.Collapsed;
        replace.Visibility = library.Find(Model) == null ? Visibility.Collapsed : Visibility.Visible;
        replace.IsChecked = library.IsInvalid(Model);
        UpdateAction();
    }

    private void UpdateAction()
    {
        source.Visibility = replace.Visibility == Visibility.Collapsed || replace.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PrimaryButtonText = Download ? "下载并使用" : Model == active ? "校验模型" : "校验并切换";
        IsPrimaryButtonEnabled = !Download || !NetworkPolicy.Offline;
        if (!IsPrimaryButtonEnabled) PrimaryButtonText = "已离线";
    }
}
