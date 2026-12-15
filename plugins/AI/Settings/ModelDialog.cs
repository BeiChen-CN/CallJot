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
    private readonly ComboBox preset = new() { Header = "摘要模板", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox template = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 88, MaxHeight = 160 };
    private readonly Button reset = new() { Content = "恢复当前模板" };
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
        var templates = ModelSettings.Presets.Keys.ToDictionary(name => name, settings.TemplateFor);
        string active = settings.ActivePreset;
        var names = templates.Keys.ToArray();
        preset.ItemsSource = names;
        preset.SelectedIndex = Array.IndexOf(names, active);
        template.Text = templates[active];
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(template, "摘要模板内容");
        ScrollViewer.SetVerticalScrollBarVisibility(template, ScrollBarVisibility.Auto);
        preset.SelectionChanged += (_, _) =>
        {
            if (preset.SelectedItem is not string name) return;
            templates[active] = template.Text.Trim();
            active = name;
            template.Text = templates[active];
        };
        reset.Click += (_, _) => template.Text = ModelSettings.Presets[active];
        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        foreach (var child in new FrameworkElement[] { mode, hint, url, model, key, clear, preset, template, reset, error }) panel.Children.Add(child);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        mode.SelectionChanged += (_, _) => Refresh();
        Refresh();
        PrimaryButtonClick += (_, args) =>
        {
            try
            {
                templates[active] = template.Text.Trim();
                if (mode.SelectedIndex == (int)ModelMode.Chat && templates[active].Length == 0)
                    throw new ArgumentException("请填写摘要模板或恢复当前模板。");
                var edits = templates.Where(pair => pair.Value.Length > 0 && pair.Value != ModelSettings.Presets[pair.Key])
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                Value = settings.Edit((ModelMode)mode.SelectedIndex, url.Text, model.Text, key.Password, clear.IsChecked == true) with
                {
                    SummaryPreset = active, SummaryTemplates = edits.Count == 0 ? null : edits
                };
            }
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
        preset.Visibility = template.Visibility = reset.Visibility = selected == ModelMode.Chat ? Visibility.Visible : Visibility.Collapsed;
        model.PlaceholderText = selected == ModelMode.Audio ? "例如 whisper-1" : "例如 gpt-4o-mini";
        error.Text = "";
        hint.Text = selected switch
        {
            ModelMode.Local => "仅在本机处理",
            ModelMode.Chat => "确认后发送转写、重点标记和提示词。支持 OpenAI 兼容地址或完整 /chat/completions 地址。可分别编辑并保存摘要模板。",
            _ => "发送降采样后的音频和提示词，视频仅提取音轨。支持 OpenAI 兼容地址或完整 /audio/transcriptions 地址。"
        };
    }
}
