using CallJot.Plugins;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Settings;

internal sealed class ModelDialog : ContentDialog
{
    internal ModelSettings Value { get; private set; }

    internal ModelDialog(ModelSettings settings, Window owner, IPluginServices services)
    {
        Value = settings;
        Title = "AI 设置";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        var tabs = new RadioButtons { MaxColumns = 3, ItemsSource = new[] { "语音转写", "AI 摘要", "热词" } };
        var speech = new ServiceEditor(ModelMode.Audio, settings.Service(ModelMode.Audio));
        var summary = new ServiceEditor(ModelMode.Chat, settings.Service(ModelMode.Chat));
        var automatic = new CheckBox { Content = "录制完成后自动用本地 Whisper 转写", IsChecked = settings.AutoTranscribe };
        speech.Children.Insert(1, automatic);
        var review = new CheckBox { Content = "转写后在本机生成标题、摘要及待办候选", IsChecked = settings.AutoReview };
        speech.Children.Insert(2, review);
        var normalize = new CheckBox { Content = "转写前均衡音量", IsChecked = settings.NormalizeSpeech };
        var denoise = new CheckBox { Content = "转写前减弱低频噪声", IsChecked = settings.DenoiseSpeech };
        speech.Children.Insert(2, normalize);
        speech.Children.Insert(3, denoise);
        var bilingual = new CheckBox { Content = "灵动岛双语字幕 · 原文与英文（本机）", IsChecked = settings.BilingualCaptions };
        speech.Children.Insert(4, bilingual);
        var concurrency = new ComboBox { Header = "本地 CPU 任务并发上限",
            ItemsSource = new[] { "1 · 节省资源", "2 · 均衡并发", "3 · 较高并发", "4 · 最大并发" },
            SelectedIndex = Math.Clamp(settings.LocalConcurrency, 1, 4) - 1 };
        speech.Children.Add(concurrency);
        speech.Children.Add(new TextBlock { Text = "首次加载、加速后端和需要发送确认的任务依次执行。录制时暂停转写。", TextWrapping = TextWrapping.Wrap });
        var reserve = new NumberBox { Header = "CUDA 预留显存（MiB）", Minimum = 0, Maximum = 131072,
            SmallChange = 256, LargeChange = 1024, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = Math.Clamp(settings.CudaReserveMiB, 0, 131072) };
        speech.Children.Add(reserve);
        speech.Children.Add(new TextBlock { Text = "0 表示不额外预留。预留后显存不足，或设置预留但无法读取显存时，使用 CPU。", TextWrapping = TextWrapping.Wrap });
        var context = new NumberBox { Header = "摘要上下文上限（Token）", Minimum = 2048, Maximum = 131072,
            SmallChange = 1024, LargeChange = 4096, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = Math.Clamp(settings.ContextTokens, 2048, 131072) };
        summary.Fields.Children.Add(context);
        var words = new HotwordEditor(owner, settings.Hotwords, services);
        var templates = ModelSettings.Presets.Keys.ToDictionary(name => name, settings.TemplateFor);
        string active = settings.ActivePreset;
        var preset = new ComboBox { Header = "摘要模板", ItemsSource = templates.Keys.ToArray(), SelectedItem = active,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var template = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 78, MaxHeight = 150, Text = templates[active] };
        AutomationProperties.SetName(template, "摘要模板内容");
        ScrollViewer.SetVerticalScrollBarVisibility(template, ScrollBarVisibility.Auto);
        preset.SelectionChanged += (_, _) =>
        {
            if (preset.SelectedItem is not string name) return;
            templates[active] = template.Text.Trim();
            active = name;
            template.Text = templates[active];
        };
        var reset = new Button { Content = "恢复当前模板" };
        reset.Click += (_, _) => template.Text = ModelSettings.Presets[active];
        summary.Fields.Children.Add(preset);
        summary.Fields.Children.Add(template);
        summary.Fields.Children.Add(reset);
        var pages = new FrameworkElement[] { speech, summary, words };
        var content = new StackPanel { Spacing = 10, Width = 382 };
        content.Children.Add(tabs);
        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 430 };
        var body = new StackPanel { Padding = new(0, 0, 10, 0) };
        foreach (var page in pages) body.Children.Add(page);
        scroller.Content = body;
        content.Children.Add(scroller);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = PluginUi.Brush("Danger"), Visibility = Visibility.Collapsed };
        content.Children.Add(error);
        Content = content;
        void SelectPage(int selected)
        {
            for (int i = 0; i < pages.Length; i++) pages[i].Visibility = i == selected ? Visibility.Visible : Visibility.Collapsed;
            scroller.ChangeView(null, 0, null, true);
        }
        tabs.SelectionChanged += (_, _) => SelectPage(tabs.SelectedIndex);
        tabs.SelectedIndex = 0;
        SelectPage(0);
        Closed += (_, _) => { speech.Cancel(); summary.Cancel(); };
        PrimaryButtonClick += (_, args) =>
        {
            int page = 0;
            try
            {
                var voice = speech.Read();
                if (!double.IsFinite(reserve.Value) || reserve.Value != Math.Truncate(reserve.Value)) throw new ArgumentException("请填写整数显存容量。");
                page = 1;
                var digest = summary.Read();
                if (!double.IsFinite(context.Value)) throw new ArgumentException("请填写摘要上下文上限。");
                templates[active] = template.Text.Trim();
                if (digest.Enabled && templates[active].Length == 0) throw new ArgumentException("请填写摘要模板或恢复当前模板。");
                var edits = templates.Where(pair => pair.Value.Length > 0 && pair.Value != ModelSettings.Presets[pair.Key])
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                page = 2;
                Value = settings.WithServices(voice, digest) with
                {
                    SummaryPreset = active, SummaryTemplates = edits.Count == 0 ? null : edits, Hotwords = words.Value,
                    ContextTokens = (int)context.Value, AutoTranscribe = automatic.IsChecked == true,
                    NormalizeSpeech = normalize.IsChecked == true, DenoiseSpeech = denoise.IsChecked == true, LocalConcurrency = concurrency.SelectedIndex + 1,
                    BilingualCaptions = bilingual.IsChecked == true, AutoReview = review.IsChecked == true, CudaReserveMiB = (int)reserve.Value
                };
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
            {
                tabs.SelectedIndex = page;
                error.Text = e.Message;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
    }
}

internal sealed class ServiceEditor : StackPanel
{
    private readonly ModelMode kind;
    private readonly ModelService initial;
    private readonly ToggleSwitch enabled = new();
    private readonly TextBox url = new() { Header = "服务地址 URL", PlaceholderText = "https://api.openai.com/v1", IsSpellCheckEnabled = false };
    private readonly TextBox model = new() { Header = "模型名称", IsSpellCheckEnabled = false };
    private readonly PasswordBox key = new() { Header = "API Key", PasswordRevealMode = PasswordRevealMode.Hidden };
    private readonly CheckBox clear = new() { Content = "移除原密钥" };
    private readonly ComboBox choices = new() { PlaceholderText = "选择本机模型", HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    private readonly Button refresh = new() { Content = "刷新本机模型" };
    private readonly CheckBox lmStudio = new() { Content = "读取 LM Studio 加载状态" };
    private readonly Button test = new() { Content = "测试连接" };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, FontSize = 13 };
    private CancellationTokenSource? pending;
    internal StackPanel Fields { get; } = new() { Spacing = 8 };

    internal ServiceEditor(ModelMode mode, ModelService service)
    {
        Spacing = 8;
        initial = service;
        kind = mode;
        bool audio = mode == ModelMode.Audio;
        enabled.Header = audio ? "语音识别方式" : "转写完成后询问是否生成摘要";
        enabled.OnContent = audio ? "OpenAI 兼容语音接口" : "已开启";
        enabled.OffContent = audio ? "本地 Whisper" : "已关闭";
        enabled.IsOn = initial.Enabled;
        AutomationProperties.SetName(enabled, audio ? "使用语音接口" : "启用 AI 摘要");
        Children.Add(enabled);
        Children.Add(Fields);
        url.Text = initial.Url;
        model.Text = initial.Model;
        model.PlaceholderText = audio ? "例如 whisper-1" : "填写模型 ID 或从本机列表选择";
        key.PlaceholderText = initial.EncryptedKey == null ? "无需鉴权时留空" : "留空保留原密钥";
        clear.Visibility = initial.EncryptedKey == null ? Visibility.Collapsed : Visibility.Visible;
        if (!audio)
        {
            lmStudio.IsChecked = initial.LmStudio;
            var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            void Preset(string name, int port)
            {
                var button = new Button { Content = name };
                button.Click += (_, _) =>
                {
                    lmStudio.IsChecked = name == "LM Studio";
                    url.Text = $"http://127.0.0.1:{port}/v1";
                    model.Text = key.Password = "";
                    clear.IsChecked = initial.EncryptedKey != null;
                    Feedback("已填入本机地址，可修改端口。请刷新模型或手动填写模型名。");
                };
                presets.Children.Add(button);
            }
            Preset("Ollama", 11434);
            Preset("LM Studio", 1234);
            Fields.Children.Add(presets);
        }
        foreach (var child in new FrameworkElement[] { url, lmStudio, model, choices, key, clear }) Fields.Children.Add(child);
        lmStudio.Click += (_, _) =>
        {
            choices.ItemsSource = null;
            choices.Visibility = Visibility.Collapsed;
            ResetStatus();
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(test);
        row.Children.Add(refresh);
        Fields.Children.Add(row);
        Fields.Children.Add(status);
        Fields.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = PluginUi.Brush("Subtle"),
            Text = audio ? "测试只发送短静音样本。正式转写会先确认音频与热词。" : "测试只发送固定短句。生成摘要前单独确认文字范围。" });
        enabled.Toggled += (_, _) => { Cancel(); ShowFields(); };
        clear.Checked += (_, _) => { key.Password = ""; ResetStatus(); };
        clear.Unchecked += (_, _) => ResetStatus();
        key.PasswordChanged += (_, _) => ResetStatus();
        model.TextChanged += (_, _) => ResetStatus();
        url.TextChanged += (_, _) =>
        {
            key.Password = "";
            choices.ItemsSource = null;
            choices.Visibility = Visibility.Collapsed;
            ResetStatus();
            ShowFields();
        };
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedItem is string name) model.Text = name;
            else if (choices.SelectedItem is ModelClient.LocalChatModel chat) model.Text = chat.Id;
        };
        refresh.Click += async (_, _) => await ProbeAsync(true);
        test.Click += async (_, _) => await ProbeAsync(false);
        ShowFields();
    }

    private void ShowFields()
    {
        Fields.Visibility = enabled.IsOn ? Visibility.Visible : Visibility.Collapsed;
        refresh.Visibility = Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri) && ModelSettings.IsLocalEndpoint(uri)
            ? Visibility.Visible : Visibility.Collapsed;
        lmStudio.Visibility = kind == ModelMode.Chat ? refresh.Visibility : Visibility.Collapsed;
    }

    private ModelSettings Draft(bool requireModel) => initial.Request(kind).EditService(kind, url.Text, model.Text, key.Password,
        clear.IsChecked == true && key.Password.Length == 0, requireModel);

    internal ModelService Read()
    {
        if (pending != null) throw new InvalidOperationException("请先等待测试完成或取消测试。");
        if (!enabled.IsOn) return initial with { Enabled = false, EncryptedKey = clear.IsChecked == true ? null : initial.EncryptedKey };
        return Draft(true).Service(kind) with { LmStudio = UseLmStudio };
    }

    private bool UseLmStudio => lmStudio.Visibility == Visibility.Visible && lmStudio.IsChecked == true;

    internal void Cancel() => pending?.Cancel();
    private void ResetStatus()
    {
        Cancel();
        status.Visibility = Visibility.Collapsed;
    }
    private void Feedback(string message, bool error = false)
    {
        status.Foreground = PluginUi.Brush(error ? "Danger" : "Subtle");
        status.Text = message;
        status.Visibility = Visibility.Visible;
    }

    private async Task ProbeAsync(bool list)
    {
        if (pending != null) { Cancel(); return; }
        using var cts = pending = new();
        refresh.IsEnabled = false;
        test.Content = "取消测试";
        Feedback(list ? "正在读取模型…" : "正在测试连接…");
        try
        {
            var client = new ModelClient(Draft(!list));
            if (list && UseLmStudio)
            {
                var models = await client.ListLmStudioAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                choices.ItemsSource = models;
                choices.Visibility = models.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                int loaded = models.Count(m => m.Loaded);
                Feedback(models.Length == 0 ? "LM Studio 已启动，尚无对话模型。请先下载或导入模型。" :
                    loaded == 0 ? $"已找到 {models.Length} 个对话模型，当前均未加载。请先加载或开启按需加载。" :
                    $"已加载 {loaded} 个对话实例，请选择或手动填写。");
            }
            else if (list)
            {
                var names = await client.ListModelsAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                choices.ItemsSource = names;
                choices.Visibility = names.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                Feedback(names.Length == 0 ? "服务已启动，尚无可用模型。请加载模型或手动填写名称。" : $"找到 {names.Length} 个模型，请选择或手动填写。");
            }
            else
            {
                await client.TestAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                Feedback("连接成功，接口响应正常。");
            }
        }
        catch (OperationCanceledException) { Feedback("已取消"); }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            if (list) { choices.ItemsSource = null; choices.Visibility = Visibility.Collapsed; }
            Feedback(e.Message, true);
        }
        finally
        {
            pending = null;
            refresh.IsEnabled = true;
            test.Content = "测试连接";
        }
    }
}
