using CallJot.Settings;
using CallJot.Storage;
using CallJot.Transcription;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Plugins;

internal sealed class AIPlugin : IAiPlugin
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
    }

    public void SetFiles(RecordingFile[] files) => workspace.SetFiles(files);

    public Task ConfigureAsync() => RunAsync("AI 设置未保存", async token =>
    {
        var editor = new ModelDialog(settings);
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
        var chooser = new ModelLibraryDialog(models);
        var decision = await ShowAsync(chooser, token);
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

    public Task TranscribeAsync(RecordingFile file) => RunAsync("转写失败", async token =>
    {
        if (!file.Playable || file.Format is not ("WAV" or "MP3" or "M4A" or "MP4" or "WMV"))
            throw new InvalidDataException("请选择可播放的 WAV、MP3、M4A、MP4 或 WMV 文件。");
        workspace.Select(file);
        var selected = NetworkPolicy.Offline ? settings with { Mode = ModelMode.Local } : settings;
        string prompt = workspace.Prompt;
        IReadOnlyList<TimeSpan>? bookmarks = null;
        workspace.Status("");
        if (selected.Mode != ModelMode.Local)
        {
            bool audio = selected.Mode == ModelMode.Audio;
            string details = "将发送降采样后的音频，视频只提取音轨。";
            if (!audio)
            {
                details = $"音频留在本机。将发送完整转写和「{selected.ActivePreset}」模板。";
                try
                {
                    bookmarks = services.LoadHistory(file, file.Length!.Value).Bookmarks;
                    if (bookmarks.Count > 0) details += $"将附上 {bookmarks.Count} 个重点标记的时间，标出最接近的转写片段。";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    details += "无法读取重点标记，本次不附带标记。";
                }
            }
            var consent = new ContentDialog
            {
                Title = audio ? "发送音频进行转写？" : "发送转写文字供 AI 整理？",
                Content = $"{file.Name}\n\n{selected.Model}\n{selected.Endpoint().AbsoluteUri}\n\n" +
                    details + (prompt.Length > 0 ? "将一并发送提示词。" : "") +
                    "请确认服务可信且已获分享授权。",
                PrimaryButtonText = audio ? "发送音频" : "发送文字",
                SecondaryButtonText = "仅本地转写", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            var decision = await ShowAsync(consent, token);
            if (decision == ContentDialogResult.None) return;
            if (decision == ContentDialogResult.Secondary)
            {
                if (!audio) prompt = "";
                selected = new();
            }
        }

        string text;
        if (selected.Mode == ModelMode.Audio)
        {
            string waiting = $"{selected.Model} · 正在转写…";
            workspace.Status(waiting);
            var progress = ProgressFor<int>(token, value =>
            {
                if (value == 100) workspace.Status(waiting);
                else workspace.Status($"正在提取音频 · {value}%", value);
            });
            text = await new ModelClient(selected).TranscribeAsync(file.Path, token, prompt, progress);
        }
        else
        {
            var model = models.Selected;
            if ((models.Find(model) == null || models.IsInvalid(model)) && !await ChooseModelAsync(token)) return;
            string label = $"Whisper {models.Selected.Name}";
            workspace.Status($"{label} · 本地转写中…");
            var progress = ProgressFor<int>(token, value =>
            {
                if (value > 0) workspace.Status($"{label} · 本地转写 · {value}%", value);
            });
            string? hint = selected.Mode == ModelMode.Local ? prompt : null;
            text = await Task.Run(() => new LocalTranscriber(models).TranscribeAsync(file.Path, progress, token, hint), token);
        }
        stage++;
        token.ThrowIfCancellationRequested();
        workspace.ShowResult(file, text);
        if (text.Length > 0) await services.SaveTextAsync(file, text, null);
        if (text.Length > 0 && selected.Mode == ModelMode.Chat)
        {
            workspace.Status($"{selected.Model} · 正在整理文字…");
            try
            {
                var updates = ProgressFor<string>(token, workspace.AppendSummary);
                var summary = await new ModelClient(selected).SummarizeAsync(text, token, prompt, updates, bookmarks);
                token.ThrowIfCancellationRequested();
                workspace.ShowResult(file, $"{selected.ActivePreset}\r\n{summary}\r\n\r\n转写原文\r\n{text}");
                await services.SaveTextAsync(file, text, summary);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                workspace.Status("已取消整理，已保留本地转写");
                return;
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or TimeoutException)
            {
                workspace.Status("整理失败，已保留本地转写 · " + e.Message, error: true);
                return;
            }
            finally
            {
                stage++;
                workspace.ClearSummaryPreview();
            }
        }
        workspace.Status(text.Length == 0 ? "未识别到语音" : "转写完成，请核对原音");
    });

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
        if (showProgress) workspace.SetBusy(true);
        try { await run(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { workspace.Status("已取消"); }
        catch (OperationCanceledException) { workspace.Status("请求超时，请稍后重试", error: true); }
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
            if (showProgress) workspace.SetBusy(false);
            RefreshModel();
        }
    }

    private void Cancel()
    {
        current?.Cancel();
        dialog?.Hide();
    }

    public Task ShutdownAsync()
    {
        shuttingDown = true;
        Cancel();
        return completion;
    }
}
