using CallJot.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Keys = System.Windows.Forms.Keys;

namespace CallJot.Shell;

internal sealed class ShortcutDialog : ContentDialog
{
    internal ShortcutSettings Value { get; private set; }

    internal ShortcutDialog(ShortcutSettings initial)
    {
        Value = initial;
        Title = "全局快捷键";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        var stack = new StackPanel { Spacing = 12, Padding = new(0, 0, 8, 0) };
        Content = new ScrollViewer { Content = stack };
        var enabled = new ToggleSwitch { IsOn = initial.Enabled, OnContent = "已启用", OffContent = "已关闭" };
        AutomationProperties.SetName(enabled, "启用全局快捷键");
        stack.Children.Add(enabled);
        stack.Children.Add(new TextBlock
        {
            Text = "开始录制前仍需确认。暂停、继续、停止和书签仅对选中的通话生效。右侧选“禁用”可关闭单项。",
            Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap, MaxWidth = 398
        });
        var error = new TextBlock { Foreground = DesktopWindow.Brush("Danger"), TextWrapping = TextWrapping.Wrap, MaxWidth = 398 };
        var modifiers = ShortcutSettings.Modifiers.Keys.ToArray();
        var keys = ShortcutSettings.KeyNames.Keys.ToArray();
        var modifierLabels = ShortcutSettings.Modifiers.Values.ToArray();
        var keyLabels = ShortcutSettings.KeyNames.Values.ToArray();
        Dictionary<ShortcutAction, (ComboBox Modifier, ComboBox Key)> fields = [];
        foreach (var (action, label, chord) in initial.Bindings().Append((ShortcutAction.Palette, "命令面板（应用内）", initial.Palette)))
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 116 });
            row.ColumnDefinitions.Add(new() { Width = new(166) });
            row.ColumnDefinitions.Add(new() { Width = new(88) });
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var modifier = Choice(label + "组合键", modifierLabels, Math.Max(0, Array.IndexOf(modifiers, chord & Keys.Modifiers)));
            var key = Choice(label + "按键", keyLabels, Array.IndexOf(keys, chord & Keys.KeyCode));
            Grid.SetColumn(modifier, 1);
            Grid.SetColumn(key, 2);
            row.Children.Add(modifier);
            row.Children.Add(key);
            stack.Children.Add(row);
            fields.Add(action, (modifier, key));
        }
        stack.Children.Add(error);

        Keys Read(ShortcutAction action)
        {
            var (modifier, key) = fields[action];
            key.IsEnabled = enabled.IsOn || action == ShortcutAction.Palette;
            modifier.IsEnabled = key.IsEnabled && key.SelectedIndex > 0;
            return key.SelectedIndex > 0 ? modifiers[modifier.SelectedIndex] | keys[key.SelectedIndex] : Keys.None;
        }
        void Refresh()
        {
            Value = new()
            {
                Enabled = enabled.IsOn,
                Palette = Read(ShortcutAction.Palette),
                Start = Read(ShortcutAction.Start), Pause = Read(ShortcutAction.Pause), Stop = Read(ShortcutAction.Stop),
                Bookmark = Read(ShortcutAction.Bookmark), Panel = Read(ShortcutAction.Panel), Search = Read(ShortcutAction.Search)
            };
            var warning = Value.Error();
            IsPrimaryButtonEnabled = warning == null;
            error.Text = warning ?? "";
            error.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
        }
        enabled.Toggled += (_, _) => Refresh();
        foreach (var (modifier, key) in fields.Values)
        {
            modifier.SelectionChanged += (_, _) => Refresh();
            key.SelectionChanged += (_, _) => Refresh();
        }
        Refresh();
    }

    private static ComboBox Choice(string name, string[] options, int selected)
    {
        var box = new ComboBox { ItemsSource = options, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(box, name);
        return box;
    }
}
