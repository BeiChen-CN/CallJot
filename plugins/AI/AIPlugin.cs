using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed partial class AIPlugin : IAiPlugin, IAutomaticTranscriber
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
    private int stage;

    public AIPlugin(IPluginServices services)
    {
        this.services = services;
        models = new(services.DataDirectory, AppContext.BaseDirectory);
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
        var editor = new ModelDialog(settings, owner);
        if (await ShowAsync(editor, token) != ContentDialogResult.Primary) return;
        await save(editor.Value);
        settings = editor.Value;
        workspace.SetMode(settings);
        notify("AI 设置已保存");
    }, showProgress: false);

    private void RefreshModel()
    {
        var model = models.Selected;
        workspace.SetModelStatus(model, models.Find(model) != null, models.IsInvalid(model));
    }

    private Task ManageModelAsync() => RunAsync("模型操作失败", token => ChooseModelAsync(token));

    private async Task<bool> ChooseModelAsync(CancellationToken token)
    {
        var hardware = await Task.Run(models.Hardware, token);
        var chooser = new ModelLibraryDialog(models, hardware);
        var decision = await ShowAsync(chooser, token);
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
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".bin");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            local = (await picker.PickSingleFileAsync().AsTask(token))?.Path;
            if (local == null) return false;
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
        stage++;
        token.ThrowIfCancellationRequested();
        RefreshModel();
        workspace.Status($"{label} 校验通过，已设为本地转写模型");
        return true;
    }

    private async Task<ContentDialogResult> ShowAsync(ContentDialog popup, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = (FrameworkElement)owner.Content;
        popup.XamlRoot = root.XamlRoot;
        void UpdateTheme() => popup.RequestedTheme = root.RequestedTheme;
        UpdateTheme();
        services.AppearanceChanged += UpdateTheme;
        dialog = popup;
        try
        {
            var result = await popup.ShowAsync();
            token.ThrowIfCancellationRequested();
            return result;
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
            workspace.SetBusy(false);
            RefreshModel();
            if (queue.HasWork && !shuttingDown) _ = RunAsync("转写失败", DrainAsync);
        }
    }

    private void Cancel()
    {
        current?.Cancel();
        dialog?.Hide();
        try { queue.CancelQueued(); }
        catch (IOException e) { if (!shuttingDown) notify(e.Message); }
    }

    public Task ShutdownAsync()
    {
        shuttingDown = true;
        Cancel();
        return completion;
    }
}
