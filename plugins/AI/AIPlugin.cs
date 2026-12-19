using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed partial class AIPlugin : IAiPlugin, IAutomaticTranscriber, IBackgroundTranscriber, ILocalSpeechEngine, ILineAssistant, ISummaryGenerator, ISpeakerGrouping
{
    private Window owner = null!;
    private TranscriptionWindow workspace = null!;
    private ModelSettings settings = null!;
    private Func<ModelSettings, Task> save = null!;
    private Action<string> notify = null!;
    private ContentDialog? dialog;
    private CancellationTokenSource? current;
    private Task completion = Task.CompletedTask;
    private bool shuttingDown;
    private readonly IPluginServices services;
    private readonly ModelLibrary models;
    private readonly SherpaAsrEngine sherpa;
    private int stage;
    private readonly TranscriptionControl control = new();
    public event Action<RecordingFile, Guid>? Completed;
    public Task<Dictionary<Guid, string>> GroupAsync(RecordingFile file, TranscriptVersion version, CancellationToken token) =>
        Task.Run(() => SpeakerGroups.Analyze(file, version, token), token);
    public SpeechCapabilities? Negotiate(SpeechFeatures required) =>
        sherpa.Negotiate(required) ?? models.Negotiate(required);

    public Task RecognizeAsync(IAsyncEnumerable<float[]> mono16Khz, IProgress<string> display, CancellationToken token)
    {
        bool bilingual = settings.BilingualCaptions && models.Negotiate(SpeechFeatures.EnglishTranslation) != null;
        return new LocalTranscriber(models).CaptionAsync(mono16Khz, display, token, bilingual);
    }

    public Task<string> RecognizeIntervalAsync(RecordingFile file, TranscriptLine line, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (current != null || control.Recording || shuttingDown) throw new InvalidOperationException("请先等待当前录制或转写任务结束。");
        TranscriptQueue.VerifyFile(file);
        if (sherpa.Active != null && sherpa.RuntimeInstalled && sherpa.ModelInstalled(sherpa.Active))
            return Task.Run(() => sherpa.RecognizeIntervalAsync(file.Path, line, token), token);
        return Task.Run(() => new LocalTranscriber(models).RecognizeIntervalAsync(file.Path, line, token), token);
    }

    public async Task<string> SuggestAsync(RecordingFile file, TranscriptLine line, bool polish, CancellationToken token)
    {
        if (!polish) return await RecognizeIntervalAsync(file, line, token);
        if (current != null || control.Recording || shuttingDown) throw new InvalidOperationException("请先等待当前录制或转写任务结束。");
        var service = settings.Service(ModelMode.Chat);
        if (!service.Enabled) throw new InvalidOperationException("请先启用 AI 摘要服务。");
        var request = service.Request(ModelMode.Chat) with { SummaryPreset = "自定义", SummaryTemplates = new()
            { ["自定义"] = "仅润色这一句话，修正标点和口语赘词。不得修改人名、金额、否定词、时间及事实。只返回润色后的句子。" } };
        var endpoint = request.Endpoint();
        if (NetworkPolicy.Offline && !ModelSettings.IsLocalEndpoint(endpoint)) throw new InvalidOperationException("离线模式下无法使用远程润色。");
        var consent = new ContentDialog { Title = "发送本句进行润色？", PrimaryButtonText = "发送本句", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, Content = new ScrollViewer { MaxHeight = 310, Content = new TextBlock
                { TextWrapping = TextWrapping.Wrap, Text = $"{endpoint} · {request.Model}\n只发送以下句子，不含录音及批注。\n\n{line.Text}" } } };
        if (await ShowAsync(consent, token) != ContentDialogResult.Primary) return "";
        return await new ModelClient(request).SummarizeAsync(line.Text, token);
    }

    public async Task<SummaryRevision?> GenerateAsync(TranscriptVersion version, CancellationToken token)
    {
        if (current != null || control.Recording || shuttingDown) throw new InvalidOperationException("请等待当前录制或转写结束。");
        var service = settings.Service(ModelMode.Chat);
        if (!service.Enabled) throw new InvalidOperationException("请先在 AI 设置中启用摘要服务。");
        var endpoint = service.Request(ModelMode.Chat).Endpoint();
        if (NetworkPolicy.Offline && !ModelSettings.IsLocalEndpoint(endpoint)) throw new InvalidOperationException("完全离线模式不调用远程摘要。");
        var template = new ComboBox { Header = "摘要模板", ItemsSource = ModelSettings.Presets.Keys.ToArray(), SelectedItem = settings.ActivePreset };
        var dialog = new ContentDialog { Title = "发送本版本全文？", PrimaryButtonText = "发送并生成", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, Content = new StackPanel { Width = 360, Spacing = 10, Children = { template,
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{endpoint} · {service.Model}\n发送所选模板和本版本的转写全文，可能包含显示名。长文本将分段发送。" } } } };
        if (await ShowAsync(dialog, token) != ContentDialogResult.Primary || control.Recording || shuttingDown) return null;
        var selected = service.Request(ModelMode.Chat) with { SummaryPreset = (string)template.SelectedItem, SummaryTemplates = settings.SummaryTemplates, ContextTokens = settings.ContextTokens };
        var text = await LongSummary.GenerateAsync(new ModelClient(selected), selected, version.Text, token, null, null, null);
        return new(Guid.NewGuid(), version.Id, DateTimeOffset.UtcNow, selected.ActivePreset, selected.Model, text);
    }

    public void SetRecording(bool active)
    {
        control.Set(recording: active);
        if (workspace.Pausable) workspace.PauseState(control);
    }

    public AIPlugin(IPluginServices services)
    {
        this.services = services;
        models = new(services.DataDirectory, AppContext.BaseDirectory);
        sherpa = new(services.DataDirectory);
    }

    public FrameworkElement View => workspace.View;

    public void Initialize(Window owner, ModelSettings settings, Func<ModelSettings, Task> save,
        Action<string> notify, Action openLibrary)
    {
        shuttingDown = false;
        this.owner = owner;
        this.settings = settings;
        this.save = save;
        this.notify = notify;
        workspace = new(ConfigureAsync, ManageModelAsync, openLibrary, TranscribeAsync, Cancel, notify, owner, services);
        workspace.BenchmarkRequested += BenchmarkAsync;
        workspace.PauseRequested += () =>
        {
            control.Set(manual: !control.Manual);
            workspace.PauseState(control);
        };
        models.CudaReserveMiB = Math.Clamp(settings.CudaReserveMiB, 0, 131072);
        workspace.SetMode(settings);
        RefreshModel();
        InitializeQueue();
    }

    public void SetFiles(RecordingFile[] files)
    {
        available = files.Where(f => f.Playable).ToDictionary(f => f.MediaId);
        workspace.SetFiles(files);
        RefreshJobs();
    }

    public Task ConfigureAsync() => RunAsync("AI 设置未保存", async token =>
    {
        var editor = new ModelDialog(settings, owner, services);
        if (await ShowAsync(editor, token) != ContentDialogResult.Primary) return;
        await save(editor.Value);
        settings = editor.Value;
        models.CudaReserveMiB = Math.Clamp(settings.CudaReserveMiB, 0, 131072);
        workspace.SetMode(settings);
        notify("AI 设置已保存");
    }, showProgress: false);

    private void RefreshModel()
    {
        var model = models.Selected;
        workspace.SetModelStatus(model, models.Find(model) != null, models.IsInvalid(model));
    }

    private Task ManageModelAsync() => RunAsync("模型操作失败", token => ChooseModelAsync(token));

    private async Task SelectBackendAsync(CancellationToken token)
    {
        var preferred = models.Preferred;
        var options = new ComboBox { Header = "本机推理后端", ItemsSource = new[] { "CPU", "Vulkan", "CUDA 13" },
            SelectedIndex = Array.FindIndex(RuntimePackage.All, p => p == preferred) + 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 370 };
        var panel = new StackPanel { Spacing = 12, Children = { options, info } };
        var dialog = new ContentDialog { Title = "可选加速", Content = panel, CloseButtonText = "取消" };
        RuntimePackage? Selected() => options.SelectedIndex > 0 ? RuntimePackage.All[options.SelectedIndex - 1] : null;
        void Update()
        {
            var package = Selected();
            bool installed = package == null || package.Installed(models.DataDirectory);
            dialog.PrimaryButtonText = installed ? "使用此后端" : "从 NuGet 下载并启用";
            dialog.IsPrimaryButtonEnabled = installed || !NetworkPolicy.Offline;
            dialog.SecondaryButtonText = package == null ? "" : "导入本机包";
            info.Text = (package == null ? "无需扩展。" : $"Whisper.net.Runtime.{package.Id} 1.9.1 · {WhisperModel.FormatSize(package.Size)} · MIT\n" +
                (package.Name == "Vulkan" ? "需要支持 Vulkan 的显卡和驱动。" : "需要 NVIDIA 显卡和 CUDA Toolkit 13.0.1 或更高版本。")) +
                "\n更改在下次加载推理库时生效。若已转写过，请重启应用。加载失败时尝试 CPU。";
        }
        options.SelectionChanged += (_, _) => Update();
        Update();
        var decision = await ShowAsync(dialog, token);
        if (decision == ContentDialogResult.None) return;
        var selected = Selected();
        if (selected != null && (decision == ContentDialogResult.Secondary || !selected.Installed(models.DataDirectory)))
        {
            string? path = null;
            if (decision == ContentDialogResult.Secondary)
            {
                var access = PluginAccess.Capture(services);
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add(".nupkg");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                path = (await picker.PickSingleFileAsync().AsTask(token))?.Path;
                if (path == null || !access.Active) return;
            }
            workspace.SetBusy(true);
            var progress = ProgressFor<long>(token, value => workspace.Status($"校验加速包 · {WhisperModel.FormatSize(value)}", (int)(value * 100 / selected.Size)));
            await selected.InstallAsync(models.DataDirectory, path, progress, token);
        }
        models.SelectBackend(selected);
        workspace.Status("已选择 " + (selected?.Name ?? "CPU") + " · 已加载的推理库需重启后切换");
    }

    private async Task<bool> ChooseModelAsync(CancellationToken token)
    {
        var hardware = await Task.Run(models.Hardware, token);
        var chooser = new ModelLibraryDialog(models, hardware);
        var decision = await ShowAsync(chooser, token);
        if (chooser.ConfigureBackend)
        {
            await SelectBackendAsync(token);
            return false;
        }
        if (chooser.ConfigureChineseEngine)
        {
            await ConfigureChineseEngineAsync(token);
            return false;
        }
        if (chooser.Removing)
        {
            var selected = chooser.Model;
            var confirm = new ContentDialog { Title = $"移除 Whisper {selected.Name}？",
                Content = (selected == models.Selected ? "当前模型将被移除。下次转写前请确认可用模型。\n" : "") + models.Find(selected),
                PrimaryButtonText = "移除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await ShowAsync(confirm, token) == ContentDialogResult.Primary)
            {
                models.Remove(selected);
                RefreshModel();
                workspace.Status($"已移除 {selected.Name}");
            }
            return false;
        }
        if (decision == ContentDialogResult.None) return false;
        var model = chooser.Model;
        bool mirror = chooser.Mirror;
        bool download = decision == ContentDialogResult.Primary && chooser.Download;
        string? local = null;
        if (decision == ContentDialogResult.Secondary)
        {
            var access = PluginAccess.Capture(services);
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".bin");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            local = (await picker.PickSingleFileAsync().AsTask(token))?.Path;
            if (local == null || !access.Active) return false;
        }
        string action = local != null ? "正在导入" : download ? "正在下载" : "正在校验";
        string label = $"Whisper {model.Name}";
        string start = download ? (mirror ? "正在连接国内镜像" : "正在连接 Hugging Face") : action;
        workspace.Status($"{label} · {start}…");
        var progress = ProgressFor<long>(token, bytes =>
        {
            int percent = (int)Math.Min(99, bytes * 100 / model.Bytes);
            workspace.Status($"{action} {model.Name} · {WhisperModel.FormatSize(bytes)} / {model.Size} · {percent}%", percent);
        });
        await Task.Run(() => models.UseAsync(model, download, mirror, local, progress, token), token);
        sherpa.Select(null);
        stage++;
        token.ThrowIfCancellationRequested();
        RefreshModel();
        workspace.Status($"{label} 校验通过，已设为本地转写模型");
        return true;
    }

    private async Task ConfigureChineseEngineAsync(CancellationToken token)
    {
        var choices = new ComboBox { Header = "中文识别引擎（sherpa-onnx）", HorizontalAlignment = HorizontalAlignment.Stretch };
        choices.Items.Add("不使用（继续使用 Whisper）");
        foreach (var item in SherpaAsrModel.All)
            choices.Items.Add($"{item.Name} · {(sherpa.ModelInstalled(item) ? "已导入" : "未导入")}");
        choices.SelectedIndex = sherpa.Active is { } cur
            ? 1 + SherpaAsrModel.All.ToList().FindIndex(m => m.Id == cur.Id) : 0;
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 390 };
        var runtimeStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 390,
            Text = sherpa.RuntimeInstalled ? $"运行库已导入：{sherpa.RuntimeFolder}" : "未导入 sherpa-onnx-offline.exe 运行目录。" };
        var importRuntime = new Button { Content = "导入运行目录" };
        var importModel = new Button { Content = "导入模型目录" };
        var removeModel = new Button { Content = "移除所选模型" };
        bool pickRuntime = false, pickModel = false, doRemove = false;
        SherpaAsrModel? SelectedModel() => choices.SelectedIndex > 0 ? SherpaAsrModel.All[choices.SelectedIndex - 1] : null;
        void UpdateDetail()
        {
            var m = SelectedModel();
            importModel.IsEnabled = m != null;
            removeModel.IsEnabled = m != null && sherpa.ModelInstalled(m);
            detail.Text = m == null
                ? "使用内置 Whisper 进行本地转写与实时字幕。"
                : $"{m.Note}\n许可：{m.License}\n来源：{m.SourceUrl}\n状态：{(sherpa.ModelInstalled(m) ? "模型已校验导入" : "待导入 model.int8.onnx / model.onnx 与 tokens.txt")}";
        }
        choices.SelectionChanged += (_, _) => UpdateDetail();
        UpdateDetail();
        var dialog = new ContentDialog
        {
            Title = "中文识别引擎（SenseVoice / FunASR）",
            PrimaryButtonText = "启用所选引擎",
            CloseButtonText = "取消",
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 370,
                Children = { choices, detail, runtimeStatus, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { importRuntime, importModel, removeModel } } }
            }
        };
        importRuntime.Click += (_, _) => { pickRuntime = true; dialog.Hide(); };
        importModel.Click += (_, _) => { pickModel = true; dialog.Hide(); };
        removeModel.Click += (_, _) => { doRemove = true; dialog.Hide(); };
        var result = await ShowAsync(dialog, token);
        var chosen = SelectedModel();
        if (pickRuntime)
        {
            var access = PluginAccess.Capture(services);
            var folderPicker = new Windows.Storage.Pickers.FolderPicker();
            folderPicker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var picked = await folderPicker.PickSingleFolderAsync().AsTask(token);
            if (picked == null || !access.Active) return;
            await Task.Run(() => sherpa.ImportRuntime(picked.Path, token), token);
            workspace.Status("已导入并校验 sherpa-onnx 运行目录");
            return;
        }
        if (pickModel && chosen != null)
        {
            var access = PluginAccess.Capture(services);
            var folderPicker = new Windows.Storage.Pickers.FolderPicker();
            folderPicker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var picked = await folderPicker.PickSingleFolderAsync().AsTask(token);
            if (picked == null || !access.Active) return;
            await Task.Run(() => sherpa.ImportModel(chosen, picked.Path, token), token);
            workspace.Status($"已导入并校验 {chosen.Name}");
            return;
        }
        if (doRemove && chosen != null)
        {
            sherpa.RemoveModel(chosen);
            workspace.Status($"已移除 {chosen.Name}");
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        if (chosen != null && (!sherpa.RuntimeInstalled || !sherpa.ModelInstalled(chosen)))
            throw new InvalidOperationException("请先导入 sherpa-onnx 运行目录和所选模型目录。");
        sherpa.Select(chosen);
        RefreshModel();
        workspace.Status(chosen == null ? "已切换回 Whisper 本地转写" : $"已启用中文识别引擎 · {chosen.Name}");
    }

    private async Task<ContentDialogResult> ShowAsync(ContentDialog popup, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = (FrameworkElement)owner.Content;
        var access = PluginAccess.Capture(services);
        if (!access.Active) return ContentDialogResult.None;
        popup.XamlRoot = root.XamlRoot;
        void UpdateTheme() => popup.RequestedTheme = root.RequestedTheme;
        UpdateTheme();
        services.AppearanceChanged += UpdateTheme;
        dialog = popup;
        try
        {
            var result = await popup.ShowAsync();
            token.ThrowIfCancellationRequested();
            return access.Active ? result : ContentDialogResult.None;
        }
        finally
        {
            dialog = null;
            services.AppearanceChanged -= UpdateTheme;
        }
    }

    private IProgress<T> ProgressFor<T>(CancellationToken token, Action<T> update)
    {
        int expectedStage = stage;
        return new Progress<T>(value =>
        {
            if (stage == expectedStage && !token.IsCancellationRequested) update(value);
        });
    }

    private Task RunAsync(string failure, Func<CancellationToken, Task> run, bool showProgress = true)
    {
        if (shuttingDown) return Task.CompletedTask;
        if (current != null)
        {
            notify("请先完成或取消当前 AI 任务");
            return Task.CompletedTask;
        }
        return completion = ExecuteAsync(failure, run, showProgress);
    }

    private async Task ExecuteAsync(string failure, Func<CancellationToken, Task> run, bool showProgress)
    {
        using var cancellation = new CancellationTokenSource();
        current = cancellation;
        await Task.Yield();
        if (showProgress) workspace.SetBusy(true);
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            await run(cancellation.Token);
            if (queue.HasWork && !shuttingDown) await DrainAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { workspace.Status("已取消"); }
        catch (OperationCanceledException) { workspace.Status(NetworkPolicy.Offline ? "已切换为完全离线，已取消远程请求" : "请求已取消", error: true); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or NotSupportedException or TimeoutException or FormatException or
            HttpRequestException or System.Runtime.InteropServices.COMException or System.Security.Cryptography.CryptographicException or
            Whisper.net.WhisperModelLoadException or Whisper.net.WhisperProcessingException or DllNotFoundException or
            EntryPointNotFoundException or BadImageFormatException)
        {
            string message = failure + " · " + error.Message;
            workspace.Status(message, error: true);
            if (!shuttingDown) notify(message);
        }
        finally
        {
            stage++;
            current = null;
            control.Set(manual: false);
            workspace.PauseState(null);
            workspace.ClearSummaryPreview();
            workspace.SetBusy(false);
            RefreshModel();
            if (queue.HasWork && !shuttingDown) _ = RunAsync("转写失败", DrainAsync);
        }
    }

    private void Cancel()
    {
        current?.Cancel();
        dialog?.Hide();
        try { queue.StopQueued(shuttingDown); }
        catch (IOException e) { if (!shuttingDown) notify(e.Message); }
    }

    public Task ShutdownAsync()
    {
        shuttingDown = true;
        Cancel();
        return completion;
    }
}
