using CallJot.Plugins;
using CallJot.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CallJot;

public sealed partial class MainWindow
{
    private async void EditMindMap(object sender, RoutedEventArgs args)
    {
        if (exiting || shielded || version is not { } draft || Database is not { } db) return;
        try
        {
            var nodes = await Task.Run(() => db.Outline(draft));
            if (nodes.Length == 0) { ShowError("请先生成带有分句时码的逐字稿。"); return; }
            if (exiting || shielded || version != draft) return;
            var lines = draft.Lines.ToDictionary(l => l.Id);
            var tree = new TreeView { SelectionMode = TreeViewSelectionMode.Single, Height = 225, CanDragItems = false, CanReorderItems = false };
            var name = new TextBox { Header = "节点文字", TextWrapping = TextWrapping.Wrap, MaxHeight = 95, AcceptsReturn = true };
            var quote = LibraryText("");
            quote.MaxLines = 4;
            var reset = new Button { Content = "按当前章节重新生成" };
            var export = new CheckBox { Content = "保存时另存带时码的 Markdown 树" };
            var body = new StackPanel { Width = 402, Spacing = 8, Children = { tree, name, quote, reset, export } };
            var dialog = new ContentDialog { Title = "通话思维导图", PrimaryButtonText = "保存导图", SecondaryButtonText = "保存并回听",
                CloseButtonText = "取消", Content = new ScrollViewer { MaxHeight = 465, Content = body } };
            TreeViewNode Build(MapNode node)
            {
                var item = new TreeViewNode { Content = node.Text, IsExpanded = true };
                foreach (var child in node.Children) item.Children.Add(Build(child));
                return item;
            }
            var lookup = new Dictionary<TreeViewNode, Guid>();
            void Show(MapNode[] map)
            {
                lookup.Clear();
                tree.RootNodes.Clear();
                foreach (var root in map)
                {
                    var branch = Build(root);
                    lookup[branch] = root.Line;
                    for (int i = 0; i < branch.Children.Count; i++) lookup[branch.Children[i]] = root.Children[i].Line;
                    tree.RootNodes.Add(branch);
                }
                tree.SelectedNode = tree.RootNodes[0];
            }
            void Current()
            {
                if (tree.SelectedNode is not { } item || !lookup.TryGetValue(item, out var id)) return;
                var source = lines[id];
                name.Text = item.Content.ToString();
                quote.Text = $"原句 {RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(source.StartMs))} · {source.Text}";
            }
            tree.SelectionChanged += (_, _) => Current();
            name.TextChanged += (_, _) =>
            {
                if (tree.SelectedNode is { } selected && !string.IsNullOrWhiteSpace(name.Text)) selected.Content = name.Text;
            };
            Show(nodes);
            Current();
            reset.Click += (_, _) => { Show(CallDrafts.Outline(draft, db.Chapters(draft))); Current(); };
            var result = await ShowDialogAsync(dialog);
            if (result == ContentDialogResult.None || exiting || shielded || version != draft) return;
            MapNode Read(TreeViewNode node) => new(node.Content.ToString()!, lookup[node], node.Children.Select(Read).ToArray());
            var saved = tree.RootNodes.Select(Read).ToArray();
            var line = tree.SelectedNode is { } selected ? lines[lookup[selected]] : null;
            await WriteLibrary(() => Task.Run(() => db.SaveOutline(draft, saved)));
            if (export.IsChecked == true && !shielded && !exiting && await PickFolder("导出思维导图") is { } folder)
            {
                Settings.NetworkPolicy.RequireLocal(folder);
                var path = Path.Combine(folder, $"通话导图-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..5]}.md");
                await File.WriteAllTextAsync(path, CallDrafts.Markdown(draft, saved));
            }
            if (result == ContentDialogResult.Secondary && line != null && !shielded && !exiting) PlayAt(line.StartMs);
            else ShowError("已保存本版本导图");
        }
        catch (Exception e) when (LibraryError(e) || e is System.Text.Json.JsonException) { ShowError("导图处理失败 · " + e.Message); }
    }

    private async void ComposeFollowUp(object sender, RoutedEventArgs args)
    {
        if (exiting || shielded || version is not { } draft || transcriptFile is not { } file) return;
        if (draft.Lines.Length == 0) { ShowError("无可核实的分句。"); return; }
        var recipient = new TextBox { Header = "收件人称呼", Text = file.Contact ?? "", MaxLength = 64 };
        var tone = new ComboBox { Header = "语气", ItemsSource = new[] { "自然", "正式", "简短" }, SelectedIndex = 0 };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 220,
            ItemsSource = draft.Lines.Select(l => $"{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(l.StartMs))} · {l.Text}").ToArray() };
        var input = new StackPanel { Width = 395, Spacing = 10, Children = { recipient, tone, LibraryText("选择需要核实的原句。仅在本机整理，不会发送消息。"), list } };
        var selection = new ContentDialog { Title = "后续回复草稿", PrimaryButtonText = "生成草稿", IsPrimaryButtonEnabled = false, CloseButtonText = "取消", Content = new ScrollViewer { MaxHeight = 430, Content = input } };
        list.SelectionChanged += (_, _) => selection.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
        if (await ShowDialogAsync(selection) != ContentDialogResult.Primary || exiting || shielded || version != draft) return;
        var lines = list.SelectedRanges.SelectMany(range => Enumerable.Range(range.FirstIndex, (int)range.Length)).Select(i => draft.Lines[i]).ToArray();
        var text = new TextBox { Header = "可编辑草稿", Text = CallDrafts.Reply(recipient.Text, (string)tone.SelectedItem, lines), TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, MinHeight = 150, MaxHeight = 215 };
        var evidence = LibraryText(string.Join("\n", lines.Select(l => $"{RecordingFile.FormatDuration(TimeSpan.FromMilliseconds(l.StartMs))} · {l.Text}")));
        var preview = new ContentDialog { Title = "请核对金额、日期和承诺", PrimaryButtonText = "复制草稿", CloseButtonText = "取消",
            Content = new StackPanel { Width = 400, Spacing = 10, Children = { text, LibraryText("来源原句"), new ScrollViewer { Content = evidence, MaxHeight = 130 } } } };
        if (await ShowDialogAsync(preview) != ContentDialogResult.Primary || exiting || shielded || string.IsNullOrWhiteSpace(text.Text)) return;
        try
        {
            var data = new DataPackage();
            data.SetText(text.Text);
            Clipboard.SetContent(data);
            ShowError("已复制草稿，未发送");
        }
        catch (System.Runtime.InteropServices.COMException) { ShowError("剪贴板暂不可用。"); }
    }
}
