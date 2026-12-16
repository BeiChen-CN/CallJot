using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Security.Cryptography;

namespace CallJot;

public sealed partial class MainWindow
{
    private RecordingFile[] visibleFiles = [];
    private async Task OrganizeAsync(LibraryDatabase db)
    {
        var files = visibleFiles;
        if (files.Length == 0) { ShowError("没有符合筛选条件的录制"); return; }
        var group = new ComboBox { ItemsSource = new[] { "全部", "按日期", "按来源", "按联系人", "按标签", "按时长", "仅收藏", "重复内容" }, SelectedIndex = 0 };
        var categories = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 240 };
        var choices = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 250 };
        var action = new ComboBox { Header = "批量操作", ItemsSource = new[] { "添加标签", "导出媒体副本", "移至回收站" }, SelectedIndex = 0 };
        var tag = new TextBox { PlaceholderText = "新增标签，用逗号分隔" };
        var selectAll = new Button { Content = "全选" };
        var panel = new StackPanel { Width = 420, Spacing = 8, Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { group, categories, selectAll } }, choices, action, tag } };
        var dialog = new ContentDialog { Title = "分组与批量整理", Content = panel, PrimaryButtonText = "继续", CloseButtonText = "取消", IsPrimaryButtonEnabled = false };
        var buckets = new Dictionary<string, RecordingFile[]>();
        RecordingFile[] candidates = [];
        using var cancel = new CancellationTokenSource();
        void Show()
        {
            candidates = categories.SelectedItem is string key && buckets.TryGetValue(key, out var selected) ? selected : [];
            choices.ItemsSource = candidates.Select(f => $"{f.DisplayTitle} · {f.Duration} · {f.Format}").ToArray();
            dialog.IsPrimaryButtonEnabled = false;
        }
        async Task Refresh()
        {
            int mode = group.SelectedIndex;
            if (mode == 7)
            {
                group.IsEnabled = false;
                dialog.Title = "正在校验文件指纹…";
                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    buckets = await Task.Run(async () =>
                    {
                        var hashes = new List<(string Hash, RecordingFile File)>();
                        foreach (var file in files.Where(f => !f.Missing && !Settings.NetworkPolicy.IsNetworkPath(f.Path)))
                        {
                            cancel.Token.ThrowIfCancellationRequested();
                            hashes.Add((await db.FingerprintAsync(file, cancel.Token), file));
                        }
                        return hashes.GroupBy(x => x.Hash).Where(g => g.Count() > 1).ToDictionary(g => $"{g.Key[..12]} · {g.Count()} 份", g => g.Select(x => x.File).ToArray());
                    }, cancel.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception error) when (LibraryError(error)) { buckets = []; dialog.Title = error.Message; }
                finally { group.IsEnabled = true; }
                if (cancel.IsCancellationRequested) return;
                dialog.Title = buckets.Count == 0 ? "未发现重复内容" : "相同内容 · 请选择要处理的副本";
            }
            else
            {
                dialog.Title = "分组与批量整理";
                buckets = files.Where(f => mode != 6 || f.Favorite).SelectMany(file =>
                {
                    string[] keys = mode switch
                    {
                        1 => [file.Created.ToLocalTime().ToString("yyyy-MM-dd")],
                        2 => [file.Source],
                        3 => [file.Source + " · " + (file.ContactProfileId is Guid id ? current.Settings.Contacts.FirstOrDefault(p => p.Id == id)?.Name + " · " + id.ToString("N")[..8] : file.Contact ?? "未知")],
                        4 => file.Tags.Length > 0 ? file.Tags.Split('、') : ["无标签"],
                        5 => [file.Length == null ? "无时长" : file.Length.Value.TotalMinutes switch { < 5 => "5 分钟内", < 30 => "5 至 30 分钟", _ => "30 分钟以上" }],
                        _ => ["全部"]
                    };
                    return keys.Select(key => (key, file));
                }).GroupBy(item => item.key).ToDictionary(g => g.Key, g => g.Select(x => x.file).ToArray());
            }
            categories.ItemsSource = buckets.Keys.ToArray();
            categories.SelectedIndex = buckets.Count == 0 ? -1 : 0;
            Show();
        }
        await Refresh();
        group.SelectionChanged += async (_, _) => await Refresh();
        categories.SelectionChanged += (_, _) => Show();
        choices.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choices.SelectedItems.Count > 0 && group.IsEnabled;
        selectAll.Click += (_, _) => choices.SelectAll();
        action.SelectionChanged += (_, _) => tag.Visibility = action.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        var decision = await ShowDialogAsync(dialog);
        cancel.Cancel();
        if (exiting || decision != ContentDialogResult.Primary) return;
        var selectedFiles = choices.SelectedRanges.SelectMany(range => Enumerable.Range(range.FirstIndex, (int)range.Length)).Select(i => candidates[i]).ToArray();
        int mode = action.SelectedIndex;
        string added = tag.Text.Trim();
        string? folder = mode == 1 ? await PickFolder("导出副本") : null;
        if (mode == 0 && added.Length == 0 || mode == 1 && folder == null || exiting) return;
        if (mode == 2 && (captureBusy || !await ConfirmLibrary("批量回收？", $"选中 {selectedFiles.Length} 份。跳过受保护、收藏、置顶和外部引用。", "移至回收站"))) return;
        if (mode == 2) DetachPlayer();
        var successful = new List<RecordingFile>();
        var errors = new List<string>();
        var exports = new Dictionary<string, byte[]>();
        await WriteLibrary(() => Task.Run(() =>
        {
            foreach (var file in mode == 0 ? selectedFiles.DistinctBy(f => f.RecordingId) : selectedFiles.AsEnumerable())
            {
                try
                {
                    if (mode == 0) db.SetLabels(file, new(file.Title ?? "", file.Tags + "、" + added, file.Favorite, file.Pinned));
                    else if (mode == 1)
                    {
                        Settings.NetworkPolicy.RequireLocal(file.Path);
                        Settings.NetworkPolicy.RequireLocal(folder!);
                        var path = Path.Combine(folder!, file.Name);
                        File.Copy(file.Path, path, false);
                        using var saved = File.OpenRead(path);
                        exports.Add(path, SHA256.HashData(saved));
                    }
                    else
                    {
                        if (file.Favorite || file.Pinned || file.Protected || file.Referenced) throw new IOException("受保护或仅引用");
                        db.Recycle(file);
                    }
                    successful.Add(file);
                }
                catch (Exception e) when (LibraryError(e)) { errors.Add(file.Name + " · " + e.Message); }
            }
        }));
        if (exiting) return;
        ReloadList();
        if (await ShowDialogAsync(new ContentDialog { Title = $"完成 {successful.Count} 项 · 跳过或失败 {errors.Count} 项",
            Content = new ScrollViewer { MaxHeight = 280, Content = LibraryText(string.Join("\n", errors)) },
            PrimaryButtonText = "撤销本次操作", IsPrimaryButtonEnabled = successful.Count > 0, CloseButtonText = "完成" }) != ContentDialogResult.Primary || exiting) return;
        errors.Clear();
        await WriteLibrary(() => Task.Run(() =>
        {
            var trash = mode == 2 ? db.Query(true).ToDictionary(f => f.MediaId) : null;
            foreach (var file in successful)
            {
                try
                {
                    if (mode == 0) db.SetLabels(file, new(file.Title ?? "", file.Tags, file.Favorite, file.Pinned));
                    else if (mode == 1)
                    {
                        var path = Path.Combine(folder!, file.Name);
                        using (var saved = File.OpenRead(path))
                            if (!SHA256.HashData(saved).SequenceEqual(exports[path])) throw new IOException("副本已修改");
                        File.Delete(path);
                    }
                    else if (trash!.TryGetValue(file.MediaId, out var deleted)) db.RestoreFile(deleted);
                }
                catch (Exception e) when (LibraryError(e)) { errors.Add(file.Name + " · " + e.Message); }
            }
        }));
        if (!exiting) { ReloadList(); ShowError(errors.Count == 0 ? "已撤销" : string.Join("\n", errors)); }
    }
}
