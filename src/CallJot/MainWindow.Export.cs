using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace CallJot;

public sealed partial class MainWindow
{
    private Task vaultWork = Task.CompletedTask;

    private static ExportDocument Draft(LibraryDatabase? db, RecordingFile file, TranscriptVersion selected, string format, ExportOptions options)
    {
        if (db == null || !options.IncludeBookmarks || format is ".srt" or ".vtt")
            return TranscriptExport.Prepare(file, selected, format, options);
        file = file with { Bookmarks = db.LoadHistory(file.MediaId).Bookmarks };
        return TranscriptExport.Prepare(file, selected, format, options, options.IncludeNotes ? db.BookmarkNotes(file.MediaId) : null,
            time => db.BookmarkImage(file.MediaId, time).Image);
    }

    private async Task ArchiveAfterAsync(Task prior, LibraryDatabase db, VaultSettings vault, RecordingFile file, Guid id)
    {
        await prior;
        try
        {
            await Task.Run(() =>
            {
                var draft = db.Versions(file.MediaId).Single(v => v.Id == id);
                var options = new ExportOptions { IncludeImages = vault.IncludeImages, MaskNumbers = vault.MaskNumbers };
                ReportWriter.Archive(vault, file, draft, Draft(db, file, draft, ".md", options));
            });
        }
        catch (Exception e) when (LibraryError(e) || e is TimeoutException)
        {
            if (!exiting && !shielded) ShowError("自动归档失败，可从逐字稿重新导出 · " + e.Message);
        }
    }

