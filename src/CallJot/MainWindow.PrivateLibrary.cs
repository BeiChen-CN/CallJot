using CallJot.Plugins;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private CancellationTokenSource? privateOperation;

    private bool PrivateReady()
    {
        if (shielded || exiting) return false;
        if (!HostBusy() && vaultWork.IsCompleted && candidateWork.IsCompleted && compressionWork.IsCompleted && clipExport == null &&
            grouping == null && reviewFlow == null && cloudWrite == null) return true;
        ShowError("请等待录制和后台任务结束后再操作加密库。");
        return false;
    }

    private async Task SealCallAsync(LibraryDatabase db, RecordingFile file)
    {
        if (!PrivateReady()) return;
        int generation = privacyGeneration;
        var files = await Task.Run(() => db.PreviewSeal(file));
        if (files.Any(f => current.Sessions.Any(s => string.Equals(s.Path, f.Path, StringComparison.OrdinalIgnoreCase))))
        {
            ShowError("请等通话结束后再移入加密库。");
            return;
        }
        if (!CanPresent(generation)) return;
        var pass = new PasswordBox { Header = "设置口令", PasswordRevealMode = PasswordRevealMode.Hidden };
        var again = new PasswordBox { Header = "再次输入口令", PasswordRevealMode = PasswordRevealMode.Hidden };
        var selection = new ScrollViewer { MaxHeight = 90, Content = LibraryText(string.Join('\n', files.Select(f => f.Path))) };
        var create = new ContentDialog
        {
            Title = "移入本机加密库", PrimaryButtonText = "下一步", CloseButtonText = "取消", IsPrimaryButtonEnabled = false,
            Content = new StackPanel { Width = 395, Spacing = 9, Children = {
                LibraryText($"本次通话共 {files.Length} 份媒体 · {RecordingFile.FormatSize(files.Sum(f => f.Bytes))}"), selection,
                LibraryText("加密后将移除以上原件和普通库中的文字、摘要、搜索索引及关联报告。已有导出、外部副本和旧备份不变。"),
                pass, again, LibraryText("至少 12 个字符。下步请另存恢复码。") } }
        };
        void Validate() => create.IsPrimaryButtonEnabled = pass.Password.Length >= 12 && !string.IsNullOrWhiteSpace(pass.Password) && pass.Password == again.Password;
        pass.PasswordChanged += (_, _) => Validate();
        again.PasswordChanged += (_, _) => Validate();
        if (await ShowDialogAsync(create) != ContentDialogResult.Primary || !CanPresent(generation)) return;
        string recovery = PrivateRecording.NewRecoveryCode();
        var code = new TextBox { Header = "恢复码 · 仅显示一次", Text = recovery, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas") };
        var saved = new CheckBox { Content = "我已将恢复码保存在其他安全位置" };
        var confirm = new ContentDialog
        {
            Title = "保存恢复码", PrimaryButtonText = "加密并移除原件", IsPrimaryButtonEnabled = false,
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close,
            Content = new StackPanel { Width = 395, Spacing = 12, Children = { code,
                LibraryText("口令和恢复码均可单独解密。两者同时丢失将无法恢复。请勿与加密文件放在一起。"),
                LibraryText("验证密文后才移除原件。此操作会关闭播放器和 AI 工作区。未采纳候选、任务记录和联系人关联不会迁移。"), saved } }
        };
        saved.Click += (_, _) => confirm.IsPrimaryButtonEnabled = saved.IsChecked == true;
        if (await ShowDialogAsync(confirm) != ContentDialogResult.Primary || !CanPresent(generation) || !PrivateReady()) return;
        string password = pass.Password;
        code.Text = pass.Password = again.Password = "";
        DetachPlayer();
        activeSearch?.Cancel();
        openRequest++;
        if (ai != null) await ReleasePlugin(ExtensionId.AI);
        if (!CanPresent(generation) || !PrivateReady()) return;
        bool complete = await RunPrivateAsync("正在加密并核验录制…", token => db.Seal(files, password, recovery, token));
        if (!complete || exiting) return;
        if (transcriptFile?.RecordingId == file.RecordingId)
        {
            transcriptFile = null;
            version = null;
            versions = [];
            timeline = null;
            realized.Clear();
            found.Clear();
            Sentences.ItemsSource = VersionPicker.ItemsSource = null;
            TranscriptTitle.Text = TranscriptMeta.Text = TranscriptSummary.Text = FindSentence.Text = "";
            ToolTipService.SetToolTip(TranscriptTitle, null);
        }
        listVersion++;
        Search.Text = "";
        SearchResults.ItemsSource = null;
        SetRecordings(Array.FindAll(recordings, f => f.RecordingId != file.RecordingId), false);
        if (!shielded) ShowError("已移入本机加密库 · 请单独备份密文和恢复码");
    }

    private async Task<bool> RunPrivateAsync(string status, Action<CancellationToken> run)
    {
        using var cancel = privateOperation = new CancellationTokenSource();
        ShowError(status);
        try
        {
            await WriteLibrary(() => Task.Run(() => run(cancel.Token), cancel.Token));
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (!shielded && !exiting) ShowError("加密库操作已取消");
            return false;
        }
        finally { privateOperation = null; }
    }

    private async Task PrivateLibraryAsync(LibraryDatabase db)
    {
        if (!PrivateReady()) return;
        int generation = privacyGeneration;
        var files = await Task.Run(db.PrivateFiles);
        if (!CanPresent(generation)) return;
        bool empty = files.Length == 0;
        var items = new ListView { MaxHeight = 235, ItemsSource = files.Select(f => $"{f.LastWriteTime:yyyy-MM-dd HH:mm} · {RecordingFile.FormatSize(f.Length)} · {f.Name[..Math.Min(10, f.Name.Length)]}").ToArray() };
        var choice = new ComboBox { Header = "操作", ItemsSource = new[] { "恢复明文副本", "备份所选密文" }, SelectedIndex = 0,
            Visibility = empty ? Visibility.Collapsed : Visibility.Visible, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = new ContentDialog
        {
            Title = "本机加密库", DefaultButton = ContentDialogButton.Close, PrimaryButtonText = empty ? "" : "继续", IsPrimaryButtonEnabled = false,
            SecondaryButtonText = "从文件恢复…", CloseButtonText = "关闭", Content = new StackPanel { Width = 395, Spacing = 10, Children = {
                LibraryText(empty ? "从录制的「更多文件操作」选择「移入本机加密库」。" : "仅显示加密时间、大小和文件编号。请选择一份密文。"),
                items, choice, LibraryText("备份密文无需解锁。恢复时需口令或恢复码，原密文会保留。") } }
        };
        items.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = items.SelectedIndex >= 0;
        var result = await ShowDialogAsync(dialog);
        if (result == ContentDialogResult.None || !CanPresent(generation) || result == ContentDialogResult.Primary && items.SelectedIndex < 0) return;
        string? path = result == ContentDialogResult.Secondary ? await PickFile(".cjseal") : files[items.SelectedIndex].FullName;
        if (path == null || !CanPresent(generation)) return;
        if (result == ContentDialogResult.Primary && choice.SelectedIndex == 1)
        {
            if (await PickFolder("在此处备份密文") is not { } folder || !CanPresent(generation)) return;
            string target = Path.Combine(folder, Path.GetFileName(path));
            if (await RunPrivateAsync("正在备份密文…", token => LibraryDatabase.CopyPrivate(path, target, token)) && CanPresent(generation))
                ShowError("已备份密文 · " + target);
            return;
        }
        var secret = new PasswordBox { Header = "口令或恢复码", PasswordRevealMode = PasswordRevealMode.Hidden };
        string destination = current.Settings.OutputDirectory;
        var unlock = new ContentDialog { Title = "恢复明文副本？", PrimaryButtonText = "解密并恢复", CloseButtonText = "取消", IsPrimaryButtonEnabled = false,
            Content = new StackPanel { Width = 390, Spacing = 10, Children = { secret,
                LibraryText($"将恢复到此目录的新子文件夹，并重新加入普通库和搜索结果。重复恢复会产生副本。\n{destination}") } } };
        secret.PasswordChanged += (_, _) => unlock.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(secret.Password);
        if (await ShowDialogAsync(unlock) != ContentDialogResult.Primary || !CanPresent(generation) || !PrivateReady()) return;
        string credential = secret.Password;
        secret.Password = "";
        if (await RunPrivateAsync("正在解密并验证…", token => db.RestorePrivate(path, destination, credential, token)) && !exiting)
        {
            ReloadList();
            if (!shielded) ShowError("已恢复明文副本 · 原密文仍保留");
        }
    }
}
