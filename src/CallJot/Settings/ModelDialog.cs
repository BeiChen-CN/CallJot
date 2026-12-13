using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using CallJot.Shell;

namespace CallJot.Settings;

internal sealed class ModelDialog : ContentDialog
{
    private readonly ComboBox mode = new() { Header = "使用方式", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox url = new() { Header = "服务地址 URL", PlaceholderText = "https://api.openai.com/v1" };
    private readonly TextBox model = new() { Header = "模型名称" };
    private readonly PasswordBox key = new() { Header = "API Key", PasswordRevealMode = PasswordRevealMode.Hidden };
    private readonly CheckBox clear = new() { Content = "清除已保存的密钥" };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap, Foreground = DesktopWindow.Brush("Subtle"), FontSize = 13 };
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Foreground = DesktopWindow.Brush("Danger") };
    internal ModelSettings Value { get; private set; }

    internal ModelDialog(ModelSettings settings)
    {
        Value = settings;
        Title = "AI 设置";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        mode.ItemsSource = new[] { "仅本地 Whisper", "本地转写 + AI 整理文字", "远程语音转写" };
        mode.SelectedIndex = (int)settings.Mode;
        url.Text = settings.Url;
        model.Text = settings.Model;
        key.PlaceholderText = settings.EncryptedKey == null ? "无需鉴权的服务可留空" : "已加密保存，留空沿用原密钥";
        clear.Visibility = settings.EncryptedKey != null ? Visibility.Visible : Visibility.Collapsed;
        clear.Click += (_, _) => key.IsEnabled = clear.IsChecked != true && mode.SelectedIndex != 0;
        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        foreach (var child in new FrameworkElement[] { mode, hint, url, model, key, clear, error }) panel.Children.Add(child);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        mode.SelectionChanged += (_, _) => Refresh();
        Refresh();
        PrimaryButtonClick += (_, args) =>
        {
            try { Value = settings.Edit((ModelMode)mode.SelectedIndex, url.Text, model.Text, key.Password, clear.IsChecked == true); }
            catch (Exception e) when (e is ArgumentException or System.Security.Cryptography.CryptographicException)
            {
                error.Text = e.Message;
                args.Cancel = true;
            }
        };
    }

    private void Refresh()
    {
        var selected = (ModelMode)mode.SelectedIndex;
        bool remote = selected != ModelMode.Local;
        url.IsEnabled = model.IsEnabled = remote;
        key.IsEnabled = remote && clear.IsChecked != true;
        model.PlaceholderText = selected == ModelMode.Audio ? "例如 whisper-1" : "例如 gpt-4o-mini";
        error.Text = "";
        hint.Text = selected switch
        {
            ModelMode.Local => "仅在本机处理",
            ModelMode.Chat => "仅上传文字。支持 OpenAI 兼容地址或完整 /chat/completions 地址。",
            _ => "上传录音。支持 OpenAI 兼容地址或完整 /audio/transcriptions 地址。"
        };
    }
}
