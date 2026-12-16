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
        public string Title => File.Name;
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
        if (args.ClickedItem is SearchRow row) await OpenTranscriptAsync(row.File, row.Hit.VersionId, row.Hit.StartMs, Search.Text.Trim());
    }

    private async Task OpenTranscriptAsync(RecordingFile file, Guid? versionId = null, long? start = null, string query = "")
    {
        if (Database is not { } db || exiting) return;
        int request = ++openRequest;
        try
        {
            var drafts = await Task.Run(() => db.Versions(file.MediaId));
            if (exiting || request != openRequest) return;
            if (recordings.FirstOrDefault(f => f.MediaId == file.MediaId && f.RecordingId == file.RecordingId) is not { } latest)
                throw new IOException("录制已移除，请刷新录制库。");
            if (drafts.Length == 0 && !string.IsNullOrWhiteSpace(latest.Text) && recordings.Count(f => f.RecordingId == latest.RecordingId) == 1)
                drafts = [new(Guid.Empty, latest.RecordingId, latest.MediaId, latest.Created, "旧版转写", latest.Text, [], latest.Summary)];
            if (versionId != null && !drafts.Any(v => v.Id == versionId)) throw new IOException("转写版本已变化，请重新搜索。");
            transcriptFile = latest;
            if (Nav.SelectedItem as NavigationViewItem != LibraryItem) Nav.SelectedItem = LibraryItem;
            if (activePage != null && activePage != TranscriptPage) pageMotion.Navigate(activePage, TranscriptPage);
            activePage = TranscriptPage;
            if (dockVisible) ShowDock(true);
            PageTitle.Text = "逐字稿";
            TranscriptTitle.Text = latest.Name;
            ToolTipService.SetToolTip(TranscriptTitle, latest.Path);
            versions = drafts;
            VersionPicker.ItemsSource = versions.Select((v, index) => $"v{versions.Length - index} · {v.Created.ToLocalTime():MM-dd HH:mm:ss}").ToArray();
            VersionPicker.Visibility = drafts.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            VersionPicker.SelectedIndex = drafts.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(drafts, v => v.Id == versionId));
            FindSentence.Text = start != null && versionId != null ? query : "";
            DisplayVersion();
            if (start.HasValue && latest.Playable) PlayAt(start.Value);
            else if (latest.Missing) ShowError("原文件缺失，请在录制库的更多操作中重新指定文件。");
        }
        catch (Exception e) when (LibraryError(e)) { ShowError("无法打开逐字稿 · " + e.Message); }
    }

    private void ChooseTranscriptVersion(object sender, SelectionChangedEventArgs e)
    {
        if (VersionPicker.SelectedIndex >= 0 && VersionPicker.SelectedIndex < versions.Length) DisplayVersion();
    }

    private void DisplayVersion()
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
        NoSentences.Text = version == null ? "暂无逐字稿，可从录制库选择 AI 转文字。" : "未识别到语音";
        NoSentences.Visibility = timeline?.Rows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        realized.Clear();
        playingLines.Clear();
        Sentences.ItemsSource = timeline?.Rows;
        FollowPlayback.IsChecked = true;
        UpdateMatches();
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
                Foreground = selected ? new SolidColorBrush(Microsoft.UI.Colors.White) : DesktopWindow.Brush("TimerInk") };
            highlight.Ranges.Add(new TextRange { StartIndex = offset, Length = term.Length });
            block.TextHighlighters.Add(highlight);
            start = offset + term.Length;
        }
    }

    private void FindSentenceChanged(object sender, TextChangedEventArgs args) => UpdateMatches();
    private void UpdateMatches()
    {
        term = FindSentence.Text.Trim();
        found = timeline?.Find(term) ?? [];
        selectedMatch = -1;
        NextMatch.IsEnabled = PreviousMatch.IsEnabled = found.Count > 0;
        MatchCount.Text = term.Length == 0 ? "" : "无结果";
        if (found.Count != 0) SelectMatch(1);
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

    private async void ExportTimeline(object sender, RoutedEventArgs e)
    {
        if (version is not { } selected || transcriptFile is not { } file || sender is not MenuFlyoutItem { Tag: string extension }) return;
        try
        {
            var db = Database;
            if (db != null) file = file with { Bookmarks = db.LoadHistory(file.MediaId).Bookmarks };
            var text = await Task.Run(() => TranscriptExport.Format(file, selected, extension, extension == ".md" ? db?.BookmarkNotes(file.MediaId) : null));
            if (exiting) return;
            var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(file.Name) };
            picker.FileTypeChoices.Add(extension[1..].ToUpperInvariant(), new List<string> { extension });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSaveFileAsync() is not { } target || exiting) return;
            NetworkPolicy.RequireLocal(target.Path);
            await File.WriteAllTextAsync(target.Path, text);
            ShowError("已导出 · " + target.Name);
        }
        catch (Exception error) when (LibraryError(error)) { ShowError("导出失败 · " + error.Message); }
    }
}