    private async Task ConfigureVaultAsync()
    {
        var prior = current.Settings.Vault;
        var folder = LibraryText(prior.Folder.Length == 0 ? "尚未选择本地目录" : prior.Folder);
        string destination = prior.Folder;
        var pick = new Button { Content = "选择笔记库目录" };
        var template = new TextBox { Header = "目录与笔记名称", Text = prior.Template, MaxLength = 70 };
        var enable = new CheckBox { Content = "每次完成转写后自动归档 Markdown", IsChecked = prior.Enabled };
        var images = new CheckBox { Content = "附上书签截图（不会遮蔽画面内容）", IsChecked = prior.IncludeImages };
        var redact = new CheckBox { Content = "遮蔽常见手机号、身份证和银行卡号", IsChecked = prior.MaskNumbers };
        var message = LibraryText("可用 {日期}、{时间}、{来源}。重名时另存，保留原笔记。笔记库如有同步服务，文件可能离开本机。");
        var panel = new StackPanel { Width = 380, Spacing = 10, Children = { enable, pick, folder, template, redact, images, message } };
        var dialog = new ContentDialog { Title = "本地笔记库", Content = new ScrollViewer { Content = panel, MaxHeight = 440 },
            PrimaryButtonText = "保存", CloseButtonText = "取消" };
        pick.Click += async (_, _) =>
        {
            try
            {
                if (await PickFolder("使用此笔记库") is { } path) folder.Text = destination = path;
            }
            catch (Exception e) when (LibraryError(e)) { message.Text = e.Message; }
        };
        VaultSettings Values() => new() { Enabled = enable.IsChecked == true, Folder = destination, Template = template.Text.Trim(),
            IncludeImages = images.IsChecked == true, MaskNumbers = redact.IsChecked == true };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var settings = Values();
            if (settings.Valid && (!settings.Enabled || Directory.Exists(destination))) return;
            args.Cancel = true;
            message.Text = "请选择可用的本机目录，并检查命名模板。";
        };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && !exiting && !shielded)
            await Configure(current.Settings with { Vault = Values() });
    }

    private async Task<bool> ExportDraftAsync(RecordingFile file, TranscriptVersion selected, string extension)
    {
        if (extension == "siyuan") return await SyncSiyuanAsync(file, selected);
        if (extension is "notion" or "feishu") return await AppendCloudNote(extension == "notion" ? ExtensionId.Notion : ExtensionId.FeishuNotes, file, selected);
        bool structured = extension is ".json" or ".csv";
        bool vault = extension == "vault";
        string format = vault ? ".md" : extension;
        bool subtitles = format is ".srt" or ".vtt";
        var target = current.Settings.Vault;
        if (vault && target.Folder.Length == 0)
        {
            await ConfigureVaultAsync();
            target = current.Settings.Vault;
            if (target.Folder.Length == 0 || exiting || shielded) return false;
        }
        var options = new StackPanel { Spacing = 7, Width = 395 };
        CheckBox Add(string label, bool value = true)
        {
            var box = new CheckBox { Content = label, IsChecked = value };
            options.Children.Add(box);
            return box;
        }
        var meta = Add("录制信息与联系人");
        var summary = Add("摘要");
        var transcript = Add("逐字稿");
        var labels = Add("显示说话人");
        var notes = Add("批注与备注");
        var bookmarks = Add("时间书签");
        var images = Add("附带书签截图（需单独核对画面）", vault && target.IncludeImages);
        if (subtitles || structured)
            foreach (var box in new[] { meta, summary, transcript, bookmarks, images }) box.Visibility = Visibility.Collapsed;
        if (subtitles) notes.Visibility = Visibility.Collapsed;
        images.IsEnabled = bookmarks.IsChecked == true;
        bookmarks.Click += (_, _) => images.IsEnabled = bookmarks.IsChecked == true;
        var from = new NumberBox { Header = "开始（秒）", Minimum = 0, Value = 0, Width = 180 };
        var until = new NumberBox { Header = "结束（秒）", Minimum = 0, PlaceholderText = "至结尾", Width = 180 };
        var speakers = selected.Lines.Select(l => l.Speaker(file.Contact)).Distinct().ToArray();
        var speaker = new ComboBox { Header = "说话人范围", ItemsSource = new[] { "所有人" }.Concat(speakers.Select(s => s.Length == 0 ? "未标注" : s)).ToArray(), SelectedIndex = 0 };
        if (selected.Lines.Length > 0)
        {
            options.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { from, until } });
            if (speakers.Length > 1) options.Children.Add(speaker);
            options.Children.Add(LibraryText("筛选时保留与区间相交的整句和原始时码，排除全篇摘要。书签按时间筛选。"));
        }
        var numbers = Add("遮蔽电话、身份证、银行卡号", vault && target.MaskNumbers);
        var custom = new TextBox { Header = "其他遮蔽词 · 每行一个", MaxLength = 2048, AcceptsReturn = true, MaxHeight = 90 };
        options.Children.Add(custom);
        var choose = new ContentDialog { Title = "导出内容 · " + format[1..].ToUpperInvariant(),
            Content = new ScrollViewer { MaxHeight = 405, Content = options }, PrimaryButtonText = "预览", CloseButtonText = "取消" };
        var db = Database;
        while (!shielded && !exiting)
        {
            if (await ShowDialogAsync(choose) != ContentDialogResult.Primary || exiting || shielded) return false;
            var selection = new ExportOptions
            {
                Metadata = meta.IsChecked == true, IncludeSummary = summary.IsChecked == true, IncludeNotes = notes.IsChecked == true,
                Transcript = transcript.IsChecked == true, SpeakerLabels = labels.IsChecked == true,
                IncludeBookmarks = !subtitles && !structured && bookmarks.IsChecked == true,
                IncludeImages = bookmarks.IsChecked == true && images.IsChecked == true, MaskNumbers = numbers.IsChecked == true,
                CustomWords = custom.Text, FromMs = double.IsFinite(from.Value) ? (long)Math.Round(from.Value * 1000) : 0,
                ToMs = double.IsFinite(until.Value) ? (long)Math.Round(until.Value * 1000) : null,
                Speakers = speaker.SelectedIndex > 0 ? new HashSet<string> { speakers[speaker.SelectedIndex - 1] } : null
            };
            var draft = await Task.Run(() => Draft(db, file, selected, format, selection));
            if (shielded || exiting) return false;
            var editor = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 282, Text = draft.Text, IsSpellCheckEnabled = false };
            if (editor.Text.ReplaceLineEndings("\n") != draft.Text.ReplaceLineEndings("\n"))
                throw new InvalidDataException("预览无法完整显示文本，请缩小区间。未写入文件。");
            editor.IsReadOnly = structured;
            AutomationProperties.SetName(editor, "本次导出草稿");
            ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
            var notice = LibraryText(structured ? "只读预览。可返回选项调整导出范围和遮蔽词。" :
                "只修改本次导出。请复核误报和遗漏。" + (draft.Images.Count > 0 ? $"共 {draft.Images.Count} 张截图，图片不脱敏，删除整行图片链接即可排除。" : ""));
            var previewBody = new StackPanel { Width = 410, Spacing = 10, Children = { notice, editor } };
            if (draft.Images.Count > 0)
            {
                var thumbnails = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                foreach (var (name, bytes) in draft.Images)
                {
                    using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                    var source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 250 };
                    source.SetSource(stream);
                    var image = new Image { Source = source, MaxWidth = 136, Height = 74 };
                    AutomationProperties.SetName(image, name);
                    ToolTipService.SetToolTip(image, name);
                    thumbnails.Children.Add(image);
                }
                previewBody.Children.Insert(1, new ScrollViewer { HorizontalScrollMode = ScrollMode.Enabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = thumbnails });
                editor.Height = 205;
            }
            var preview = new ContentDialog { Title = "核对导出内容", PrimaryButtonText = vault ? "归档" : "另存为", SecondaryButtonText = "返回选项",
                CloseButtonText = "取消", Content = previewBody };
            var decision = await ShowDialogAsync(preview);
            if (decision == ContentDialogResult.Secondary) continue;
            if (decision != ContentDialogResult.Primary || exiting || shielded) return false;
            var edited = structured ? draft : draft.Edited(editor.Text.ReplaceLineEndings("\n"));
            string? saved = null;
            if (vault || format == ".md" && edited.Images.Count > 0)
            {
                string? destination = vault ? target.Folder : await PickFolder("在此处创建图文笔记目录");
                if (destination == null || shielded || exiting) return false;
                var folder = target with { Enabled = true, Folder = destination };
                await WriteLibrary(async () => saved = await Task.Run(() => ReportWriter.Archive(folder, file, selected, edited)));
            }
            else
            {
                var picker = new FileSavePicker { SuggestedFileName = $"通话记录-{file.Created:yyyyMMdd-HHmmss}" };
                picker.FileTypeChoices.Add(format[1..].ToUpperInvariant(), new List<string> { format });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                int generation = privacyGeneration;
                if (await picker.PickSaveFileAsync() is not { } picked || !CanPresent(generation)) return false;
                saved = picked.Path;
                if (!Path.GetExtension(saved).Equals(format, StringComparison.OrdinalIgnoreCase)) throw new IOException("请使用所选格式的扩展名。");
                await WriteLibrary(() => Task.Run(() => ReportWriter.Write(saved, edited)));
            }
            if (!exiting && !shielded) ShowError("已导出 · " + saved);
            return true;
        }
        return false;
    }
}
