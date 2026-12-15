using CallJot.Playback;
using CallJot.Settings;
using CallJot.Shell;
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
    private bool invalidModel;
    private int stage;

    public FrameworkElement View => workspace.View;

    public void Initialize(Window owner, ModelSettings settings, Func<ModelSettings, Task> save,
        Action<string> notify, Action openLibrary)
    {
        shuttingDown = false;
        this.owner = owner;
        this.settings = settings;
        this.save = save;
        this.notify = notify;
        workspace = new(ConfigureAsync, ManageModelAsync, openLibrary, TranscribeAsync, Cancel, notify, owner);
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

    private void RefreshModel() => workspace.SetModelStatus(WhisperModel.Find() != null, invalidModel);

    private Task ManageModelAsync() => RunAsync("模型操作失败", async token =>
    {
        if (WhisperModel.Find() == null || invalidModel)
        {
            await EnsureModelAsync(token);
            return;
        }
        workspace.Status("正在校验 Whisper Base…");
        invalidModel = !await WhisperModel.VerifyAsync(token);
        workspace.Status(invalidModel ? "模型校验失败，请重新下载" : "模型校验通过", error: invalidModel);
    });

    private async Task<bool> EnsureModelAsync(CancellationToken token)
    {
        if (WhisperModel.Find() != null && !invalidModel) return true;
        var source = new ComboBox { Header = "模型来源", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Hugging Face 官方", "国内镜像 · hf-mirror.com（第三方）" }, SelectedIndex = 0 };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "Whisper Base · 141 MiB · SHA-256 校验", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(source);
        var confirm = new ContentDialog
        {
            Title = "安装本地转写模型", Content = panel,
            PrimaryButtonText = "下载", SecondaryButtonText = "导入本地文件", CloseButtonText = "取消"
        };
        var decision = await ShowAsync(confirm, token);
        if (decision == ContentDialogResult.None) return false;
        string? local = null;
        bool mirror = source.SelectedIndex == 1;
        if (decision == ContentDialogResult.Secondary)
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".bin");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            local = (await picker.PickSingleFileAsync())?.Path;
            if (local == null) return false;
        }
        workspace.Status(local != null ? "正在导入…" : mirror ? "正在连接国内镜像…" : "正在连接 Hugging Face…");
        var progress = ProgressFor<long>(token, bytes =>
        {
            long mib = bytes / (1024 * 1024);
            workspace.Status($"{(local == null ? "正在下载" : "正在导入")} · {mib} / 141 MiB", (int)Math.Min(99, mib * 100 / 141));
        });
        await Task.Run(() => local != null ? WhisperModel.ImportAsync(local, progress, token) : WhisperModel.DownloadAsync(progress, token, mirror), token);
        stage++;
        token.ThrowIfCancellationRequested();
        invalidModel = false;
        RefreshModel();
        workspace.Status("本地模型已就绪");
        return true;
    }

    public Task TranscribeAsync(RecordingFile file) => RunAsync("转写失败", async token =>
    {
        if (!file.Playable || file.Format is not ("WAV" or "MP3" or "M4A" or "MP4" or "WMV"))
            throw new InvalidDataException("请选择可播放的 WAV、MP3、M4A、MP4 或 WMV 文件。");
        workspace.Select(file);
        var selected = settings;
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
                    bookmarks = PlaybackHistory.Load(file.Path, file.Length!.Value).Bookmarks;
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
            if (!await EnsureModelAsync(token)) return;
            workspace.Status("本地转写中…");
            var progress = ProgressFor<int>(token, value =>
            {
                if (value > 0) workspace.Status($"本地转写 · {value}%", value);
            });
            string? hint = selected.Mode == ModelMode.Local ? prompt : null;
            text = await Task.Run(() => new LocalTranscriber().TranscribeAsync(file.Path, progress, token, hint), token);
        }
        stage++;
        token.ThrowIfCancellationRequested();
        workspace.ShowResult(file, text);
        if (text.Length > 0 && selected.Mode == ModelMode.Chat)
        {
            workspace.Status($"{selected.Model} · 正在整理文字…");
            try
            {
                var updates = ProgressFor<string>(token, workspace.AppendSummary);
                var summary = await new ModelClient(selected).SummarizeAsync(text, token, prompt, updates, bookmarks);
                token.ThrowIfCancellationRequested();
                workspace.ShowResult(file, $"{selected.ActivePreset}\r\n{summary}\r\n\r\n转写原文\r\n{text}");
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
        Appearance.Changed += UpdateTheme;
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
            Appearance.Changed -= UpdateTheme;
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
