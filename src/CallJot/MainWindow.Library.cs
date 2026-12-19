using System.Runtime.InteropServices;
using CallJot.Settings;
using CallJot.Shell;
using CallJot.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace CallJot;

public sealed partial class MainWindow
{
    private Task libraryWork = Task.CompletedTask;

    private void FileMenuChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        ((Button)sender).IsEnabled = Database != null;

    private void ShowFileMenu(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        if (button.DataContext is not RecordingFile file || Database is not { } db) return;
        var menu = new MenuFlyout();
        AddAction(menu, "查看逐字稿与导出", "\uE8A5", () => OpenTranscriptAsync(file));
        AddAction(menu, "裁剪、合并与转码…", "\uE8C6", file.Playable && !captureBusy ? () => EditMediaAsync(file) : null);
        AddAction(menu, "书签备注", "\uE70B", () => EditBookmarkNotes(db, file));
        AddAction(menu, "移入本机加密库…", "\uE72E", file.Playable && !file.Referenced && !file.Protected && !captureBusy ? () => SealCallAsync(db, file) : null);
        AddAction(menu, "关联联系人", "\uE77B", () => ManageContacts(file));
        AddAction(menu, "标题、标签和收藏", "\uE8EC", () => ManageLabels(db, file));
        AddAction(menu, file.Protected ? "解除重要项目保护" : "保护重要项目", "\uE72E", () =>
            ChangeFile(() => db.SetProtection(file, !file.Protected), file.Protected ? "已解除保护" : "已保护此通话"));
        if (file.Missing)
            AddAction(menu, "重新指定文件…", "\uE71B", async () =>
            {
                var path = await PickFile(Path.GetExtension(file.Path));
                if (path != null && await ConfirmLibrary("重新指定文件？", $"原路径\n{file.Path}\n\n新路径\n{path}\n\n请确认是同一份录制。书签和播放进度将关联到新路径。", "关联"))
                    await ChangeFile(() => db.Relink(file, path), "已重新关联录制");
            });
        else if (!file.Referenced && !file.TextOnly)
        {
            if (!string.IsNullOrWhiteSpace(file.Title)) AddAction(menu, "按确认标题重命名…", "\uE8AC", async () =>
            {
                string next = TranscriptReview.SuggestedName(file);
                if (next == file.Name) { ShowError("文件名已与标题一致"); return; }
                if (!await ConfirmLibrary("按标题重命名？", $"{file.Name} → {next}", "确认重命名")) return;
                await ChangeFile(() => db.Rename(file, next), "已按标题重命名");
                if (!exiting && await ConfirmLibrary("重命名完成", next, "撤销重命名"))
                {
                    var changed = db.Query().Single(f => f.MediaId == file.MediaId && f.Name == next);
                    await ChangeFile(() => db.Rename(changed, file.Name), "已恢复原文件名");
                }
            });
            AddAction(menu, "重命名…", "\uE8AC", async () =>
            {
                if (await EditFileName(file.Path, false) is { } name)
                    await ChangeFile(() => db.Rename(file, name), "已重命名 · " + name);
            });
            AddAction(menu, "移动到…", "\uE8DE", async () =>
            {
                if (await PickFolder("移到此文件夹") is { } folder)
                    await ChangeFile(() => db.Move(file, folder), "已移到 · " + folder);
            });
            menu.Items.Add(new MenuFlyoutSeparator());
            AddAction(menu, "保留逐字稿，仅回收媒体…", "\uE8A5", async () =>
            {
                if (await ConfirmLibrary("仅回收媒体？", "原媒体移至回收站。逐字稿、摘要、书签和截帧继续保存在资料库中。", "保留文字"))
                    await ChangeFile(() => db.Recycle(file, true), "已保留逐字稿");
            });
            AddAction(menu, "移至回收站…", "\uE74D", async () =>
            {
                if (await ConfirmLibrary("移至回收站？", $"{file.Path}\n\n可从录制库的“资料库管理”中还原。", "移至回收站"))
                    await ChangeFile(() => db.Recycle(file), "已移至回收站 · " + file.Name);
            });
        }
        menu.ShowAt(button);
    }

    private LabelFilter labelFilter = new();
    private static readonly int[] LightLabelPalette = [0, 0xD74556, 0xDA691F, 0xB88900, 0x228E5B, 0x2D70BE, 0x8B4EC0];
    private static readonly int[] DarkLabelPalette = [0, 0xFF7B89, 0xFFA15C, 0xF0C954, 0x5AD094, 0x6BB0FF, 0xC896F5];

    private static void RenderLabel(TextBlock label, int color)
    {
        string name = RecordingLabels.Colors[color];
        label.Text = Appearance.HighContrast ? $"[{name}]" : "●";
        var palette = Appearance.Dark ? DarkLabelPalette : LightLabelPalette;
        label.Foreground = Appearance.HighContrast ? DesktopWindow.Brush("TimerInk") : new Microsoft.UI.Xaml.Media.SolidColorBrush(Appearance.Rgb(palette[color]));
        AutomationProperties.SetName(label, name);
        ToolTipService.SetToolTip(label, name);
    }

