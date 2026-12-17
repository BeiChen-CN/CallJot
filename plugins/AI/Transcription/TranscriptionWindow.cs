using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace CallJot.Transcription;

// The workspace lives in the host's AI tab, so navigating away keeps the job and result alive.
internal sealed class TranscriptionWindow
{
    private readonly TextBlock mode = Heading();
    private readonly TextBlock privacy = Hint();
    private readonly TextBlock model = Hint();
    private readonly ComboBox files = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        PlaceholderText = "暂无可转写的文件"
    };
    private readonly TextBox prompt = new() { TextWrapping = TextWrapping.Wrap, MaxHeight = 90 };
    private readonly TextBlock status = Hint();
    private readonly ProgressBar progress = new() { Foreground = PluginUi.Brush("Accent"), Visibility = Visibility.Collapsed };
    private readonly TextBlock source = Hint();
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 15 };
    private readonly ScrollViewer preview = new()
    {
        Visibility = Visibility.Collapsed, MaxHeight = 220, Padding = new(14, 10, 14, 10),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled
    };
    private readonly TextBox result = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, IsReadOnly = true, Padding = new(14, 10, 14, 10),
        MinHeight = 158, MaxHeight = 400, FontSize = 15, CornerRadius = new(8),
        PlaceholderText = "转写完成后，文字会显示在这里。"
    };
    private readonly Button copy = new() { Content = "复制", IsEnabled = false };
    private readonly Button export = new() { Content = "导出 TXT", IsEnabled = false };
    private readonly Button configure = new() { Content = "AI 设置" };
    private readonly Button manage = new();
    private readonly Button batch = new() { Content = "批量转写" };
    private readonly Button benchmark = new() { Content = "本机评测" };
    internal event Func<RecordingFile, Task>? BenchmarkRequested;
    private readonly Button pause = new() { Content = "暂停", Visibility = Visibility.Collapsed };
    internal event Action? PauseRequested;
    internal bool Pausable => pause.Visibility == Visibility.Visible;
    internal void PauseState(TranscriptionControl? control)
    {
        pause.Visibility = control == null ? Visibility.Collapsed : Visibility.Visible;
        pause.Content = control?.Manual == true ? "继续" : "暂停";
        if (control != null) Status(control.Recording ? "录制优先 · 等待录制结束" : control.Manual ? "暂停中 · 保留当前进度" : "正在转写…");
    }
    internal void Draft(string file, string text)
    {
        preview.Visibility = Visibility.Visible;
        summary.Text = $"临时转写 · {file}\n{text}";
    }
    private readonly Button versions = new() { Content = "历史版本", IsEnabled = false };
    private readonly Button review = new() { Content = "逐字稿", IsEnabled = false };
    private RecordingFile? displayedFile;
    private Guid? displayedVersion;
    private readonly ComboBox jobs = new() { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "暂无任务" };
    private readonly Button retry = new() { Content = "重试", IsEnabled = false };
    private readonly Button resume = new() { Content = "恢复任务", Visibility = Visibility.Collapsed };
    internal event Func<Task>? ResumeRequested;
    private readonly TextBlock jobNote = Hint();
    private TranscriptJob[] tasks = [];
    private IReadOnlyDictionary<Guid, RecordingFile> taskFiles = new Dictionary<Guid, RecordingFile>();
    internal event Func<Task>? BatchRequested;
    internal event Func<Task>? OrderRequested;
    internal event Func<RecordingFile, Task>? VersionsRequested;
    internal event Func<TranscriptJob, Task>? RetryRequested;
    private readonly Button start = new() { Content = "开始转写", IsEnabled = false, Style = PluginUi.Style("AccentButtonStyle") };
    private readonly Button cancel = new() { Content = "取消", Visibility = Visibility.Collapsed };
    private RecordingFile[] recent = [];
    private bool busy;
    private string? outputFile;

    internal FrameworkElement View { get; }
    internal string Prompt => prompt.Text.Trim();
    private RecordingFile? Selected => files.SelectedIndex >= 0 && files.SelectedIndex < recent.Length ? recent[files.SelectedIndex] : null;

    internal TranscriptionWindow(Func<Task> settings, Func<Task> manageModel, Action openLibrary,
        Func<RecordingFile, Task> transcribe, Action cancelJob, Action<string> notify, Window owner, IPluginServices services)
    {
        var heading = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        mode.Foreground = PluginUi.Brush("TimerInk");
        mode.TextTrimming = TextTrimming.CharacterEllipsis;
        heading.Children.Add(mode);
        heading.Children.Add(privacy);
        var modelPanel = new StackPanel { Spacing = 12 };
        var banner = new Grid { ColumnSpacing = 12 };
        banner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        banner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        banner.Children.Add(new Border
        {
            Width = 42, Height = 42, CornerRadius = new(12), Background = PluginUi.Brush("Mint"),
            Child = new FontIcon { Glyph = "\uE720", FontSize = 20, Foreground = PluginUi.Brush("Accent") }
        });
        Grid.SetColumn(heading, 1);
        banner.Children.Add(heading);
        modelPanel.Children.Add(Row(banner, configure));
        modelPanel.Children.Add(new Border { Height = 1, Background = PluginUi.Brush("Line") });
        modelPanel.Children.Add(Row(model, benchmark, manage));
        benchmark.Click += async (_, _) => { if (Selected is { } file && BenchmarkRequested != null) await BenchmarkRequested(file); };
        var modelCard = Card(modelPanel);
        modelCard.Background = PluginUi.Brush("StudioFill");

        var library = new Button { Content = "打开录制库", Style = PluginUi.Style("QuietButton") };
        var inputs = new StackPanel { Spacing = 10 };
        inputs.Children.Add(Row(Heading("最近文件"), batch, library));
        inputs.Children.Add(files);
        inputs.Children.Add(prompt);
        inputs.Children.Add(Row(status, start, pause, cancel));
        pause.Click += (_, _) => PauseRequested?.Invoke();
        inputs.Children.Add(progress);
        var output = new StackPanel { Spacing = 10 };
        output.Children.Add(Row(Heading("转写结果"), review, versions, copy, export));
        review.Click += (_, _) =>
        {
            if (displayedFile != null && services is ITranscriptViewer viewer) viewer.OpenTranscript(displayedFile, displayedVersion);
        };
        source.TextTrimming = TextTrimming.CharacterEllipsis;
        source.TextWrapping = TextWrapping.NoWrap;
        source.Visibility = Visibility.Collapsed;
        output.Children.Add(source);
        preview.Content = summary;
        AutomationProperties.SetName(preview, "正在生成的摘要");
        output.Children.Add(preview);
        output.Children.Add(result);
        var page = new StackPanel { Spacing = 14, Padding = new(0, 0, 10, 12) };
        page.Children.Add(modelCard);
        page.Children.Add(Card(inputs));
        var queue = new StackPanel { Spacing = 6 };
        queue.Children.Add(Heading("任务中心"));
        var order = new Button { Content = "调整顺序" };
        order.Click += async (_, _) => { if (OrderRequested != null) await OrderRequested(); };
        resume.Click += async (_, _) => { if (ResumeRequested != null) await ResumeRequested(); };
        queue.Children.Add(Row(jobs, resume, order, retry));
        queue.Children.Add(jobNote);
        page.Children.Add(Card(queue));
        AutomationProperties.SetName(jobs, "转写任务");
        jobs.SelectionChanged += (_, _) => UpdateTask();
        batch.Click += async (_, _) => { if (BatchRequested != null) await BatchRequested(); };
        versions.Click += async (_, _) => { if (Selected is { } file && VersionsRequested != null) await VersionsRequested(file); };
        retry.Click += async (_, _) =>
        {
            if (jobs.SelectedIndex >= 0 && RetryRequested != null) await RetryRequested(tasks[jobs.SelectedIndex]);
        };
        page.Children.Add(Card(output));
        View = new ScrollViewer
        {
            Content = page, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(files, "最近文件");
        AutomationProperties.SetName(prompt, "提示词，可选");
        AutomationProperties.SetName(result, "转写结果");
        AutomationProperties.SetName(progress, "当前进度");
        ScrollViewer.SetVerticalScrollBarVisibility(result, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(prompt, ScrollBarVisibility.Auto);
        files.SelectionChanged += (_, _) =>
        {
            benchmark.IsEnabled = start.IsEnabled = versions.IsEnabled = !busy && Selected != null;
            ToolTipService.SetToolTip(files, Selected?.Path);
        };
        configure.Click += async (_, _) => await settings();
        manage.Click += async (_, _) => await manageModel();
        library.Click += (_, _) => openLibrary();
        start.Click += async (_, _) => { if (Selected is { } file) await transcribe(file); };
        cancel.Click += (_, _) => cancelJob();
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(result.Text);
                Clipboard.SetContent(data);
                services.CopySuccess(copy);
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                notify("无法复制 · " + e.Message);
            }
        };
        export.Click += async (_, _) =>
        {
            var access = PluginAccess.Capture(services);
            var text = result.Text;
            var file = displayedFile;
            try
            {
                var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(outputFile) };
                picker.FileTypeChoices.Add("文本文档", new List<string> { ".txt" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                if (await picker.PickSaveFileAsync() is not { } target || !access.Active || file == null || displayedFile != file) return;
                NetworkPolicy.RequireLocal(target.Path);
                await File.WriteAllTextAsync(target.Path, text);
                notify("已保存到 " + target.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                notify("无法保存 · " + e.Message);
            }
        };
    }

    private static string StateName(JobState state) => state switch
    {
        JobState.Queued => "排队中", JobState.Running => "转写中", JobState.Waiting => "等待处理",
        JobState.Cancelled => "已取消", JobState.Failed => "失败", JobState.Complete => "已完成",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    internal void SetJobs(IEnumerable<TranscriptJob> values, IReadOnlyDictionary<Guid, RecordingFile> available)
    {
        taskFiles = available;
        var previous = jobs.SelectedIndex >= 0 && jobs.SelectedIndex < tasks.Length ? tasks[jobs.SelectedIndex].Id : Guid.Empty;
        if (displayedFile != null && !available.ContainsKey(displayedFile.MediaId))
        {
            displayedFile = null;
            displayedVersion = null;
            outputFile = null;
            review.IsEnabled = copy.IsEnabled = export.IsEnabled = false;
            source.Text = result.Text = "";
            source.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(source, null);
        }
        tasks = values.Where(t => available.ContainsKey(t.MediaId)).ToArray();
        resume.Visibility = tasks.Any(t => t.State == JobState.Waiting) ? Visibility.Visible : Visibility.Collapsed;
        jobs.ItemsSource = tasks.Select(t => $"{StateName(t.State)} · {t.Percent}%　{available[t.MediaId].Name}").ToArray();
        int index = Array.FindIndex(tasks, t => t.Id == previous);
        if (busy || index < 0)
        {
            int running = Array.FindIndex(tasks, t => t.State == JobState.Running);
            if (running >= 0) index = running;
        }
        jobs.SelectedIndex = tasks.Length == 0 ? -1 : Math.Max(index, 0);
        UpdateTask();
    }

    private void UpdateTask()
    {
        var task = jobs.SelectedIndex >= 0 && jobs.SelectedIndex < tasks.Length ? tasks[jobs.SelectedIndex] : null;
        retry.IsEnabled = !busy && task?.State is JobState.Cancelled or JobState.Failed or JobState.Waiting;
        jobNote.Text = task == null ? "" : $"{task.Created.ToLocalTime():MM-dd HH:mm} · {taskFiles[task.MediaId].Source} · {task.Model}" +
            (task.Automatic ? " · 自动本地" : "") + (task.Error == null ? "" : "\n" + task.Error);
        jobNote.Visibility = task == null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void SetFiles(RecordingFile[] recordings)
    {
        var selection = Selected;
        var next = recordings.Where(file => file.Playable).ToArray();
        if (next.AsSpan().SequenceEqual(recent)) return;
        recent = next;
        files.ItemsSource = next.Select(Label).ToArray();
        if (selection != null && recent.Any(file => SameFile(file, selection))) Select(selection);
        else files.SelectedIndex = recent.Length == 0 ? -1 : 0;
    }

    private static string Label(RecordingFile file) => $"{file.Duration}   ·   {file.Name}";
    private static bool SameFile(RecordingFile a, RecordingFile b) => a.MediaId == b.MediaId;

    internal void Select(RecordingFile file)
    {
        int index = Array.FindIndex(recent, item => SameFile(item, file));
        if (index < 0)
        {
            recent = [file, .. recent];
            files.ItemsSource = recent.Select(Label).ToArray();
            index = 0;
        }
        files.SelectedIndex = index;
    }

    internal void SetMode(ModelSettings settings)
    {
        var speech = settings.Service(ModelMode.Audio);
        var digest = settings.Service(ModelMode.Chat);
        mode.Text = speech.Enabled ? $"语音 · {speech.Model}" : "本地 Whisper";
        if (digest.Enabled) mode.Text += $"   /   摘要 · {digest.Model}";
        privacy.Text = speech.Enabled || digest.Enabled ? "每次调用服务前分别确认发送范围" : "音频和文字都留在本机";
        if (settings.Hotwords.Length != 0) privacy.Text += $" · {settings.Hotwords.Count(c => c == '\n') + 1} 个热词";
        if (settings.AutoTranscribe) privacy.Text += " · 自动本地转写";
        prompt.Text = "";
        prompt.PlaceholderText = digest.Enabled ? "本次摘要要求（可选） · 仅用于摘要" : "本次转写提示词（可选）";
    }

    internal void SetModelStatus(WhisperModel selected, bool installed, bool invalid)
    {
        string state = !installed ? "未下载" : invalid ? "校验失败" : "已安装";
        model.Text = $"Whisper {selected.Name}  ·  {selected.Size}  ·  {state}";
        manage.Content = installed ? "管理模型" : "下载模型";
    }

    internal void SetBusy(bool value)
    {
        busy = value;
        resume.IsEnabled = !busy;
        files.IsEnabled = prompt.IsEnabled = configure.IsEnabled = manage.IsEnabled = batch.IsEnabled = !value;
        benchmark.IsEnabled = start.IsEnabled = versions.IsEnabled = !value && Selected != null;
        UpdateTask();
        start.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        cancel.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        progress.IsIndeterminate = value;
        progress.Visibility = cancel.Visibility;
    }

    internal void Status(string message, int? percent = null, bool error = false)
    {
        status.Text = message;
        status.Foreground = PluginUi.Brush(error ? "Danger" : "Subtle");
        progress.IsIndeterminate = busy && percent == null;
        progress.Value = percent ?? 0;
    }

    internal void AppendSummary(string delta)
    {
        preview.Visibility = Visibility.Visible;
        summary.Inlines.Add(new Run { Text = delta });
    }

    internal void ClearSummaryPreview()
    {
        preview.Visibility = Visibility.Collapsed;
        summary.Inlines.Clear();
    }

    internal void ShowResult(RecordingFile file, string text, Guid? versionId = null)
    {
        displayedFile = file;
        displayedVersion = versionId;
        review.IsEnabled = versionId != null;
        outputFile = file.Name;
        source.Text = file.Name;
        source.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(source, file.Path);
        result.Text = text;
        result.PlaceholderText = text.Length == 0 ? "未识别到语音" : "";
        copy.IsEnabled = export.IsEnabled = text.Length != 0;
    }

    private static TextBlock Heading(string text = "") => new() { Text = text, Style = PluginUi.Style("SectionHeading") };
    private static TextBlock Hint() => new() { Style = PluginUi.Style("Hint"), TextWrapping = TextWrapping.Wrap };
    private static Border Card(UIElement content) => new() { Style = PluginUi.Style("Card"), Child = content, Padding = new(18, 14, 18, 14) };

    private static Grid Row(FrameworkElement content, params Button[] actions)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(content);
        foreach (var button in actions)
        {
            Grid.SetColumn(button, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(button);
        }
        return row;
    }
}
