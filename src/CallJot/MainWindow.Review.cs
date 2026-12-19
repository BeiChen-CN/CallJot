using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CallJot;

public sealed partial class MainWindow
{
    private CancellationTokenSource? reviewQuery;
    private async void EditChapters(object sender, RoutedEventArgs args)
    {
        if (version is not { } draft || transcriptFile == null || Database is not { } db) return;
        try
        {
            var chapters = db.Chapters(draft).ToList();
            if (chapters.Count == 0) { ShowError("需要逐句起止时间才能分章。"); return; }
            var list = new ListView { MaxHeight = 175 };
            var title = new TextBox { Header = "章节名称", MaxLength = 100 };
            var lines = draft.Lines.Where(l => l.Precision == TimingPrecision.Segment).OrderBy(l => l.StartMs).ToArray();
            var starts = new ComboBox { Header = "在此句前拆分", ItemsSource = lines.Select(l => $"{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(l.StartMs))} · {l.Text}").ToArray(), HorizontalAlignment = HorizontalAlignment.Stretch };
            var split = new Button { Content = "拆分" };
            var merge = new Button { Content = "并入上一章" };
            var apply = new Button { Content = "更新名称" };
            var marks = new CheckBox { Content = "采纳章首和结论句书签（自动去重）" };
            void Refresh(int index)
            {
                list.ItemsSource = chapters.Select((chapter, i) => $"{chapter} · 至 {RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(i + 1 < chapters.Count ? chapters[i + 1].First.StartMs : lines.Max(l => l.EndMs)))}").ToArray();
                list.SelectedIndex = index;
            }
            list.SelectionChanged += (_, _) =>
            {
                merge.IsEnabled = list.SelectedIndex > 0;
                if (list.SelectedIndex >= 0) title.Text = chapters[list.SelectedIndex].Title;
            };
            Refresh(0);
            split.Click += (_, _) =>
            {
                if (starts.SelectedIndex < 0) return;
                var line = lines[starts.SelectedIndex];
                int index = chapters.FindLastIndex(c => c.First.StartMs <= line.StartMs);
                if (index < 0 || chapters[index].First.StartMs == line.StartMs) return;
                chapters.Insert(index + 1, new(line, string.Concat(line.Text.EnumerateRunes().Take(18))));
                Refresh(index + 1);
            };
            merge.Click += (_, _) => { int index = list.SelectedIndex; if (index > 0) { chapters.RemoveAt(index); Refresh(index - 1); } };
            apply.Click += (_, _) =>
            {
                int index = list.SelectedIndex;
                if (index < 0 || string.IsNullOrWhiteSpace(title.Text)) return;
                chapters[index] = chapters[index] with { Title = title.Text.Trim() };
                Refresh(index);
            };
            var panel = new StackPanel { Width = 390, Spacing = 8, Children = { list, title, starts,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { split, merge, apply } }, marks,
                LibraryText("本机按关键词和停顿建议章节。勾选后，含“确认”“决定”“结论”的分句也将加入书签。") } };
            var answer = await ShowDialogAsync(new ContentDialog { Title = "章节与建议书签", Content = new ScrollViewer { MaxHeight = 425, Content = panel },
                PrimaryButtonText = "保存", SecondaryButtonText = "跳转播放", CloseButtonText = "取消" });
            if (exiting || shielded || version != draft) return;
            if (answer == ContentDialogResult.Secondary && list.SelectedIndex >= 0) PlayAt(chapters[list.SelectedIndex].First.StartMs);
            if (answer != ContentDialogResult.Primary) return;
            bool adopt = marks.IsChecked == true;
            if (adopt) DetachPlayer();
            await WriteLibrary(() => Task.Run(() => db.SaveChapters(draft, chapters, adopt)));
            ReloadList();
            ShowError("已保存章节" + (adopt ? "和建议书签" : ""));
        }
        catch (Exception e) when (LibraryError(e)) { ShowError("章节处理失败 · " + e.Message); }
    }

    private async Task PairProfilesAsync(ContactProfile profile, LibraryDatabase db)
    {
        var options = current.Settings.Contacts.Where(p => p.Enabled && p.Source == (profile.Source == "QQ" ? "微信" : "QQ")).ToArray();
        var previous = db.Partner(profile.Id);
        var list = new ComboBox { Header = "选择另一平台的联系人", ItemsSource = options.Select(p => p.ToString()).ToArray(),
            SelectedIndex = Array.FindIndex(options, p => p.Id == previous), HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = new ContentDialog { Title = "跨应用关联", Content = new StackPanel { Width = 370, Spacing = 12, Children =
            { LibraryText(profile.ToString()), list, LibraryText(previous == null ? "合并查看历史，不改变原来源、账号或录制偏好。请核实对方身份。" :
                "更换或解除关联将删除同时包含这两个联系人的已存报告。原录制和单平台报告保留。") } },
            PrimaryButtonText = "确认关联", IsPrimaryButtonEnabled = list.SelectedIndex >= 0, SecondaryButtonText = previous == null ? "" : "解除关联", CloseButtonText = "取消" };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
        var result = await ShowDialogAsync(dialog);
        if (exiting || shielded || result == ContentDialogResult.None) return;
        var partner = result == ContentDialogResult.Primary ? options[list.SelectedIndex] : null;
        await WriteLibrary(() => Task.Run(() => db.Pair(profile, partner)));
    }

    private async Task CrossCallReviewAsync(LibraryDatabase db, ContactProfile? contact = null)
    {
        if (reviewQuery != null) return;
        using var cancel = reviewQuery = new();
        try
        {
            var available = db.Query().Where(f => !f.Protected && f.OriginalPath == null).DistinctBy(f => f.RecordingId).ToArray();
            var profiles = current.Settings.Contacts.Where(p => p.Enabled).ToArray();
            if (contact != null && !profiles.Any(p => p.Id == contact.Id)) { ShowError("联系人已停用，请重新选择。"); return; }
            var person = new ComboBox { Header = "联系人范围", ItemsSource = new[] { "不限定联系人" }.Concat(profiles.Select(p => p.ToString())).ToArray(),
                SelectedIndex = Array.FindIndex(profiles, p => p.Id == contact?.Id) + 1, HorizontalAlignment = HorizontalAlignment.Stretch };
            var linked = new CheckBox { Content = "包含已确认关联的其他平台账号" };
            var from = new CalendarDatePicker { Header = "从", Date = DateTimeOffset.Now.AddDays(-30), Width = 192 };
            var to = new CalendarDatePicker { Header = "到", Date = DateTimeOffset.Now, Width = 192 };
            var choices = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 178 };
            var selectAll = new Button { Content = "全选当前范围" };
            var operation = new ComboBox { Header = "操作", ItemsSource = new[] { "频率与时长", "跨通话问答", "每日报告", "每周报告", "记忆卡片", "追踪承诺", "关键数字变化" }, SelectedIndex = 0 };
            var body = new StackPanel { Width = 405, Spacing = 9, Children = { person, linked,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { from, to } }, selectAll, choices, operation,
                LibraryText("只使用勾选的录制，已排除保护项目与回收站。每次重建结果，不缓存跨通话原文。") } };
            var dialog = new ContentDialog { Title = "跨通话回顾", PrimaryButtonText = "查看", CloseButtonText = "关闭", IsPrimaryButtonEnabled = false,
                Content = new ScrollViewer { MaxHeight = 450, Content = body } };
            RecordingFile[] rows = [];
            Guid? profileId = null, partnerId = null;
            DateOnly Date(CalendarDatePicker picker) => DateOnly.FromDateTime(picker.Date!.Value.Date);
            void Refresh()
            {
                dialog.IsPrimaryButtonEnabled = false;
                var profile = person.SelectedIndex > 0 ? profiles[person.SelectedIndex - 1] : null;
                profileId = profile?.Id;
                var partner = profile == null ? null : db.Partner(profile.Id);
                linked.IsEnabled = partner != null && profiles.Any(p => p.Id == partner);
                partnerId = linked.IsEnabled && linked.IsChecked == true ? partner : null;
                rows = [];
                if (from.Date != null && to.Date != null && Date(from) <= Date(to))
                {
                    var start = CallReview.Midnight(Date(from), TimeZoneInfo.Local);
                    var end = CallReview.Midnight(Date(to).AddDays(1), TimeZoneInfo.Local);
                    rows = available.Where(f => (profileId == null || f.ContactProfileId == profileId || partnerId != null && f.ContactProfileId == partnerId) &&
                        f.Created < end && (f.Created >= start || f.Created + (f.Length ?? TimeSpan.Zero) > start)).ToArray();
                }
                choices.ItemsSource = rows.Select(f => $"{f.Created.ToLocalTime():MM-dd HH:mm} · {f.Source} · {f.DisplayTitle}").ToArray();
                selectAll.Content = $"全选当前范围（{rows.Length} 次）";
            }
            person.SelectionChanged += (_, _) => { linked.IsChecked = false; Refresh(); };
            linked.Click += (_, _) => Refresh();
            from.DateChanged += (_, _) => Refresh();
            to.DateChanged += (_, _) => Refresh();
            selectAll.Click += (_, _) => choices.SelectAll();
            choices.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choices.SelectedItems.Count > 0;
            Refresh();
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || shielded || exiting) return;
            var selection = choices.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).Select(i => rows[i].RecordingId).ToHashSet();
            var scope = new ReviewScope(selection, Date(from), Date(to), TimeZoneInfo.Local, profileId, partnerId);
            int action = operation.SelectedIndex;
            var calls = await Task.Run(() => db.Review(scope, action == 4), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (calls.Length == 0) { ShowError("所选范围内没有可回顾的录制。"); return; }
            if (action == 0)
            {
                await ReadReviewAsync("通话频率与有效时长", string.Join("\n", CallReview.Daily(calls, scope).Select(d =>
                    $"{d.Date:yyyy-MM-dd} · {d.Source} · 新通话 {d.Calls} 次 · {RecordingFile.FormatDuration(d.Duration)}")));
                return;
            }
            if (action is 2 or 3)
            {
                scope = scope with { Selected = calls.Select(c => c.File.RecordingId).ToHashSet() };
                await ReviewReportsAsync(db, calls, scope, action == 3, cancel.Token);
                return;
            }
            if (action == 4) { await CardAsync(db, calls); return; }
            if (action == 5) { await TrackAsync(db, calls); return; }
            ReviewCitation[] citations;
            if (action == 6) citations = CallReview.Metrics(calls).ToArray();
            else
            {
                var question = new TextBox { Header = "问题或关键词", MaxLength = 220 };
                var semantic = new CheckBox { Content = "使用本机 Ollama 嵌入模型（缓存至本机 SQLite）" };
                var model = new TextBox { Header = "本机已安装的模型", Text = "bge-m3", IsEnabled = false };
                int cachedCount = LocalReviewIndex.VectorCount(db);
                var cacheHint = LibraryText($"当前已缓存 {cachedCount} 条本机向量；受保护、隐藏、回收或加密的通话会自动失效并清除。");
                var clearCache = new Button { Content = "清除向量缓存", IsEnabled = cachedCount > 0 };
                clearCache.Click += (_, _) =>
                {
                    int removed = LocalReviewIndex.ClearVectors(db);
                    clearCache.IsEnabled = false;
                    cacheHint.Text = $"已清除 {removed} 条本机向量缓存。";
                };
                semantic.Click += (_, _) => model.IsEnabled = semantic.IsChecked == true;
                if (await ShowDialogAsync(new ContentDialog { Title = "询问所选通话", Content = new StackPanel { Width = 380, Spacing = 10,
                    Children = { question, semantic, model, cacheHint, clearCache, LibraryText("语义模式会把问题和未缓存的转写分句发送至 127.0.0.1:11434。模型不可用时改用关键词。") } },
                    PrimaryButtonText = "检索", CloseButtonText = "取消" }) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(question.Text)) return;
                string search = question.Text;
                try
                {
                    citations = semantic.IsChecked == true ? await LocalReviewIndex.AskAsync(calls, search, model.Text.Trim(), cancel.Token, database: db)
                        : await Task.Run(() => CallReview.Ask(calls, search), cancel.Token);
                }
                catch (Exception e) when (e is HttpRequestException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException ||
                    e is OperationCanceledException && !cancel.IsCancellationRequested)
                {
                    ShowError("本机嵌入模型不可用，已改用关键词。");
                    citations = CallReview.Ask(calls, search);
                }
            }
            cancel.Token.ThrowIfCancellationRequested();
            if (citations.Length == 0) { ShowError("当前范围内没有足够依据。"); return; }
            // Separate automation peers even when two channels return identical text and scores.
            var list = new ListView { Width = 400, MaxHeight = 405 };
            foreach (var citation in citations)
            {
                var line = citation.Line;
                string origin = citation.Origin;
                var row = new StackPanel { MaxWidth = 358, Spacing = 3, Margin = new(0, 6, 0, 6) };
                row.Children.Add(LibraryText(origin));
                row.Children.Add(new TextBlock { Text = line.Text, TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis });
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, origin + " " + line.Text);
                list.Items.Add(row);
            }
            list.SelectedIndex = 0;
            if (await ShowDialogAsync(new ContentDialog { Title = action == 6 ? "同指标、同单位对比" : "相关原句 · 请选择来源复核", Content = list,
                PrimaryButtonText = "定位原句", CloseButtonText = "关闭" }) != ContentDialogResult.Primary || list.SelectedIndex < 0) return;
            var chosen = citations[list.SelectedIndex];
            await OpenTranscriptAsync(chosen.Call.File, chosen.Call.Draft!.Id, lineId: chosen.Line.Id);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally { reviewQuery = null; }
    }

    private async Task ReviewReportsAsync(LibraryDatabase db, ReviewCall[] calls, ReviewScope scope, bool weekly, CancellationToken token)
    {
        var preview = await Task.Run(() => ReviewReport.Generate(calls, scope, weekly, DateTimeOffset.Now), token);
        while (!shielded && !exiting)
        {
            var history = await Task.Run(() => db.Reports(scope, weekly), token);
            token.ThrowIfCancellationRequested();
            ReviewReport[] reports = [preview, .. history];
            var picker = new ComboBox { Header = $"同日期与范围 · {calls.Length} 次通话", ItemsSource = reports, SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            var text = LibraryText(preview.Text);
            text.IsTextSelectionEnabled = true;
            var dialog = new ContentDialog { Title = weekly ? "每周报告" : "每日报告", PrimaryButtonText = "保存本次报告", CloseButtonText = "关闭",
                Content = new StackPanel { Width = 395, Spacing = 10, Children = { picker, new ScrollViewer { MaxHeight = 265, Content = text },
                    LibraryText("仅保存在本机。来源被隐藏、保护、回收或解除联系人关联后，相关报告会删除。") } } };
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not ReviewReport selected) return;
                text.Text = selected.Text;
                dialog.PrimaryButtonText = selected.Id == 0 ? "保存本次报告" : "删除此版本";
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting || shielded || picker.SelectedItem is not ReviewReport chosen) return;
            if (chosen.Id == 0)
            {
                await WriteLibrary(() => Task.Run(() => db.SaveReport(scope, weekly, preview), token));
                if (!exiting && !shielded) ShowError("报告已保存");
                return;
            }
            if (await ConfirmLibrary("删除此版本？", chosen.ToString(), "删除"))
                await WriteLibrary(() => Task.Run(() => db.DeleteReport(chosen.Id), token));
        }
    }

    private async Task ReadReviewAsync(string title, string text)
    {
        var block = LibraryText(text);
        block.IsTextSelectionEnabled = true;
        await ShowDialogAsync(new ContentDialog { Title = title, Content = new ScrollViewer { MaxHeight = 420, Width = 405, Content = block }, CloseButtonText = "关闭" });
    }

    private async Task CardAsync(LibraryDatabase db, ReviewCall[] calls)
    {
        var pick = new ComboBox { Header = "通话", ItemsSource = calls.Select(c => $"{c.File.Created.ToLocalTime():yyyy-MM-dd HH:mm} · {c.File.Source} · {c.File.DisplayTitle}").ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        var card = new TextBox { Header = "记忆卡片", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 150, MaxHeight = 260 };
        var hide = new CheckBox { Content = "不用于跨通话回顾与报告" };
        var hint = LibraryText("");
        var dialog = new ContentDialog { Title = "记忆卡片", Content = new StackPanel { Width = 395, Spacing = 10, Children = { pick, card, hide, hint } },
            PrimaryButtonText = "保存所选", SecondaryButtonText = "返回原稿", CloseButtonText = "取消" };
        var edits = new Dictionary<int, (string Text, bool Hidden)>();
        int index = -1;
        void Load()
        {
            if (pick.SelectedIndex < 0) return;
            if (index >= 0) edits[index] = (card.Text, hide.IsChecked == true);
            index = pick.SelectedIndex;
            var call = calls[index];
            bool edited = edits.TryGetValue(index, out var pending);
            card.Text = edited ? pending.Text : call.CardPreview();
            hide.IsChecked = edited ? pending.Hidden : call.Hidden;
            dialog.IsSecondaryButtonEnabled = call.Draft != null;
        }
        card.TextChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = card.Text.Length <= 8000;
            hint.Text = dialog.IsPrimaryButtonEnabled ? "仅保存当前通话的卡片。关闭后其他修改不保留。" : "请将卡片缩短至 8000 个字符以内。";
        };
        pick.SelectionChanged += (_, _) => Load();
        Load();
        var result = await ShowDialogAsync(dialog);
        if (index < 0 || shielded || exiting) return;
        var selected = calls[index];
        if (result == ContentDialogResult.Secondary) await OpenTranscriptAsync(selected.File, selected.Draft?.Id);
        if (result == ContentDialogResult.Primary)
        {
            string text = card.Text;
            bool hidden = hide.IsChecked == true;
            await WriteLibrary(() => Task.Run(() => db.SaveCard(selected, text, hidden)));
        }
    }

    private async Task TrackAsync(LibraryDatabase db, ReviewCall[] calls)
    {
        var rows = calls.SelectMany(call => call.Tasks.Select(task => (Call: call, Task: task, Topic: db.PromiseTopic(task))))
            .OrderBy(r => r.Topic).ThenBy(r => r.Call.File.Created).ToArray();
        if (rows.Length == 0) { ShowError("请先确认至少一条待办。"); return; }
        var list = new ListView { MaxHeight = 220, ItemsSource = rows.Select(r => $"{r.Topic} · {r.Call.File.Created:MM-dd} · {r.Task}").ToArray(), SelectedIndex = 0 };
        var topic = new TextBox { Header = "填入相同主题串联证据，清空可解除", MaxLength = 120 };
        var quote = LibraryText("");
        void Load()
        {
            if (list.SelectedIndex < 0) return;
            var item = rows[list.SelectedIndex];
            topic.Text = item.Topic;
            var related = rows.Where(r => r.Topic == item.Topic).Select(r => (r.Task.Due, r.Task.Done)).Distinct();
            quote.Text = item.Task.Quote + (item.Topic.Length > 0 && related.Skip(1).Any() ? "\n状态或期限存在变化，请核对各条证据。" : "");
        }
        Load();
        list.SelectionChanged += (_, _) => Load();
        var result = await ShowDialogAsync(new ContentDialog { Title = "跨次追踪承诺", Content = new StackPanel { Width = 390, Spacing = 10, Children = { list, quote, topic } },
            PrimaryButtonText = "保存主题", SecondaryButtonText = "查看证据", CloseButtonText = "取消" });
        if (list.SelectedIndex < 0) return;
        var chosen = rows[list.SelectedIndex].Task;
        if (result == ContentDialogResult.Primary) db.TrackPromise(chosen, topic.Text);
        if (result == ContentDialogResult.Secondary && recordings.FirstOrDefault(f => f.MediaId == chosen.MediaId) is { } source)
            await OpenTranscriptAsync(source, chosen.VersionId, lineId: chosen.LineId);
    }
}