    private void LabelChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not StackPanel panel) return;
        var file = args.NewValue switch { RecordingFile f => f, SearchRow row => row.File, _ => null };
        panel.Children.Clear();
        if (file == null || (!file.Pinned && !file.Favorite && file.LabelColor <= 0))
        {
            panel.Visibility = Visibility.Collapsed;
            return;
        }
        panel.Visibility = Visibility.Visible;
        if (file.LabelColor > 0)
        {
            var dot = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            RenderLabel(dot, file.LabelColor);
            panel.Children.Add(dot);
        }
        if (file.Pinned)
        {
            string tip = current.Settings.English ? "Pinned" : "已置顶";
            var pin = new FontIcon { Glyph = "\uE718", FontSize = 12, Foreground = DesktopWindow.Brush("Accent"), VerticalAlignment = VerticalAlignment.Center };
            ToolTipService.SetToolTip(pin, tip);
            AutomationProperties.SetName(pin, tip);
            panel.Children.Add(pin);
        }
        if (file.Favorite)
        {
            string tip = current.Settings.English ? "Favorite" : "已收藏";
            var star = new FontIcon { Glyph = "\uE735", FontSize = 12, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Appearance.Rgb(Appearance.Dark ? 0xF0C954 : 0xB88900)), VerticalAlignment = VerticalAlignment.Center };
            ToolTipService.SetToolTip(star, tip);
            AutomationProperties.SetName(star, tip);
            panel.Children.Add(star);
        }
    }

    private void MetaChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not StackPanel panel) return;
        panel.Children.Clear();
        if (args.NewValue is not RecordingFile file) { panel.Visibility = Visibility.Collapsed; return; }
        panel.Visibility = Visibility.Visible;
        bool en = current.Settings.English;
        var parts = new List<string>();
        if (file.Format.Length > 0) parts.Add(file.Format);
        if (file.Source.Length > 0) parts.Add(file.Source);
        if (file.Length.HasValue) parts.Add(file.Duration);
        if (!file.Missing) parts.Add(file.Size);
        if (file.SplitChannels == true) parts.Add(en ? "Split" : "双轨");
        var meta = new TextBlock
        {
            Text = string.Join(" · ", parts),
            FontSize = 12,
            Foreground = DesktopWindow.Brush("Subtle"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(meta, FontNumeralAlignment.Tabular);
        panel.Children.Add(meta);
        if (file.Status != "已保存")
        {
            panel.Children.Add(new TextBlock { Text = "·", FontSize = 12, Foreground = DesktopWindow.Brush("Subtle"), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock
            {
                Text = file.Status,
                FontSize = 12,
                Foreground = DesktopWindow.Brush(file.Status is "中断" or "不可读取" or "文件缺失" ? "Danger" : "Subtle"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        var tags = file.Tags.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tags.Length > 0)
        {
            string tagText = string.Join("  ", tags.Take(2).Select(t => $"#{t}")) + (tags.Length > 2 ? $"  +{tags.Length - 2}" : "");
            panel.Children.Add(new TextBlock
            {
                Text = tagText,
                FontSize = 11.5,
                Foreground = DesktopWindow.Brush("Subtle"),
                Opacity = 0.8,
                MaxWidth = 180,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
    }

    private void TagsChanged(FrameworkElement sender, DataContextChangedEventArgs args) => MetaChanged(sender, args);

    private void RefreshFilterChips()
    {
        ActiveFilters.Children.Clear();
        if (!labelFilter.Active) { ActiveFilters.Visibility = Visibility.Collapsed; return; }
        ActiveFilters.Visibility = Visibility.Visible;
        void AddChip(string text, Action remove)
        {
            var close = new FontIcon { Glyph = "\uE711", FontSize = 10, Foreground = DesktopWindow.Brush("Accent") };
            var chip = new Button
            {
                Padding = new(9, 2, 8, 2), MinHeight = 0, CornerRadius = new(12),
                Background = DesktopWindow.Brush("Mint"), BorderBrush = DesktopWindow.Brush("Accent"), BorderThickness = new(1),
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { new TextBlock { Text = text, FontSize = 12, Foreground = DesktopWindow.Brush("Accent") }, close } }
            };
            chip.Click += (_, _) => { remove(); LabelFilters.IsChecked = labelFilter.Active; FilterFiles(); };
            ActiveFilters.Children.Add(chip);
        }
        bool en = current.Settings.English;
        if (labelFilter.Color >= 0) AddChip(RecordingLabels.Colors[labelFilter.Color], () => labelFilter = labelFilter with { Color = -1 });
        if (labelFilter.Favorite) AddChip(en ? "Favorite" : "已收藏", () => labelFilter = labelFilter with { Favorite = false });
        if (labelFilter.Pinned) AddChip(en ? "Pinned" : "已置顶", () => labelFilter = labelFilter with { Pinned = false });
        if (labelFilter.Tag.Length > 0) AddChip(en ? $"Tag: {labelFilter.Tag}" : $"标签: {labelFilter.Tag}", () => labelFilter = labelFilter with { Tag = "" });
        var clear = new Button { Padding = new(8, 2, 8, 2), MinHeight = 0, Style = (Style)Application.Current.Resources["QuietButton"], Content = new TextBlock { Text = en ? "Clear all" : "清除全部", FontSize = 12, Foreground = DesktopWindow.Brush("Subtle") } };
        clear.Click += (_, _) => { labelFilter = new(); LabelFilters.IsChecked = false; FilterFiles(); };
        ActiveFilters.Children.Add(clear);
        Motion.Reveal(ActiveFilters, offset: 4);
    }

    private static ComboBox LabelColorPicker(int selected, bool filter)
    {
        var picker = new ComboBox { Header = "色标", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (filter) picker.Items.Add("全部色标");
        picker.Items.Add(RecordingLabels.Colors[0]);
        for (int i = 1; i < RecordingLabels.Colors.Length; i++)
        {
            var marker = new TextBlock();
            RenderLabel(marker, i);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { marker } };
            if (!Appearance.HighContrast) row.Children.Add(new TextBlock { Text = RecordingLabels.Colors[i] });
            AutomationProperties.SetName(row, RecordingLabels.Colors[i]);
            picker.Items.Add(row);
        }
        picker.SelectedIndex = selected + (filter ? 1 : 0);
        return picker;
    }

    private async void ChooseLabelFilter(object sender, RoutedEventArgs args)
    {
        LabelFilters.IsChecked = labelFilter.Active;
        var color = LabelColorPicker(labelFilter.Color, true);
        var favorite = new CheckBox { Content = "仅收藏", IsChecked = labelFilter.Favorite };
        var pinned = new CheckBox { Content = "仅置顶", IsChecked = labelFilter.Pinned };
        var tags = recordings.SelectMany(f => f.Tags.Split('、', StringSplitOptions.RemoveEmptyEntries))
            .Append(labelFilter.Tag).Where(t => t.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var tag = new ComboBox { Header = "标签", ItemsSource = new[] { "全部标签" }.Concat(tags).ToArray(),
            SelectedIndex = Array.FindIndex(tags, t => t.Equals(labelFilter.Tag, StringComparison.OrdinalIgnoreCase)) + 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dialog = new ContentDialog { Title = "组合筛选", PrimaryButtonText = "应用", SecondaryButtonText = "清除筛选", CloseButtonText = "取消",
            Content = new StackPanel { Width = 320, Spacing = 12, Children = { tag, color,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { favorite, pinned } } } } };
        var result = await ShowDialogAsync(dialog);
        if (result == ContentDialogResult.None) return;
        labelFilter = result == ContentDialogResult.Secondary ? new() : new(color.SelectedIndex - 1, favorite.IsChecked == true,
            pinned.IsChecked == true, tag.SelectedIndex > 0 ? tags[tag.SelectedIndex - 1] : "");
        LabelFilters.IsChecked = labelFilter.Active;
        FilterFiles();
    }

    private async Task<bool> ManageLabels(LibraryDatabase db, RecordingFile file)
    {
        var title = new TextBox { Header = "录制标题", PlaceholderText = file.Name, Text = file.Title ?? "", MaxLength = 128 };
        var tags = new TextBox { Header = "标签 · 用逗号分隔", Text = file.Tags };
        var favorite = new CheckBox { Content = "收藏", IsChecked = file.Favorite };
        var pin = new CheckBox { Content = "置顶", IsChecked = file.Pinned };
        var color = LabelColorPicker(file.LabelColor, false);
        var suggest = new Button { Content = "从逐字稿生成建议" };
        var info = new TextBlock { Text = "只修改资料库，不更改原文件名。", TextWrapping = TextWrapping.Wrap };
        var editor = new ContentDialog { Title = "标题、标签和收藏", PrimaryButtonText = "保存", CloseButtonText = "取消",
            Content = new StackPanel { Width = 370, Spacing = 10, Children = { title, tags, color, suggest,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { favorite, pin } }, info } } };
        suggest.Click += async (_, _) =>
        {
            suggest.IsEnabled = false;
            try
            {
                var candidate = await Task.Run(() => RecordingLabels.Suggest(file with { Title = null, Tags = "" }, db.Versions(file.MediaId).FirstOrDefault()));
                if (candidate.Title.Length == 0) { info.Text = "请先转写录音。"; return; }
                title.Text = candidate.Title;
                tags.Text = candidate.Tags;
                info.Text = "本机提取的建议，请核对后保存。";
            }
            catch (Exception e) when (LibraryError(e)) { info.Text = e.Message; }
            finally { suggest.IsEnabled = true; }
        };
        RecordingLabels Read() => new(title.Text, tags.Text, favorite.IsChecked == true, pin.IsChecked == true, color.SelectedIndex);
        editor.PrimaryButtonClick += (_, args) =>
        {
            try { Read().Normalize(); }
            catch (ArgumentException e) { args.Cancel = true; info.Text = e.Message; }
        };
        if (await ShowDialogAsync(editor) != ContentDialogResult.Primary || exiting || shielded) return false;
        var values = Read();
        await ChangeFile(() => db.SetLabels(file, values), "已更新录制信息");
        return true;
    }

    private async Task EditBookmarkNotes(LibraryDatabase db, RecordingFile file, long? initialMs = null)
    {
        var marks = db.LoadHistory(file.MediaId).Bookmarks;
        if (marks.Length == 0) { ShowError("请先在播放器或录制时添加书签。"); return; }
        var notes = db.BookmarkNotes(file.MediaId);
        var select = new ComboBox { Header = "书签时间", ItemsSource = marks.Select(t => $"{RecordingFile.FormatDuration(t)}.{t.Milliseconds:000}").ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var note = new TextBox { Header = "备注", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, MaxLength = 2048,
            Text = notes.GetValueOrDefault(marks[0]) ?? "" };
        var body = new StackPanel { Spacing = 10, MinWidth = 320 };
        body.Children.Add(select);
        body.Children.Add(note);
        int index = Math.Max(0, Array.FindIndex(marks, m => m.Ticks / TimeSpan.TicksPerMillisecond == initialMs));
        select.SelectedIndex = index;
        note.Text = notes.GetValueOrDefault(marks[index]) ?? "";
        var image = new Image { MaxWidth = 340, MaxHeight = 185 };
        var recognize = new Button { Content = "本机识字" };
        var words = new TextBox { Header = "截图文字 · 保存后可检索", TextWrapping = TextWrapping.Wrap, MaxHeight = 120, AcceptsReturn = true };
        using var cancel = new CancellationTokenSource();
        var recognized = new Dictionary<TimeSpan, (byte[] Image, string Text)>();
        void RememberText()
        {
            if (recognized.TryGetValue(marks[index], out var previous)) recognized[marks[index]] = (previous.Image, words.Text);
        }
        var toggle = new Button();
        var playback = new Button { Content = "从书签回放", IsEnabled = file.Playable && !captureBusy };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.Add(playback);
        controls.Children.Add(toggle);
        controls.Children.Add(recognize);
        body.Children.Add(image);
        body.Children.Add(controls);
        body.Children.Add(words);
        var hidden = new Dictionary<TimeSpan, bool>();
        void RefreshPicture()
        {
            var time = marks[index];
            var picture = db.BookmarkImage(file.MediaId, time);
            bool hide = hidden.GetValueOrDefault(time, picture.Hidden);
            toggle.Visibility = picture.Image != null || picture.Hidden ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = hide ? "恢复截帧" : "删除截帧";
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            recognize.Visibility = hide || picture.Image == null ? Visibility.Collapsed : Visibility.Visible;
            words.Text = recognized.TryGetValue(time, out var pending) ? pending.Text : db.OcrText(file.MediaId, time) ?? "";
            words.IsReadOnly = !recognized.ContainsKey(time);
            words.Visibility = words.Text.Length > 0 && !hide ? Visibility.Visible : Visibility.Collapsed;
            if (hide || picture.Image == null) return;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            using var stream = new MemoryStream(picture.Image).AsRandomAccessStream();
            bitmap.SetSource(stream);
            image.Source = bitmap;
            image.Visibility = Visibility.Visible;
        }
        recognize.Click += async (_, _) =>
        {
            recognize.IsEnabled = select.IsEnabled = toggle.IsEnabled = false;
            try
            {
                if (db.BookmarkImage(file.MediaId, marks[index]).Image is not { } png) return;
                var text = await BookmarkOcr.RecognizeAsync(png, cancel.Token);
                if (exiting || shielded || cancel.IsCancellationRequested) return;
                if (text.Length == 0) { recognize.Content = "未识别 · 重试"; return; }
                recognized[marks[index]] = (png, text);
                RefreshPicture();
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception e) when (LibraryError(e)) { words.Text = e.Message; words.IsReadOnly = true; words.Visibility = Visibility.Visible; }
            finally { recognize.IsEnabled = select.IsEnabled = toggle.IsEnabled = true; }
        };
        RefreshPicture();
        toggle.Click += (_, _) =>
        {
            hidden[marks[index]] = !hidden.GetValueOrDefault(marks[index], db.BookmarkImage(file.MediaId, marks[index]).Hidden);
            RefreshPicture();
        };
        playback.Click += (_, _) => OpenMedia(file, marks[index]);
        var edits = new Dictionary<TimeSpan, string>();
        void Capture() { edits[marks[index]] = note.Text.Trim(); RememberText(); }
        select.SelectionChanged += (_, _) =>
        {
            if (select.SelectedIndex < 0) return;
            Capture();
            index = select.SelectedIndex;
            note.Text = edits.GetValueOrDefault(marks[index]) ?? notes.GetValueOrDefault(marks[index]) ?? "";
            RefreshPicture();
        };
        var choice = await ShowDialogAsync(new ContentDialog { Title = "书签备注", Content = new ScrollViewer { Content = body, MaxHeight = 450 }, PrimaryButtonText = "保存", CloseButtonText = "取消" });
        cancel.Cancel();
        if (choice != ContentDialogResult.Primary || exiting || shielded) return;
        Capture();
        await WriteLibrary(() => Task.Run(() =>
        {
            foreach (var (time, hide) in hidden) db.HideBookmarkImage(file.MediaId, time, hide);
            foreach (var (time, value) in recognized)
                if (!hidden.GetValueOrDefault(time) && !string.IsNullOrWhiteSpace(value.Text)) db.SaveOcr(file.MediaId, time, value.Image, value.Text);
            foreach (var (time, value) in edits)
                if (value != (notes.GetValueOrDefault(time) ?? "")) db.SaveBookmarkNote(file.MediaId, time, value);
        }));
        FilterFiles();
    }

    private async Task SpaceAndRetentionAsync(LibraryDatabase db)
    {
        var report = await Task.Run(db.Space);
        if (exiting) return;
        var body = new StackPanel { Width = 380, Spacing = 10 };
        foreach (var (name, bytes) in new[] { ("音频", report.Audio), ("视频", report.Video), ("截帧（含可恢复）", report.Screenshots),
            ("本地模型", report.Models), ("本机加密库", report.Encrypted), ("回收站", report.Trash), ("仅引用（不计入清理）", report.References) })
            body.Children.Add(LibraryText($"{name}　{RecordingFile.FormatSize(bytes)}"));
        int[] days = [0, 7, 30, 90, 180, 365];
        var retention = new ComboBox { Header = "保留期限", ItemsSource = days.Select(d => d == 0 ? "关闭" : $"{d} 天").ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(days, current.Settings.RetentionDays)) };
        body.Children.Add(retention);
        body.Children.Add(LibraryText("仅预览超期项目。确认后移至回收站，已保护、置顶或收藏的通话不会被清理。"));
        var settings = new ContentDialog { Title = "空间与保留期限", Content = body, PrimaryButtonText = "保存并预览", CloseButtonText = "取消" };
        if (await ShowDialogAsync(settings) != ContentDialogResult.Primary || exiting) return;
        int keep = days[retention.SelectedIndex];
        if (!await Configure(current.Settings with { RetentionDays = keep }) || keep == 0) return;
        var now = DateTimeOffset.Now;
        var candidates = await Task.Run(() => db.PreviewRetention(keep, now));
        var eligible = candidates.Where(c => c.Reason == null).ToArray();
        var preview = new ContentDialog { Title = $"可回收 {eligible.Length} 份 · 跳过 {candidates.Length - eligible.Length} 份",
            Content = new ListView { ItemsSource = candidates, MaxHeight = 340, SelectionMode = ListViewSelectionMode.None },
            PrimaryButtonText = "移至回收站", IsPrimaryButtonEnabled = eligible.Length > 0 && !captureBusy, CloseButtonText = "取消" };
        if (exiting || await ShowDialogAsync(preview) != ContentDialogResult.Primary || exiting || captureBusy) return;
        DetachPlayer();
        var errors = new List<string>();
        await WriteLibrary(() => Task.Run(() =>
        {
            foreach (var candidate in eligible)
            {
                try { db.RetainRecycle(candidate.File, keep, now); }
                catch (Exception e) when (LibraryError(e)) { errors.Add(candidate.File.Name + " · " + e.Message); }
            }
        }));
        if (exiting) return;
        ReloadList();
        ShowError($"已回收 {eligible.Length - errors.Count} 份，可在回收站还原。" + string.Join("\n", errors));
    }

    private async Task ImportMediaAsync(LibraryDatabase db)
    {
        var picker = new FileOpenPicker();
        foreach (string extension in new[] { ".wav", ".mp3", ".m4a", ".flac", ".opus", ".mp4", ".wmv" }) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        int generation = privacyGeneration;
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count == 0 || !CanPresent(generation)) return;
        var choice = await ShowDialogAsync(new ContentDialog { Title = $"导入 {files.Count} 个文件", Content = "复制到录制目录会额外占用空间。仅引用时不移动或删除原件。",
            PrimaryButtonText = "复制到录制目录", SecondaryButtonText = "仅引用", CloseButtonText = "取消" });
        if (choice == ContentDialogResult.None || exiting) return;
        string? directory = choice == ContentDialogResult.Primary ? current.Settings.OutputDirectory : null;
        using var cancel = new CancellationTokenSource();
        int count = 0;
        try
        {
            foreach (var file in files)
            {
                if (!CanPresent(generation)) break;
                var progress = new ContentDialog { Title = "正在校验媒体", Content = file.Name, CloseButtonText = "取消导入" };
                progress.CloseButtonClick += (_, _) => cancel.Cancel();
                var shown = ShowDialogAsync(progress);
                var path = file.Path;
                async Task<bool> Decide(RecordingFile match)
                {
                    var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            progress.Hide();
                            await shown;
                            answer.TrySetResult(CanPresent(generation) && !cancel.IsCancellationRequested && await ConfirmLibrary("发现相同内容",
                                $"{match.Name}\n保留独立记录？原件不会被删除。", "仍然导入") && !exiting);
                        }
                        catch (Exception e) { answer.TrySetException(e); }
                    })) return false;
                    return await answer.Task;
                }
                try
                {
                    await WriteLibrary(async () =>
                    {
                        if (await Task.Run(() => db.ImportMediaAsync(path, directory, Decide, cancel.Token)) != null) count++;
                    });
                }
                finally { if (!shown.IsCompleted) progress.Hide(); await shown; }
                cancel.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) { }
        finally { if (!exiting) { ReloadList(); ShowError($"已导入 {count} 个文件"); } }
    }

    private void ShowLibraryMenu(object sender, RoutedEventArgs args)
    {
        var menu = new MenuFlyout();
        var db = Database;
        AddAction(menu, "本机加密库", "\uE72E", db == null ? null : () => PrivateLibraryAsync(db));
        AddAction(menu, "联系人与通话时间线", "\uE77B", db == null ? null : () => ManageContacts(null));
        AddAction(menu, "跨通话回顾", "\uE9D2", db == null ? null : () => CrossCallReviewAsync(db));
        AddAction(menu, "项目复盘与分享", "\uE8F1", db == null ? null : () => ProjectWorkspaceAsync(db));
        AddAction(menu, "通话日历", "\uE787", db == null ? null : () => CallCalendarAsync(db));
        AddAction(menu, "待办与承诺", "\uE73A", db == null ? null : () => ManageCommitments(db, null));
        AddAction(menu, "导入音视频…", "\uE8E5", db == null ? null : () => ImportMediaAsync(db));
        AddAction(menu, "监听本机文件夹…", "\uE8B7", ChooseWatchFolderAsync);
        AddAction(menu, "分组与批量整理", "\uE762", db == null ? null : () => OrganizeAsync(db));
        AddAction(menu, "空间统计与保留期限", "\uE977", db == null ? null : () => SpaceAndRetentionAsync(db));
        AddAction(menu, "历史录音自动压缩…", "\uE74E", db == null ? null : () => CompressionSettingsAsync(db));
        AddAction(menu, "笔记库自动归档…", "\uE8B7", db == null ? null : ConfigureVaultAsync);
        AddAction(menu, "回收站", "\uE74D", db == null ? null : () => OpenRecycleBin(db));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddAction(menu, "加密备份…", "\uE72E", db == null ? null : () => BackupLibrary(db, true));
        AddAction(menu, "恢复加密备份…", "\uE785", db == null ? null : () => RestoreLibrary(db, true));
        AddAction(menu, "备份资料库…", "\uE74E", db == null ? null : () => BackupLibrary(db));
        AddAction(menu, "从备份恢复…", "\uE777", db == null ? null : () => RestoreLibrary(db));
        AddAction(menu, "重建搜索索引", "\uE721", db == null ? null : async () =>
        {
            await WriteLibrary(() => Task.Run(db.RebuildSearch));
            FilterFiles();
            ShowError("搜索索引已重建");
        });
        AddAction(menu, "迁移诊断与回退", "\uE9D9", MigrationDiagnostics);
        menu.ShowAt((Button)sender);
    }

    private static bool LibraryError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or NotSupportedException or SqliteException or COMException;

    private void AddAction(MenuFlyout menu, string text, string glyph, Func<Task>? action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = action != null };
        menu.Items.Add(item);
        if (action == null) return;
        item.Click += (_, _) => RunLibraryAction(action);
    }

    private async void RunLibraryAction(Func<Task> action)
    {
        if (exiting || shielded || !Nav.IsEnabled) return;
        Nav.IsEnabled = false;
        try { await action(); }
        catch (Exception error) when (LibraryError(error))
        {
            if (!exiting && !shielded) ShowError((current.Settings.English ? "Library error · " : "资料库操作失败 · ") + error.Message);
        }
        finally { if (!exiting) Nav.IsEnabled = true; }
    }

    // Exit waits for writes, never for a user to dismiss a picker or dialog.
    private async Task WriteLibrary(Func<Task> write)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        libraryWork = done.Task;
        try { await write(); }
        finally { done.SetResult(); }
    }

    private async Task ChangeFile(Action change, string message)
    {
        if (exiting) return;
        DetachPlayer();
        await WriteLibrary(() => Task.Run(change));
        if (exiting) return;
        ReloadList();
        ShowError(message);
    }

    private async Task<string?> PickFolder(string action)
    {
        if (shielded || exiting) return null;
        int generation = privacyGeneration;
        var picker = new FolderPicker { CommitButtonText = action };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        return CanPresent(generation) ? folder?.Path : null;
    }

    private async Task<string?> PickFile(string extension)
    {
        if (shielded || exiting) return null;
        int generation = privacyGeneration;
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        return CanPresent(generation) ? file?.Path : null;
    }

    private static TextBlock LibraryText(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    private async Task<bool> ConfirmLibrary(string title, string message, string accept) =>
        !exiting && await ShowDialogAsync(new ContentDialog
        {
            Title = title, Content = new ScrollViewer { Content = LibraryText(message) },
            PrimaryButtonText = accept, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        }) == ContentDialogResult.Primary && !exiting;

    private async Task<string?> EditFileName(string path, bool restore)
    {
        bool conflict = restore && await Task.Run(() => Path.Exists(path) || Path.Exists(path + ".interrupted"));
        if (exiting) return null;
        string extension = Path.GetExtension(path);
        string original = Path.GetFileName(path);
        var field = new TextBox { Header = $"文件名（保留 {extension} 扩展名）", Text = original, MinWidth = 320 };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(LibraryText(path));
        if (conflict) body.Children.Add(LibraryText("原位置已有同名文件，请输入新名称。现有文件将保留。"));
        body.Children.Add(field);
        var dialog = new ContentDialog
        {
            Title = restore ? "还原到原文件夹" : "重命名", Content = new ScrollViewer { Content = body },
            PrimaryButtonText = restore ? "还原" : "重命名", CloseButtonText = "取消",
            IsPrimaryButtonEnabled = restore && !conflict
        };
        field.TextChanged += (_, _) =>
        {
            var name = field.Text.Trim();
            dialog.IsPrimaryButtonEnabled = name.Length > extension.Length && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                && (restore || name != original) && (!conflict || !name.Equals(original, StringComparison.OrdinalIgnoreCase));
        };
        dialog.Opened += (_, _) => { field.Focus(FocusState.Programmatic); field.Select(0, original.Length - extension.Length); };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary ? field.Text.Trim() : null;
    }

    private async Task OpenRecycleBin(LibraryDatabase db)
    {
        string? error = null;
        while (!exiting)
        {
            var files = await Task.Run(() => db.Query(trash: true));
            if (exiting) return;
            var body = new StackPanel { Spacing = 12, MinWidth = 340 };
            if (error != null) body.Children.Add(new ScrollViewer { MaxHeight = 80, Content = LibraryText(error) });
            if (files.Length == 0) body.Children.Add(LibraryText("回收站为空"));
            var list = new ListView
            {
                ItemsSource = files, SelectionMode = ListViewSelectionMode.Single, MaxHeight = 260,
                ItemTemplate = (DataTemplate)Root.Resources["RecycledTemplate"]
            };
            AutomationProperties.SetName(list, "回收站文件和原路径");
            var empty = new Button { Content = "清空回收站…", IsEnabled = files.Length > 0 };
            body.Children.Add(list);
            body.Children.Add(empty);
            var dialog = new ContentDialog
            {
                Title = $"回收站 · {files.Length:N0} 条", Content = body, CloseButtonText = "关闭",
                PrimaryButtonText = "还原…", SecondaryButtonText = "永久删除…",
                IsPrimaryButtonEnabled = false, IsSecondaryButtonEnabled = false
            };
            list.SelectionChanged += (_, _) =>
            {
                dialog.IsPrimaryButtonEnabled = list.SelectedItem is RecordingFile { Missing: false };
                dialog.IsSecondaryButtonEnabled = list.SelectedItem != null;
            };
            bool clear = false;
            empty.Click += (_, _) => { clear = true; dialog.Hide(); };
            var result = await ShowDialogAsync(dialog);
            if (exiting || (!clear && result == ContentDialogResult.None)) return;
            error = null;
            try
            {
                if (clear)
                {
                    if (await ConfirmLibrary("清空回收站？", $"将永久删除 {files.Length:N0} 份媒体。仅文字项目保留逐字稿及附件，其他项目同时删除书签和文字。无法撤销。", "永久删除全部"))
                        await WriteLibrary(() => Task.Run(() => { foreach (var file in files) db.Purge(file); }));
                }
                else if (list.SelectedItem is RecordingFile selected)
                {
                    if (result == ContentDialogResult.Primary)
                    {
                        if (await EditFileName(selected.OriginalPath!, true) is { } name)
                            await ChangeFile(() => db.RestoreFile(selected, name), "已还原 · " + name);
                    }
                    else if (await ConfirmLibrary("永久删除此录制？", selected.OriginalPath + (selected.TextOnly ? "\n仅永久删除媒体，逐字稿和附件将保留。" : "\n录制和书签将永久删除，无法撤销。"), "永久删除"))
                        await WriteLibrary(() => Task.Run(() => db.Purge(selected)));
                }
            }
            catch (Exception ex) when (LibraryError(ex)) { error = "操作未完成，请重试 · " + ex.Message; }
        }
    }

    private bool CanArchive()
    {
        if (exiting) return false;
        if (!captureBusy) return true;
        ShowError("请在录制结束后再备份或恢复资料库");
        return false;
    }

    private async Task<string?> BackupPassword(bool creating)
    {
        var pass = new PasswordBox { Header = "备份口令", PasswordRevealMode = PasswordRevealMode.Hidden };
        var repeat = new PasswordBox { Header = "再次输入", PasswordRevealMode = PasswordRevealMode.Hidden, Visibility = creating ? Visibility.Visible : Visibility.Collapsed };
        var dialog = new ContentDialog { Title = creating ? "创建加密备份" : "解锁备份", PrimaryButtonText = "继续", CloseButtonText = "取消",
            Content = new StackPanel { Width = 360, Spacing = 10, Children = { pass, repeat,
                LibraryText(creating ? "至少 12 个字符。请妥善保存口令，丢失后无法重置。加密仅适用于此备份文件。" : "恢复后录制与资料库以普通文件保存。") } }, IsPrimaryButtonEnabled = false };
        void Validate() => dialog.IsPrimaryButtonEnabled = creating ? pass.Password.Length >= 12 && pass.Password == repeat.Password : pass.Password.Length > 0;
        pass.PasswordChanged += (_, _) => Validate();
        repeat.PasswordChanged += (_, _) => Validate();
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary && !exiting ? pass.Password : null;
    }

    private async Task BackupLibrary(LibraryDatabase db, bool encrypted = false)
    {
        if (!CanArchive() || await PickFolder("在此处创建备份") is not { } folder) return;
        string path = Path.Combine(folder, $"CallJot-{DateTime.Now:yyyyMMdd-HHmmss}" + (encrypted ? ".cjvault" : ".zip"));
        string? password = encrypted ? await BackupPassword(true) : null;
        if (encrypted && password == null) return;
        if (!await ConfirmLibrary("备份资料库？", $"{path}\n\n包含录制、回收站、书签、文字和设置。缺失文件只备份索引。不含 API Key。本机加密库请单独备份。" +
            (encrypted ? "使用 AES-256-GCM 加密。" : "备份未加密，请妥善保管。"), "创建备份") || !CanArchive()) return;
        DetachPlayer();
        var settings = current.Settings;
        ShowError("正在备份资料库…");
        await WriteLibrary(() => Task.Run(() => db.Backup(path, settings, password)));
        if (!exiting) ShowError("备份已保存 · " + path);
    }

    private async Task RestoreLibrary(LibraryDatabase db, bool encrypted = false)
    {
        if (!CanArchive() || await PickFile(encrypted ? ".cjvault" : ".zip") is not { } path) return;
        string? password = encrypted ? await BackupPassword(false) : null;
        if (encrypted && password == null) return;
        if (exiting || await PickFolder("在此处恢复到新文件夹") is not { } folder) return;
        string message = $"请只恢复可信的备份。\n{path}\n\n" +
            $"将校验文件并在以下目录新建子文件夹，合并到当前资料库。重复恢复会产生副本。\n{folder}\n\n" +
            "将关闭播放器和 AI 工作区，应用备份设置并切换保存目录。保留本机已有密钥和对应服务。新设备需重新授权。";
        if (!await ConfirmLibrary("从备份恢复？", message, "恢复并应用设置") || !CanArchive()) return;
        DetachPlayer();
        ShowError("正在校验并恢复资料库…");
        await WriteLibrary(async () =>
        {
            var settings = await Task.Run(() => db.Restore(path, folder, password));
            settings = settings with { Offline = settings.Offline || current.Settings.Offline, Sources = current.Settings.Sources,
                Contacts = current.Settings.Contacts, RequireHello = current.Settings.RequireHello, Vault = current.Settings.Vault,
                PreviewPlugins = current.Settings.PreviewPlugins, PreviewAi = current.Settings.PreviewAi, Siyuan = current.Settings.Siyuan };
            if (exiting) return;
            var local = current.Settings.Ai;
            settings = settings with { Ai = settings.Ai.RestoreServices(local) };
            if (!await Configure(settings))
            {
                if (!exiting)
                {
                    ReloadList();
                    ShowError($"录制已合并到资料库，请勿重复恢复。{Footer.Text}");
                }
                return;
            }
            if (exiting) return;
            if (ai != null)
            {
                await ai.ShutdownAsync();
                if (exiting) return;
                AiHost.Children.Clear();
                ai = null;
            }
            Appearance.Apply(settings.Appearance);
            ApplyLanguage(settings.English);
            island.Configure(settings.Island);
            updating = true;
            Devices.SelectedItem = Devices.Items.OfType<Device>().FirstOrDefault(d => d.Id == settings.MicrophoneDeviceId);
            updating = false;
            ReloadList();
            ShowError("资料库已恢复 · " + settings.OutputDirectory);
        });
    }

    private async Task MigrationDiagnostics()
    {
        var db = Database;
        var (legacy, report) = await Task.Run(() => (File.Exists(Path.Combine(UserPaths.Data, "legacy-mode")), db?.MigrationReport));
        if (exiting) return;
        string status = report ?? "当前使用旧目录模式，资料库备份与恢复不可用。";
        if (store.LibraryWarning is { } warning) status = warning + "\n\n" + status;
        string next = legacy ? "旧目录模式" : "本地资料库";
        string change = legacy ? "启用资料库" : "回退旧模式";
        if (!await ConfirmLibrary("迁移诊断与回退", $"{status}\n\n下次启动将使用{next}。旧模式仅读取当前目录，保留资料库和回收站。切换后需从托盘退出并重新启动。", change)) return;
        await WriteLibrary(() => Task.Run(() => SetLegacyMode(!legacy)));
        if (!exiting) ShowError($"已选择{(legacy ? "本地资料库" : "旧目录模式")}，请从托盘退出并重新启动");
    }
}
