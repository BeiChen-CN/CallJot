using CallJot.Storage;
using CallJot.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private async void AskTranscript(object sender, RoutedEventArgs args)
    {
        if (version is not { } draft || transcriptFile is not { } file || shielded) return;
        var question = new TextBox { PlaceholderText = "例如：会议地点在哪里？", MaxLength = 200 };
        var evidence = new ListView { MaxHeight = 280, SelectionMode = ListViewSelectionMode.Single };
        var hint = new TextBlock { Text = "仅查找当前版本中的原句，内容留在本机。", TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog { Title = "问这次通话", CloseButtonText = "关闭", PrimaryButtonText = "定位并回听",
            IsPrimaryButtonEnabled = false, Content = new StackPanel { Width = 395, Spacing = 10, Children = { question, hint, evidence } } };
        TranscriptLine[] matches = [];
        int revision = 0;
        question.TextChanged += async (_, _) =>
        {
            var query = question.Text;
            int request = ++revision;
            dialog.IsPrimaryButtonEnabled = false;
            evidence.Items.Clear();
            await Task.Delay(180);
            if (request != revision || exiting || shielded) return;
            var found = await Task.Run(() => CallEvidence.Find(draft, query));
            if (request != revision || exiting || shielded) return;
            matches = found;
            hint.Text = found.Length == 0 ? "当前版本没有足够依据，请换一个关键词。" : $"找到 {found.Length} 条相关原句。请核对原音。";
            foreach (var line in found)
            {
                string time = line.Precision == TimingPrecision.Unknown ? "无时码" : RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(line.StartMs));
                evidence.Items.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 340, Text = $"{time} · {line.Speaker(file.Contact)}\n{line.Text}" });
            }
            if (found.Length > 0) evidence.SelectedIndex = 0;
            dialog.IsPrimaryButtonEnabled = found.Length > 0;
        };
        var choice = await ShowDialogAsync(dialog);
        revision++;
        if (choice != ContentDialogResult.Primary || exiting || shielded || version != draft || evidence.SelectedIndex < 0) return;
        var source = matches[evidence.SelectedIndex];
        FindSentence.Text = source.Text;
        UpdateMatches(source.Id);
        if (file.Playable && source.Precision != TimingPrecision.Unknown) PlayAt(source.StartMs);
    }

    private async void AcceptReview(object sender, RoutedEventArgs args)
    {
        if (Database is not { } db || version is not { } draft || transcriptFile is not { } file || shielded) return;
        try
        {
            await candidateWork;
            if (db.Candidates(draft.Id) is not { } candidate)
            { ShowError("该版本没有待确认候选，可在 AI 设置中开启转写后生成。"); return; }
            var title = new CheckBox { Content = "使用候选标题" };
            var name = new TextBox { Text = candidate.Title, MaxLength = 128 };
            var digest = new CheckBox { Content = "另存为新摘要" };
            var summary = new TextBox { Text = candidate.Summary, AcceptsReturn = true, MaxHeight = 145, TextWrapping = TextWrapping.Wrap };
            var lines = draft.Lines.Where(l => candidate.Tasks.Contains(l.Id)).ToArray();
            var tasks = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 130 };
            foreach (var line in lines) tasks.Items.Add(LibraryText(new Playback.SentenceRow(line, file.Contact).ToString()));
            var panel = new StackPanel { Width = 390, Spacing = 8, Children = { title, name, digest, summary, LibraryText("勾选待办原句，已确认的任务不会被覆盖。未勾选项将放弃。"), tasks } };
            var confirm = new ContentDialog { Title = "本机候选 · 逐项确认", PrimaryButtonText = "应用所选", CloseButtonText = "取消", Content = new ScrollViewer { Content = panel, MaxHeight = 425 } };
            if (await ShowDialogAsync(confirm) != ContentDialogResult.Primary || version != draft || exiting || shielded) return;
            string? caption = title.IsChecked == true ? name.Text : null;
            string? text = digest.IsChecked == true ? summary.Text : null;
            var ids = tasks.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).Select(i => lines[i].Id).ToArray();
            await WriteLibrary(() => Task.Run(() => db.ApplyCandidates(file, draft.Id, caption, text, ids)));
            ReloadList();
            await OpenTranscriptAsync(file, draft.Id);
        }
        catch (Exception e) when (LibraryError(e)) { ShowError(e.Message); }
    }

    private async void ReviewCommitments(object sender, RoutedEventArgs args)
    {
        if (Database == null || transcriptFile == null || version == null) return;
        try { await ManageCommitments(Database, transcriptFile); }
        catch (Exception error) when (LibraryError(error)) { ShowError(error.Message); }
    }

    private async Task ManageCommitments(LibraryDatabase db, RecordingFile? file, Guid? profile = null)
    {
        var selectedVersion = file == null ? null : version;
        int mode = 0;
        while (!exiting && !shielded)
        {
            var saved = await Task.Run(() => db.Tasks(file?.MediaId, profile));
            var known = saved.Select(x => (x.VersionId, x.LineId)).ToHashSet();
            var options = selectedVersion == null ? saved : saved.Concat(Commitment.Suggest(selectedVersion, file!.Created)
                .Where(x => !known.Contains((x.VersionId, x.LineId)))).ToArray();
            var filter = new ComboBox { ItemsSource = new[] { "全部", "未完成", "已完成", "待确认" }, SelectedIndex = mode };
            var list = new ListView { MaxHeight = 144, SelectionMode = ListViewSelectionMode.Single };
            var quote = LibraryText("");
            var numbers = new TextBox { Header = "金额、编号与数量 · 可核对修改", TextWrapping = TextWrapping.Wrap, MaxHeight = 88 };
            var title = new TextBox { Header = "任务", MaxLength = 2000, TextWrapping = TextWrapping.Wrap, MaxHeight = 100 };
            var owner = new TextBox { Header = "负责人", PlaceholderText = "待确认", MaxLength = 80 };
            var due = new TextBox { Header = "期限", PlaceholderText = "未指定", MaxLength = 80 };
            var fields = new Grid { ColumnSpacing = 10 };
            fields.ColumnDefinitions.Add(new()); fields.ColumnDefinitions.Add(new());
            fields.Children.Add(owner); fields.Children.Add(due); Grid.SetColumn(due, 1);
            var done = new CheckBox { Content = "已完成" };
            var panel = new StackPanel { Width = 400, Spacing = 8, Children = { filter, list, quote, title, fields, numbers, done } };
            var dialog = new ContentDialog { Title = file == null ? "待办与承诺" : "从当前稿件提取待办", PrimaryButtonText = "确认保存",
                SecondaryButtonText = "定位原句", CloseButtonText = "关闭", Content = new ScrollViewer { Content = panel, MaxHeight = 470 } };
            Commitment[] rows = [];
            void Select()
            {
                var task = list.SelectedIndex < 0 || list.SelectedIndex >= rows.Length ? null : rows[list.SelectedIndex];
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = task != null;
                title.Text = task?.Title ?? "";
                owner.Text = task?.Owner ?? "";
                due.Text = task?.Due ?? "";
                done.IsChecked = task?.Done == true;
                numbers.Text = task?.Numbers ?? "";
                numbers.Visibility = numbers.Text.Length > 0 || task?.ReviewedNumbers != null ? Visibility.Visible : Visibility.Collapsed;
                string time = task?.Milliseconds is long ms ? RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(ms)) : "无时码";
                quote.Text = task == null ? "暂无匹配的待办。" : $"原句 · {time}\n{task.Quote}";
            }
            void Refresh()
            {
                mode = filter.SelectedIndex;
                rows = options.Where(x => mode switch { 1 => x.Saved && !x.Done, 2 => x.Done, 3 => !x.Saved, _ => true }).ToArray();
                list.ItemsSource = rows;
                list.SelectedIndex = rows.Length == 0 ? -1 : 0;
                Select();
            }
            filter.SelectionChanged += (_, _) => Refresh();
            list.SelectionChanged += (_, _) => Select();
            Refresh();
            dialog.PrimaryButtonClick += (_, e) =>
            {
                if (numbers.Text.Length > 2000) { numbers.Header = "核对数字请控制在 2000 个字符内"; numbers.Focus(FocusState.Programmatic); e.Cancel = true; }
                else e.Cancel = string.IsNullOrWhiteSpace(title.Text);
            };
            var choice = await ShowDialogAsync(dialog);
            if (exiting || shielded || choice == ContentDialogResult.None || list.SelectedIndex < 0) return;
            var selected = rows[list.SelectedIndex];
            if (choice == ContentDialogResult.Secondary)
            {
                var recording = Array.Find(recordings, f => f.MediaId == selected.MediaId);
                if (recording == null) { ShowError("来源录制暂不可用"); return; }
                await OpenTranscriptAsync(recording, selected.VersionId, lineId: selected.LineId);
                return;
            }
            var item = selected with { Title = title.Text, Owner = owner.Text, Due = due.Text, Done = done.IsChecked == true,
                ReviewedNumbers = numbers.Text == selected.Numbers ? selected.ReviewedNumbers : numbers.Text };
            await WriteLibrary(() => Task.Run(() => db.ConfirmTask(item)));
        }
    }
}
