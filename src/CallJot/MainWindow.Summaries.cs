using CallJot.Plugins;
using CallJot.Playback;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private CancellationTokenSource? grouping;
    private async void TranslateDraft(object sender, RoutedEventArgs args)
    {
        if (grouping != null || captureBusy || shielded || version is not { } draft || transcriptFile is not { } file) return;
        if (ai == null && plugins.Enabled(ExtensionId.AI)) LoadAi();
        if (ai is not ITranscriptTranslator translator) { ShowError("请安装新版 AI 插件"); return; }
        using var cancel = grouping = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try
        {
            var lines = await translator.TranslateAsync(file, draft, cancel.Token);
            if (lines == null || cancel.IsCancellationRequested || version != draft || activePage != TranscriptPage) return;
            if (lines.Length != draft.Lines.Length || lines.Where((line, i) => line.Id != draft.Lines[i].Id ||
                !line.Text.StartsWith(draft.Lines[i].Text + "\n", StringComparison.Ordinal)).Any()) throw new InvalidDataException("译文与原句不匹配");
            var select = new ComboBox { Header = "原句与时间", ItemsSource = draft.Lines.Select(line =>
                $"{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(line.StartMs))} · {line.Text}").ToArray(), SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            var source = LibraryText(draft.Lines[0].Text);
            var translation = new TextBox { Header = "译文（可修改）", MinHeight = 110, MaxHeight = 205, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
            int index = 0;
            void Load() { source.Text = draft.Lines[index].Text; translation.Text = lines[index].Text[(source.Text.Length + 1)..]; }
            void Save() => lines[index] = draft.Lines[index] with { Text = draft.Lines[index].Text + "\n" + translation.Text.Trim() };
            Load();
            select.SelectionChanged += (_, _) => { if (select.SelectedIndex >= 0) { Save(); index = select.SelectedIndex; Load(); } };
            var preview = new ContentDialog { Title = "核对双语稿", Content = new ScrollViewer { MaxHeight = 410, Content = new StackPanel
                { Width = 410, Spacing = 10, Children = { LibraryText("译文可能不准确，请逐句核对时间、金额和否定词。"), select, source, translation } } },
                PrimaryButtonText = "保存新版本", CloseButtonText = "取消" };
            if (await ShowDialogAsync(preview) != ContentDialogResult.Primary || version != draft || exiting || shielded) return;
            Save();
            await SaveRevisionAsync(TranscriptRevision.Revise(draft, lines, file.Contact, "双语稿"), null);
        }
        catch (Exception e) when (LibraryError(e) || e is HttpRequestException or OperationCanceledException or TimeoutException)
        { if (!shielded && !exiting) ShowError("翻译未完成，原文已保留 · " + e.Message); }
        finally { grouping = null; }
    }
    private async void GroupSpeakers(object sender, RoutedEventArgs args)
    {
        if (grouping != null || version is not { } draft || transcriptFile is not { Playable: true } file || captureBusy) return;
        if (ai == null && plugins.Enabled(ExtensionId.AI)) LoadAi();
        if (ai is not ISpeakerGrouping plugin) { ShowError("请安装最新版 AI 插件"); return; }
        if (!await ConfirmLibrary("在本机按声音特征分组？", "仅本次分析音频频谱，结果可能受噪声、音色和说话内容影响。短句与重叠语音标为未知，不猜测身份，不修改手动标注。", "分析")) return;
        using var cancel = grouping = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            var groups = await plugin.GroupAsync(file, draft, cancel.Token);
            if (version != draft || shielded || exiting || captureBusy) return;
            var lines = draft.Lines.Select(l => groups.TryGetValue(l.Id, out string? speaker) ? l with { DisplayName = speaker } : l).ToArray();
            if (groups.Count == 0) { ShowError("没有尚未标注的分句"); return; }
            var revised = TranscriptRevision.Revise(draft, lines, file.Contact, "本机说话人分组");
            if (await ConfirmLibrary("核对匿名分组", revised.Text, "另存版本") && version == draft && !shielded && !exiting)
                await SaveRevisionAsync(revised, null);
        }
        catch (Exception error) when (LibraryError(error) || error is OperationCanceledException)
        { if (!exiting && !shielded) ShowError("分组未完成 · " + error.Message); }
        finally { grouping = null; }
    }

    private async void ReviewCandidates(object sender, RoutedEventArgs args) => await ReviewSuggestionsAsync();

    private async Task<bool> ReviewSuggestionsAsync()
    {
        if (timeline == null) return false;
        var candidates = timeline.Rows.Select(row => (Row: row, Reason: TranscriptReview.Hint(row.Line))).Where(c => c.Reason != null).ToArray();
        var list = new ListView { MaxHeight = 320, ItemsSource = candidates.Select(c => $"{c.Row.Time} · {c.Reason} · {c.Row.Body}").ToArray(),
            SelectedIndex = candidates.Length == 0 ? -1 : 0 };
        var dialog = new ContentDialog { Title = "建议复听", CloseButtonText = "关闭", PrimaryButtonText = "定位原句",
            IsPrimaryButtonEnabled = candidates.Length > 0, Content = new StackPanel { Width = 390, Spacing = 10,
                Children = { LibraryText(candidates.Length == 0 ? "没有命中复核规则。" : "按时码、字数和重复词标记。仅为启发式提示，未读取模型置信度。"), list } } };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting || shielded || list.SelectedIndex < 0) return false;
        var row = candidates[list.SelectedIndex].Row;
        FollowPlayback.IsChecked = false;
        Sentences.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        if (row.Line.Precision != TimingPrecision.Unknown && transcriptFile?.Playable == true) PlayAt(row.Line.StartMs);
        return true;
    }

    private async void ManageSummaries(object sender, RoutedEventArgs args)
    {
        if (Database is not { } db || version is not { } original || transcriptFile is not { } file) return;
        if (original.Id == Guid.Empty) { ShowError("请先保存带分句的转写版本。"); return; }
        try
        {
            bool changed = false;
            while (!exiting && !shielded && version == original)
            {
                var items = await Task.Run(() => db.Summaries(original.Id));
                var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 170,
                    ItemsSource = items.Select(s => $"{s.Created.ToLocalTime():MM-dd HH:mm:ss} · {s.Template} · {s.Model}").ToArray() };
                var compare = LibraryText(items.Length == 0 ? "尚无摘要。生成时可选择模板并确认发送。" : "选择一到两份摘要查看。" );
                var dialog = new ContentDialog { Title = "摘要版本", PrimaryButtonText = "生成新摘要", SecondaryButtonText = "删除所选",
                    IsSecondaryButtonEnabled = false, CloseButtonText = "关闭", Content = new StackPanel { Width = 410, Spacing = 12,
                        Children = { list, new ScrollViewer { MaxHeight = 215, Content = compare } } } };
                int[] selected = [];
                list.SelectionChanged += (_, _) =>
                {
                    selected = list.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).ToArray();
                    dialog.IsSecondaryButtonEnabled = selected.Length == 1;
                    compare.Text = selected.Length > 2 ? "请只选择一到两份摘要。" : string.Join("\n\n", selected.Select(i => items[i].Template + "\n" + items[i].Text));
                };
                if (items.Length > 0) list.SelectedIndex = 0;
                var result = await ShowDialogAsync(dialog);
                if (result == ContentDialogResult.None || exiting || shielded) break;
                if (result == ContentDialogResult.Secondary && selected.Length == 1)
                {
                    var target = items[selected[0]];
                    if (!await ConfirmLibrary("删除这份摘要？", "逐字稿和其他摘要均保留。", "删除")) continue;
                    await WriteLibrary(() => Task.Run(() => db.DeleteSummary(original.Id, target.Id)));
                    changed = true;
                }
                else if (result == ContentDialogResult.Primary)
                {
                    if (ai == null && plugins.Enabled(ExtensionId.AI)) LoadAi();
                    if (ai is not ISummaryGenerator generator) { ShowError("请安装最新版 AI 插件"); break; }
                    using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(8));
                    var draft = await generator.GenerateAsync(original, cancel.Token);
                    if (draft == null || exiting || shielded) continue;
                    await WriteLibrary(() => Task.Run(() => db.SaveSummary(draft)));
                    changed = true;
                }
            }
            if (changed && !exiting && !shielded && version == original) { ReloadList(); await OpenTranscriptAsync(file, original.Id); }
        }
        catch (Exception e) when (LibraryError(e) || e is TimeoutException or OperationCanceledException or HttpRequestException)
        { if (!exiting && !shielded) ShowError("摘要操作未完成 · " + e.Message); }
    }
}
