using CallJot.Playback;
using CallJot.Plugins;
using CallJot.Settings;
using CallJot.Shell;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;

namespace CallJot;

public sealed partial class MainWindow
{
    private sealed record SearchRow(RecordingFile File, LibraryHit Hit)
    {
        public string Title => File.DisplayTitle;
        public string Preview => $"{Hit.Field} · {Hit.Snippet}";
        public override string ToString() => $"{Title} · {Preview} · {Action}";
        public string Action => File.Missing ? "文件缺失" : Hit.StartMs is long ms
            ? "回听 " + RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(ms)) : "查看详情";
    }

    private CancellationTokenSource? activeSearch;
    private RecordingFile? transcriptFile;
    private TranscriptVersion[] versions = [];
    private TranscriptVersion? version;
    private TranscriptTimeline? timeline;
    private List<TranscriptTimeline.Match> found = [];
    private int selectedMatch = -1, openRequest;
    private List<int> playingLines = [], nextLines = [];
    private readonly Dictionary<int, Grid> realized = [];
    private string term = "";

    private void InitializeTranscript()
    {
        AppWindow.Changed += (_, e) =>
        {
            if (dockVisible && (e.DidPresenterChange || e.DidSizeChange)) ShowDock(true);
        };
        Sentences.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => FollowPlayback.IsChecked = false), true);
        Sentences.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => FollowPlayback.IsChecked = false), true);
        Sentences.KeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End)
                FollowPlayback.IsChecked = false;
        };
    }

    private void SetSearchLayout(bool searching, bool tiles)
    {
        SearchResults.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        Tiles.Visibility = !searching && tiles ? Visibility.Visible : Visibility.Collapsed;
        ListPanel.Visibility = !searching && !tiles ? Visibility.Visible : Visibility.Collapsed;
        SwitchView.IsEnabled = !searching;
    }

    private async void OpenSearchHit(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not SearchRow row) return;
        if (row.Hit.Field == "截图" && row.Hit.StartMs is long ms && Database is { } db)
        {
            try { await EditBookmarkNotes(db, row.File, ms); }
            catch (Exception e) when (LibraryError(e)) { ShowError(e.Message); }
            return;
        }
        await OpenTranscriptAsync(row.File, row.Hit.VersionId, row.Hit.StartMs, Search.Text.Trim());
    }

    private async Task OpenTranscriptAsync(RecordingFile file, Guid? versionId = null, long? start = null, string query = "", Guid? lineId = null)
    {
        if (Database is not { } db || exiting || shielded) return;
        int request = ++openRequest;
        try
        {
            var drafts = await Task.Run(() => db.Versions(file.MediaId));
            if (exiting || shielded || request != openRequest) return;
            if (recordings.FirstOrDefault(f => f.MediaId == file.MediaId && f.RecordingId == file.RecordingId) is not { } latest)
                throw new IOException("录制已移除，请刷新录制库。");
            if (drafts.Length == 0 && !string.IsNullOrWhiteSpace(latest.Text) && recordings.Count(f => f.RecordingId == latest.RecordingId) == 1)
                drafts = [new(Guid.Empty, latest.RecordingId, latest.MediaId, latest.Created, "旧版转写", latest.Text, [], latest.Summary)];
            int selected = versionId == null ? 0 : Array.FindIndex(drafts, v => v.Id == versionId);
            if (selected < 0) throw new IOException("转写版本已变化，请重新搜索。");
            if (lineId.HasValue)
            {
                var line = drafts[selected].Lines.FirstOrDefault(l => l.Id == lineId) ?? throw new IOException("引用原句已变化，请重新选择。");
                query = line.Text;
                start = line.Precision == TimingPrecision.Unknown ? null : line.StartMs;
            }
            transcriptFile = latest;
            if (Nav.SelectedItem as NavigationViewItem != LibraryItem) Nav.SelectedItem = LibraryItem;
            if (activePage != null && activePage != TranscriptPage) pageMotion.Navigate(activePage, TranscriptPage);
            activePage = TranscriptPage;
            if (dockVisible) ShowDock(true);
            PageTitle.Text = "逐字稿";
            TranscriptTitle.Text = latest.CleanTitle;
            ToolTipService.SetToolTip(TranscriptTitle, latest.Path);
            versions = drafts;
            VersionPicker.ItemsSource = versions.Select((v, index) => $"v{versions.Length - index} · {v.Created.ToLocalTime():MM-dd HH:mm:ss}").ToArray();
            VersionPicker.Visibility = drafts.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            VersionPicker.SelectedIndex = drafts.Length == 0 ? -1 : selected;
            FindSentence.Text = versionId != null && (start.HasValue || lineId.HasValue) ? query : "";
            DisplayVersion(lineId, start);
            if (start.HasValue && latest.Playable) PlayAt(start.Value);
            else if (latest.Missing) ShowError("原文件缺失，请在录制库的更多操作中重新指定文件。");
        }
        catch (Exception e) when (LibraryError(e)) { ShowError("无法打开逐字稿 · " + e.Message); }
    }

    private void ChooseTranscriptVersion(object sender, SelectionChangedEventArgs e)
    {
        if (VersionPicker.SelectedIndex >= 0 && VersionPicker.SelectedIndex < versions.Length) DisplayVersion();
    }

    private void DisplayVersion(Guid? lineId = null, long? startMs = null)
    {
        if (transcriptFile is not { } file) return;
        int i = VersionPicker.SelectedIndex;
        version = i >= 0 && i < versions.Length ? versions[i] : null;
        timeline = version == null ? null : new TranscriptTimeline(version, file.Source is "微信" or "QQ" ? file.Contact : null);
        TranscriptMeta.Text = $"{file.Source} · {file.Contact ?? "未知联系人"} · {file.Duration}" +
            (version == null ? "" : $" · {version.Model} · {timeline!.Rows.Length} 句");
        ExportTranscript.IsEnabled = version != null;
        TranscriptSummary.Text = version?.Summary ?? "";
        SummaryBox.Visibility = string.IsNullOrEmpty(TranscriptSummary.Text) ? Visibility.Collapsed : Visibility.Visible;
        SummaryScroll.Visibility = Visibility.Visible;
        SummaryToggle.Content = current.Settings.English ? "Collapse" : "收起";
        NoSentences.Text = version == null
            ? (current.Settings.English ? "No transcript yet. Run AI transcription from the Library." : "暂无逐字稿，可从录制库选择 AI 转文字。")
            : (current.Settings.English ? "No speech detected" : "未识别到语音");
        NoSentences.Visibility = timeline?.Rows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        realized.Clear();
        playingLines.Clear();
        Sentences.ItemsSource = timeline?.Rows;
        FollowPlayback.IsChecked = true;
        UpdateMatches(lineId, startMs);
    }

    private void ReturnToLibrary()
    {
        openRequest++;
        if (activePage != TranscriptPage) return;
        if (plugins.IsActive(ExtensionId.VideoPlayer, activePlayer)) DetachPlayer();
        pageMotion.Navigate(TranscriptPage, Library);
        activePage = Library;
        PageTitle.Text = "录制库";
        ReloadList();
    }

    private void CopyTranscriptSummary(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TranscriptSummary.Text)) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(TranscriptSummary.Text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Motion.CopySuccess(CopySummary);
            ShowToast(current.Settings.English ? "Summary copied" : "已复制摘要");
        }
        catch (System.Runtime.InteropServices.COMException) { ShowError("无法访问剪贴板"); }
    }

    private void ToggleSummary(object sender, RoutedEventArgs e)
    {
        bool show = SummaryScroll.Visibility != Visibility.Visible;
        SummaryScroll.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SummaryToggle.Content = show ? (current.Settings.English ? "Collapse" : "收起") : (current.Settings.English ? "Expand" : "展开");
        Motion.Pop(SummaryToggle);
    }

    private void CloseTranscript(object sender, RoutedEventArgs e) => ReturnToLibrary();

    private void PlaySentence(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SentenceRow row) return;
        if (row.Line.Precision == TimingPrecision.Unknown) { ShowError("这份旧稿没有逐句时码。"); return; }
        PlayAt(row.Line.StartMs);
    }

    private void PlayAt(long ms)
    {
        if (transcriptFile == null) return;
        var file = Array.Find(recordings, f => f.MediaId == transcriptFile.MediaId && f.RecordingId == transcriptFile.RecordingId);
        if (file == null || !file.Playable) { ShowError("请先重新关联原录制文件。"); return; }
        FollowPlayback.IsChecked = true;
        OpenMedia(file, TimeSpan.FromMilliseconds(ms));
    }

    private void ShowPosition(Guid media, TimeSpan time)
    {
        if (activePage != TranscriptPage || timeline == null) return;
        if (transcriptFile?.MediaId != media) { ClearPlayingLines(); return; }
        timeline.ActiveAt(time.Ticks / TimeSpan.TicksPerMillisecond, nextLines);
        if (playingLines.SequenceEqual(nextLines)) return;
        (playingLines, nextLines) = (nextLines, playingLines);
        foreach (int i in nextLines) PaintRow(i);
        foreach (int i in playingLines) PaintRow(i);
        FollowCurrent();
    }

    private void ClearPlayingLines()
    {
        (playingLines, nextLines) = (nextLines, playingLines);
        playingLines.Clear();
        foreach (int index in nextLines) PaintRow(index);
    }

    private void FollowCurrent()
    {
        if (FollowPlayback.IsChecked == true && playingLines.Count > 0 && timeline != null)
            Sentences.ScrollIntoView(timeline.Rows[playingLines[0]]);
    }
    private void ResumeFollow(object sender, RoutedEventArgs args) => FollowCurrent();

    private void PrepareSentence(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Grid grid) return;
        if (grid.Tag is int old && realized.GetValueOrDefault(old) == grid) realized.Remove(old);
        if (args.InRecycleQueue) return;
        grid.Tag = args.ItemIndex;
        realized[args.ItemIndex] = grid;
        PaintRow(args.ItemIndex);
    }

    private void PaintRow(int index)
    {
        if (!realized.TryGetValue(index, out var grid) || timeline == null || index < 0 || index >= timeline.Rows.Length) return;
        grid.Background = playingLines.Contains(index) ? DesktopWindow.Brush("Mint") : null;
        var block = (TextBlock)grid.Children[1];
        block.TextHighlighters.Clear();
        if (term.Length == 0) return;
        string body = timeline.Rows[index].Body;
        for (int start = 0; start < body.Length;)
        {
            int offset = body.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
            if (offset < 0) break;
            bool selected = selectedMatch >= 0 && found[selectedMatch] == new TranscriptTimeline.Match(index, offset);
            var highlight = new TextHighlighter { Background = DesktopWindow.Brush(selected ? "Accent" : "Mint"),
                Foreground = DesktopWindow.Brush(selected ? "AccentText" : "TimerInk") };
            highlight.Ranges.Add(new TextRange { StartIndex = offset, Length = term.Length });
            block.TextHighlighters.Add(highlight);
            start = offset + term.Length;
        }
    }

    private void FindSentenceChanged(object sender, TextChangedEventArgs args)
    {
        // WinUI can deliver TextChanged after navigation has already selected a specific citation.
        if (term != FindSentence.Text.Trim()) UpdateMatches();
    }

    private void UpdateMatches(Guid? lineId = null, long? startMs = null)
    {
        term = FindSentence.Text.Trim();
        found = timeline?.Find(term) ?? [];
        selectedMatch = -1;
        NextMatch.IsEnabled = PreviousMatch.IsEnabled = found.Count > 0;
        MatchCount.Text = term.Length == 0 ? "" : "无结果";
        if (timeline?.Locate(found, lineId, startMs) is >= 0 and int match) SelectMatch(match + 1);
        foreach (int index in realized.Keys) PaintRow(index);
    }

    private void FindKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        SelectMatch(1);
    }
    private void MoveMatch(object sender, RoutedEventArgs args) => SelectMatch(sender as Button == NextMatch ? 1 : -1);
    private void SelectMatch(int delta)
    {
        if (timeline == null || found.Count == 0) return;
        int old = selectedMatch;
        selectedMatch = (selectedMatch + delta + found.Count) % found.Count;
        if (old >= 0) PaintRow(found[old].Index);
        int index = found[selectedMatch].Index;
        MatchCount.Text = $"{selectedMatch + 1} / {found.Count}";
        FollowPlayback.IsChecked = false;
        Sentences.ScrollIntoView(timeline.Rows[index]);
        PaintRow(index);
    }

    private async void EditSentence(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: SentenceRow row } || version is not { } original || transcriptFile == null) return;
        if (original.Lines.Length == 0) { ShowError("旧版转写没有可编辑的分句，请重新转写。"); return; }
        var line = row.Line;
        var text = new TextBox { Header = "句子", Text = line.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 150 };
        var speaker = new TextBox { Header = "说话人显示名", PlaceholderText = row.Speaker, Text = line.DisplayName ?? "", MaxLength = 64 };
        var track = new CheckBox { Content = "应用到同一声道的所有句子", IsEnabled = line.Channel != SpeechChannel.Mixed };
        var favorite = new CheckBox { Content = "收藏这句话", IsChecked = line.Favorite };
        var note = new TextBox { Header = "批注", Text = line.Annotation ?? "", TextWrapping = TextWrapping.Wrap, MaxLength = 2048 };
        var copy = new Button { Content = "复制本句" };
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(text.Text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                copy.Content = "已复制";
            }
            catch (System.Runtime.InteropServices.COMException) { copy.Content = "复制失败，请重试"; }
        };
        var content = new StackPanel { Width = 380, Spacing = 8, Children = { text, copy, speaker, track, favorite, note } };
        var polish = new Button { Content = "AI 润色本句" };
        var recognize = new Button { Content = "本地重转本句", IsEnabled = line.Precision == TimingPrecision.Segment && transcriptFile.Playable };
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { polish, recognize } });
        bool? operation = null;
        var dialog = new ContentDialog { Title = "编辑分句 · " + row.Time, Content = new ScrollViewer { Content = content },
            PrimaryButtonText = "保存新版本", CloseButtonText = "取消", IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(text.Text) };
        text.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(text.Text);
        polish.Click += (_, _) => { operation = true; dialog.Hide(); };
        recognize.Click += (_, _) => { operation = false; dialog.Hide(); };
        var decision = await ShowDialogAsync(dialog);
        if (exiting || shielded || version != original || decision != ContentDialogResult.Primary && operation == null) return;
        if (operation is bool useChat)
        {
            if (captureBusy) { ShowError("请在录制结束后重试。"); return; }
            if (ai == null && plugins.Enabled(ExtensionId.AI)) LoadAi();
            if (ai is not ILineAssistant assistant) { ShowError("请安装新版 AI 插件。"); return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var proposal = await assistant.SuggestAsync(transcriptFile, line with { Text = text.Text }, useChat, timeout.Token);
                if (exiting || version != original || activePage != TranscriptPage) return;
                if (string.IsNullOrWhiteSpace(proposal)) { ShowError("未生成新文本，原稿已保留。"); return; }
                var comparison = new StackPanel { Width = 380, Spacing = 10 };
                comparison.Children.Add(new TextBlock { Text = "原稿\n" + line.Text, TextWrapping = TextWrapping.Wrap });
                var revised = new TextBox { Header = useChat ? "润色建议" : "本句重转结果", Text = proposal,
                    AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 170 };
                comparison.Children.Add(revised);
                if (await ShowDialogAsync(new ContentDialog { Title = "核对后保存", Content = comparison, PrimaryButtonText = "保存新版本",
                    CloseButtonText = "保留原稿" }) != ContentDialogResult.Primary || exiting || version != original) return;
                text.Text = revised.Text;
            }
            catch (Exception error) { if (!exiting) ShowError("分句处理失败，原稿已保留 · " + error.Message); return; }
        }
        try
        {
            var edited = TranscriptRevision.Edit(original, line.Id, text.Text, speaker.Text, track.IsChecked == true,
                favorite.IsChecked == true, note.Text, transcriptFile.Contact);
            if (edited != original) await SaveRevisionAsync(edited, line.Id);
        }
        catch (ArgumentException error) { ShowError(error.Message); }
    }

    private async Task SaveRevisionAsync(TranscriptVersion revision, Guid? lineId)
    {
        if (Database is not { } db || transcriptFile is not { } file || file.MediaId != revision.MediaId) return;
        try
        {
            await WriteLibrary(() => Task.Run(() => db.SaveVersion(revision)));
            if (exiting || activePage != TranscriptPage || transcriptFile != file) return;
            await OpenTranscriptAsync(file, revision.Id);
            if (lineId != null && timeline?.Rows.FirstOrDefault(r => r.Line.Id == lineId) is { } row) Sentences.ScrollIntoView(row);
        }
        catch (Exception e) when (LibraryError(e)) { ShowError("无法保存版本 · " + e.Message); }
    }

    private async void RestoreTranscript(object sender, RoutedEventArgs args)
    {
        if (version == null || VersionPicker.SelectedIndex <= 0) { ShowError("请先选择一个历史版本。"); return; }
        var selected = version;
        if (await ShowDialogAsync(new ContentDialog { Title = "恢复历史版本？", Content = "所选稿件将成为最新版本，已保存的版本都会保留。",
            PrimaryButtonText = "恢复", CloseButtonText = "取消" }) == ContentDialogResult.Primary && !exiting && version == selected)
            await SaveRevisionAsync(selected with { Id = Guid.NewGuid(), Created = DateTimeOffset.UtcNow }, null);
    }

    private async void ShowFavorites(object sender, RoutedEventArgs args)
    {
        if (timeline == null) return;
        var favorites = timeline.Rows.Where(row => row.Line.Favorite).ToArray();
        if (favorites.Length == 0) { ShowError("可在分句编辑中添加收藏。"); return; }
        var list = new ListView { ItemsSource = favorites.Select(r => r.ToString()).ToArray(), SelectedIndex = 0, MaxHeight = 340 };
        if (await ShowDialogAsync(new ContentDialog { Title = "收藏句", Content = list, PrimaryButtonText = "定位", CloseButtonText = "取消" })
            != ContentDialogResult.Primary || list.SelectedIndex < 0 || exiting) return;
        FollowPlayback.IsChecked = false;
        Sentences.ScrollIntoView(favorites[list.SelectedIndex], ScrollIntoViewAlignment.Leading);
    }

    private async void CompareTranscript(object sender, RoutedEventArgs args)
    {
        if (version == null || versions.Length < 2) { ShowError("至少需要两个版本。"); return; }
        var prior = versions[^1];
        var currentVersion = version == prior ? versions[0] : version;
        var list = new ListView { MaxHeight = 420 };
        var previous = prior.Lines.ToDictionary(line => line.Id);
        foreach (var line in currentVersion.Lines)
        {
            if (previous.Remove(line.Id, out var old) && old == line) continue;
            list.Items.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 410,
                Text = $"原稿　{old?.Text ?? "—"}\n当前　{line.Text}" });
        }
        foreach (var old in previous.Values) list.Items.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 410, Text = "原稿　" + old.Text });
        if (list.Items.Count == 0) list.Items.Add("分句相同");
        await ShowDialogAsync(new ContentDialog { Title = "原稿对照", Content = list, CloseButtonText = "关闭" });
    }

    private async void ProcessTranscript(object sender, RoutedEventArgs args)
    {
        if (version is not { } draft || transcriptFile is not { } file || exiting || shielded) return;
        if (!plugins.Enabled(ExtensionId.TextCleanup)) { Nav.SelectedItem = PluginsItem; ShowError("请安装逐字稿空格整理插件。"); return; }
        try
        {
            if (!await ConfirmLibrary("整理空格？", "仅将此版本的分句文本、标识和时码传给已安装的处理器。保存前可查看结果。", "处理") ||
                exiting || shielded || version != draft) return;
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var processor = plugins.Load<ITextProcessor>(ExtensionId.TextCleanup);
            var output = await Task.Run(() => TextProcessing.ApplyAsync(draft, processor, file.Contact, cancel.Token), cancel.Token).WaitAsync(cancel.Token);
            if (exiting || shielded || version != draft) return;
            if (output == draft) { ShowError("未发现多余空格，未创建新版本。"); return; }
            if (await ConfirmLibrary("保存处理结果为新版本？", output.Text, "另存版本") && !exiting && !shielded && version == draft)
                await SaveRevisionAsync(output, null);
        }
        catch (Exception error) { if (!exiting && !shielded) ShowError("处理失败，原稿已保留 · " + error.Message); }
    }

    private async void ExportTimeline(object sender, RoutedEventArgs e)
    {
        if (version is not { } selected || transcriptFile is not { } file || sender is not MenuFlyoutItem { Tag: string extension }) return;
        try
        {
            await ExportDraftAsync(file, selected, extension);
        }
        catch (Exception error) when (LibraryError(error) || error is TimeoutException or System.Runtime.InteropServices.ExternalException)
        { if (!exiting && !shielded) ShowError("导出失败 · " + error.Message); }
    }
}
