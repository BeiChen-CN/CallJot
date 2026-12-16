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
    private readonly WhisperModel active;
    private readonly ModelLibrary library;

    internal WhisperModel Model => WhisperModel.All[models.SelectedIndex];
    internal bool Download => source.Visibility == Visibility.Visible;
    internal bool Mirror => source.SelectedIndex == 1;

    internal ModelLibraryDialog(ModelLibrary library)
    {
        this.library = library;
        active = library.Selected;
        Title = "本地 Whisper 模型";
        SecondaryButtonText = "导入本地文件";
        CloseButtonText = "取消";
        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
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
        hint.Text = Model.Hint;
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
