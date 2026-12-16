using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Text;

namespace CallJot;

public sealed partial class MainWindow
{
    private async Task ProjectWorkspaceAsync(LibraryDatabase db)
    {
        var names = db.Projects();
        var history = await Task.Run(() => db.Review(ProjectReview.AllDates(recordings.Select(f => f.RecordingId))));
        if (history.Length == 0) { ShowError("没有可用于项目的录制。"); return; }
        var existing = new ComboBox { Header = "切换项目", ItemsSource = new[] { "新建或临时选择" }.Concat(names).ToArray(), SelectedIndex = 0 };
        var name = new TextBox { Header = "项目名称", MaxLength = 90, PlaceholderText = "仅需保存时填写" };
        var calls = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 220,
            ItemsSource = history.Select(c => $"{c.File.Created.ToLocalTime():yyyy-MM-dd} · {c.File.Source} · {c.File.DisplayTitle}").ToArray() };
        var mode = new ComboBox { Header = "操作", ItemsSource = new[] { "对比关键变化", "保存项目归属", "生成本地报告包" }, SelectedIndex = 0 };
        var panel = new StackPanel { Width = 405, Spacing = 9, Children = { existing, name, calls, mode, LibraryText("选择记录后执行。取消勾选并保存可解除归属，不会改动联系人。") } };
        existing.SelectionChanged += (_, _) =>
        {
            name.Text = existing.SelectedIndex > 0 ? names[existing.SelectedIndex - 1] : "";
            name.IsReadOnly = existing.SelectedIndex > 0;
            calls.SelectedItems.Clear();
            if (existing.SelectedIndex <= 0) return;
            var members = db.ProjectMembers(name.Text);
            for (int i = 0; i < history.Length; i++) if (members.Contains(history[i].File.RecordingId)) calls.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(i, 1));
        };
        var dialog = new ContentDialog { Title = "项目复盘与分享", Content = new ScrollViewer { Content = panel, MaxHeight = 455 }, PrimaryButtonText = "继续", CloseButtonText = "取消" };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting || shielded) return;
        var selected = calls.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).Select(i => history[i].File.RecordingId).ToHashSet();
        if (mode.SelectedIndex == 1)
        {
            string project = name.Text.Trim();
            if (string.IsNullOrWhiteSpace(project)) { ShowError("请输入项目名称。"); return; }
            if (!await ConfirmLibrary("更新项目归属？", $"{project}\n将以所选 {selected.Count} 次通话替换项目中的记录。未勾选的通话会解除归属。", "保存")) return;
            await WriteLibrary(() => Task.Run(() => db.SetProject(project, selected)));
            ShowError("项目归属已保存");
            return;
        }
        var permitted = await Task.Run(() => db.Review(ProjectReview.AllDates(selected)));
        if (permitted.Length == 0) { ShowError("请先选择可用的通话。"); return; }
        if (mode.SelectedIndex == 2) { await ExportBundleAsync(db, permitted); return; }
        var changes = ProjectReview.Compare(permitted);
        if (changes.Length == 0) { ShowError("未找到需求、报价、预算或交付的明确原句。"); return; }
        var evidence = new ListView { SelectedIndex = -1, MaxHeight = 390 };
        foreach (var change in changes) evidence.Items.Add(new TextBlock { MaxWidth = 380, Text = change.ToString(), TextWrapping = TextWrapping.Wrap });
        evidence.SelectedIndex = 0;
        if (await ShowDialogAsync(new ContentDialog { Title = "变化与原句", Content = evidence, PrimaryButtonText = "回听原句", CloseButtonText = "关闭" }) != ContentDialogResult.Primary || evidence.SelectedIndex < 0) return;
        var source = changes[evidence.SelectedIndex];
        await OpenTranscriptAsync(source.Call.File, source.Call.Draft!.Id, source.Line.Precision == Plugins.TimingPrecision.Unknown ? null : source.Line.StartMs, source.Line.Text);
    }

    private async Task ExportBundleAsync(LibraryDatabase db, ReviewCall[] calls)
    {
        var parts = await Task.Run(() => ProjectReview.Parts(db, calls).ToArray());
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 210, ItemsSource = parts.Select(p => p.ToString()).ToArray() };
        var details = LibraryText("请逐项勾选。文字已尝试遮蔽号码，音视频和图片未经脱敏。报告包为未加密 ZIP，不会自动发送。");
        var preview = new ContentControl();
        var total = LibraryText("");
        var dialog = new ContentDialog { Title = "核对报告包", PrimaryButtonText = "选择保存目录", IsPrimaryButtonEnabled = false, CloseButtonText = "取消",
            Content = new ScrollViewer { MaxHeight = 480, Content = new StackPanel { Width = 410, Spacing = 8, Children = { details, list, total, preview } } } };
        BundlePart[] Selected() => list.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).Select(i => parts[i]).ToArray();
        list.SelectionChanged += (_, e) =>
        {
            var selected = Selected();
            dialog.IsPrimaryButtonEnabled = selected.Length > 0;
            total.Text = $"已选 {selected.Length} 项 · 未压缩 {RecordingFile.FormatSize(selected.Sum(p => p.Size))}";
            if (e.AddedItems.Count == 0) { preview.Content = null; return; }
            var part = parts[list.Items.IndexOf(e.AddedItems[0])];
            if (part.Screenshot != null)
            {
                var image = new BitmapImage { DecodePixelWidth = 600 };
                using var stream = new MemoryStream(part.Data!).AsRandomAccessStream();
                image.SetSource(stream);
                preview.Content = new Image { Source = image, MaxWidth = 370, MaxHeight = 180 };
            }
            else preview.Content = new ScrollViewer { MaxHeight = 170, Content = LibraryText(part.Data == null ?
                $"完整原件 · {part.File.Name}\n{part.File.Duration} · 包含声音或视频中的个人信息。" : Encoding.UTF8.GetString(part.Data)) };
        };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || exiting || shielded) return;
        var accepted = Selected();
        if (await PickFolder("保存报告包") is not { } directory || exiting || shielded) return;
        string path = Path.Combine(directory, $"CallJot-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using var cancel = reviewQuery = new();
        try
        {
            await WriteLibrary(() => Task.Run(() => db.ExportBundle(path, accepted, cancel.Token)));
            if (!shielded && !exiting) ShowError("已校验并保存报告包 · " + path);
        }
        catch (OperationCanceledException) { if (!exiting && !shielded) ShowError("已取消导出"); }
        finally { reviewQuery = null; }
    }

    private async Task CallCalendarAsync(LibraryDatabase db)
    {
        var zone = TimeZoneInfo.Local;
        var all = await Task.Run(() => db.Review(ProjectReview.AllDates(recordings.Select(f => f.RecordingId))));
        var calendar = new CalendarView { SelectionMode = CalendarViewSelectionMode.Single, IsTodayHighlighted = true, Height = 270 };
        var agenda = new ListView { MaxHeight = 150 };
        var hint = LibraryText("请选择本机日期");
        ReviewCall[] calls = [];
        void Day()
        {
            agenda.Items.Clear();
            calls = [];
            if (calendar.SelectedDates.Count == 0) return;
            var date = DateOnly.FromDateTime(calendar.SelectedDates[0].Date);
            var midnight = CallReview.Midnight(date, zone);
            var next = CallReview.Midnight(date.AddDays(1), zone);
            calls = all.Where(c => c.File.Created < next && (c.File.Created >= midnight || c.File.Created + (c.File.Length ?? TimeSpan.Zero) > midnight)).ToArray();
            hint.Text = $"{date:yyyy-MM-dd} · {calls.Length} 次 · {zone.DisplayName}";
            foreach (var call in calls)
                agenda.Items.Add(LibraryText($"{call.File.Created.ToLocalTime():MM-dd HH:mm} · {call.File.DisplayTitle}\n{call.Draft?.Summary ?? "暂无摘要"}\n" + string.Join("\n", call.Tasks.Select(t => t.ToString()))));
            if (calls.Length != 0) agenda.SelectedIndex = 0;
        }
        calendar.SelectedDatesChanged += (_, _) => Day();
        calendar.SelectedDates.Add(DateTimeOffset.Now);
        Day();
        if (await ShowDialogAsync(new ContentDialog { Title = "通话日历", Content = new ScrollViewer { MaxHeight = 465, Content = new StackPanel
            { Width = 390, Spacing = 8, Children = { calendar, hint, agenda } } }, PrimaryButtonText = "查看选中通话", CloseButtonText = "关闭" }) == ContentDialogResult.Primary && agenda.SelectedIndex >= 0)
        {
            var selected = calls[agenda.SelectedIndex];
            await OpenTranscriptAsync(selected.File, selected.Draft?.Id);
        }
    }
}
