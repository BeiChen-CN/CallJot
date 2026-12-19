using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Keys = System.Windows.Forms.Keys;

namespace CallJot;

public sealed partial class MainWindow
{
    private bool paletteOpen;
    private CancellationTokenSource? paletteSearch;
    private sealed record PaletteEntry(string Label, Action Run)
    {
        public override string ToString() => Label;
    }

    private void PaletteKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var shortcut = current.Settings.Shortcuts.Palette;
        if (shortcut == Keys.None || args.KeyStatus.WasKeyDown || (shortcut & Keys.KeyCode) != (Keys)args.Key ||
            (shortcut & Keys.Modifiers) != System.Windows.Forms.Control.ModifierKeys) return;
        for (var node = args.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox or ComboBox { IsEditable: true }) return;
        args.Handled = true;
        OpenPalette(sender, args);
    }

    private async void OpenPalette(object sender, RoutedEventArgs args)
    {
        if (paletteOpen || exiting || shielded) return;
        paletteOpen = true;
        bool en = current.Settings.English;
        var query = new TextBox { PlaceholderText = en ? "Search calls, contacts and commands" : "搜索录制、联系人、设置和命令", MaxLength = 256 };
        AutomationProperties.SetName(query, query.PlaceholderText);
        var list = new ListView { IsItemClickEnabled = true, MaxHeight = 320 };
        AutomationProperties.SetName(list, en ? "Results" : "搜索结果");
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(hint, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var body = new StackPanel { Width = 390, Spacing = 8 };
        body.Children.Add(query);
        body.Children.Add(list);
        body.Children.Add(hint);
        var dialog = new ContentDialog { Content = body, Title = en ? "Command palette" : "命令面板", CloseButtonText = en ? "Close" : "关闭" };
        var commands = new List<PaletteEntry>();
        foreach (var item in new[] { HomeItem, LibraryItem, SettingsItem, PluginsItem, AiItem, AppearanceItem, AboutItem })
            commands.Add(new(item.Content.ToString()!, () => Nav.SelectedItem = item));
        commands.Add(new(en ? "Call diagnostics" : "通话识别诊断", OpenDiagnostics));
        commands.Add(new(en ? "Recording setup" : "录制引导与麦克风", () => ReopenGuide(sender, args)));
        commands.Add(new(en ? "Keyboard shortcuts" : "配置快捷键", () => EditShortcuts(sender, args)));
        commands.Add(new(en ? "Recording settings" : "录制设置与文件格式", () => ConfigureRecording(sender, args)));
        commands.Add(new(en ? "Call sources" : "通话来源与提醒", () => EditSources(sender, args)));
        commands.Add(new(en ? "Window mode" : "切换窗口模式", () => ChooseMode(sender, args)));
        commands.Add(new(en ? "Privacy mode" : "隐私模式", () => ShieldNow(sender, args)));
        if (Database is { } library)
        {
            commands.Add(new(en ? "Contacts and call history" : "联系人与通话时间线", () => RunLibraryAction(() => ManageContacts(null))));
            commands.Add(new(en ? "Private library" : "本机加密库", () => RunLibraryAction(() => PrivateLibraryAsync(library))));
        }
        int generation = privacyGeneration;
        PaletteEntry? chosen = null;
        void Show(List<PaletteEntry> entries)
        {
            list.ItemsSource = entries;
            list.SelectedIndex = entries.Count == 0 ? -1 : 0;
            hint.Text = entries.Count == 0 ? (en ? "No matches" : "没有匹配结果") : (en ? "↑ ↓ Select    Enter Open    Esc Close" : "↑ ↓ 选择    Enter 打开    Esc 关闭");
        }
        Show(commands);
        query.TextChanged += async (_, _) =>
        {
            if (!CanPresent(generation) || !paletteOpen) return;
            paletteSearch?.Cancel();
            string value = query.Text.Trim();
            if (value.Length == 0) { Show(commands); return; }
            var results = commands.Where(c => c.Label.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList();
            if (Database is not { } db) { Show(results); return; }
            foreach (var profile in current.Settings.Contacts.Where(p => p.Matches(value)).Take(20))
            {
                var id = profile.Id;
                results.Add(new($"{(en ? "Contact" : "联系人")} · {profile}", () => RunLibraryAction(() => ManageContacts(null, id))));
            }
            list.ItemsSource = null;
            hint.Text = en ? "Searching…" : "搜索中…";
            using var search = paletteSearch = new();
            try
            {
                await Task.Delay(130, search.Token);
                var hits = await Task.Run(() => db.Search(value, search.Token), search.Token);
                if (!CanPresent(generation) || search.IsCancellationRequested) return;
                if (hits.Length == 0) { Show(results); return; }
                var files = recordings.ToDictionary(f => f.MediaId);
                foreach (var hit in hits)
                {
                    if (!files.TryGetValue(hit.MediaId, out var file)) continue;
                    results.Add(new($"{file.Name} · {hit.Snippet}", () => _ = OpenTranscriptAsync(file, hit.VersionId, hit.StartMs, value)));
                    if (results.Count >= 50) break;
                }
                Show(results);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (LibraryError(e))
            {
                if (!search.IsCancellationRequested) { Show(results); hint.Text = e.Message; }
            }
            finally { if (paletteSearch == search) paletteSearch = null; }
        };
        dialog.Opened += (_, _) => query.Focus(FocusState.Keyboard);
        list.ItemClick += (_, e) => { chosen = (PaletteEntry)e.ClickedItem; dialog.Hide(); };
        body.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && list.SelectedItem is PaletteEntry selected)
            {
                e.Handled = true;
                chosen = selected;
                dialog.Hide();
            }
            else if (e.Key is VirtualKey.Up or VirtualKey.Down && list.Items.Count > 0)
            {
                e.Handled = true;
                list.SelectedIndex = (list.SelectedIndex + list.Items.Count + (e.Key == VirtualKey.Up ? -1 : 1)) % list.Items.Count;
                list.ScrollIntoView(list.SelectedItem);
            }
        };
        try { await ShowDialogAsync(dialog); }
        finally { paletteSearch?.Cancel(); paletteOpen = false; }
        if (CanPresent(generation)) chosen?.Run();
    }
}
