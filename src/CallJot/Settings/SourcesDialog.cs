using CallJot.Detection;
using CallJot.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CallJot.Settings;

internal sealed class SourcesDialog : ContentDialog
{
    internal SourceSettings Value { get; private set; }

    internal SourcesDialog(SourceSettings initial)
    {
        Value = initial;
        Title = "通话来源与提醒";
        PrimaryButtonText = "保存";
        CloseButtonText = "取消";
        var stack = new StackPanel { Spacing = 12, Padding = new(0, 0, 8, 0), MaxWidth = 398 };
        Content = new ScrollViewer { Content = stack };
        var switches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        stack.Children.Add(switches);
        ToggleSwitch Toggle(CallSource source)
        {
            var toggle = new ToggleSwitch { Header = source.Label(), IsOn = initial.Enabled(source), OnContent = "已开启", OffContent = "已关闭" };
            AutomationProperties.SetName(toggle, "监听" + source.Label() + "通话");
            switches.Children.Add(toggle);
            return toggle;
        }
        var weixin = Toggle(CallSource.Weixin);
        var qq = Toggle(CallSource.QQ);
        switches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        stack.Children.Add(switches);
        var meeting = Toggle(CallSource.TencentMeeting);
        var feishu = Toggle(CallSource.Feishu);
        switches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        stack.Children.Add(switches);
        var dingTalk = Toggle(CallSource.DingTalk);
        var discord = Toggle(CallSource.Discord);
        switches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24 };
        stack.Children.Add(switches);
        var teams = Toggle(CallSource.Teams);
        stack.Children.Add(new TextBlock
        {
            Text = "微信以外的来源仍在试验，可能漏检。请使用独立通话窗口。仅在确认后录制应用进程和麦克风。共享工具条不作为通话窗口。",
            Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBlock { Text = "静默忽略", Style = (Style)Application.Current.Resources["SectionHeading"] });
        stack.Children.Add(new TextBlock
        {
            Text = "仅当来源、平台唯一账号 ID 和通话昵称都匹配时，才会跳过提醒且不录制。客户端未提供 ID、昵称变化或同名冲突时仍会询问。手动添加的账号和昵称保存在本机。",
            Style = (Style)Application.Current.Resources["Hint"], TextWrapping = TextWrapping.Wrap
        });
        CallSource[] sources = [CallSource.Weixin, CallSource.QQ];
        var sourceBox = new ComboBox { Header = "来源", ItemsSource = sources.Select(s => s.Label()).ToArray(), SelectedIndex = 0 };
        var id = new TextBox { Header = "平台唯一账号 ID", IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new());
        row.Children.Add(sourceBox);
        Grid.SetColumn(id, 1);
        row.Children.Add(id);
        stack.Children.Add(row);
        var label = new TextBox { Header = "通话窗口显示的昵称", IsSpellCheckEnabled = false };
        stack.Children.Add(label);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var add = new Button { Content = "添加忽略规则" };
        var clear = new Button { Content = "清空输入" };
        actions.Children.Add(add);
        actions.Children.Add(clear);
        stack.Children.Add(actions);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Hint"] };
        stack.Children.Add(message);
        var list = new StackPanel { Spacing = 6 };
        stack.Children.Add(list);
        var rules = initial.Rules.ToList();

        IgnoreRule Draft() => new(sources[sourceBox.SelectedIndex], id.Text, label.Text.Trim());
        void Refresh()
        {
            bool pending = id.Text.Length != 0 || label.Text.Length != 0;
            IsPrimaryButtonEnabled = !pending;
            clear.IsEnabled = pending;
            add.IsEnabled = false;
            message.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
            if (!pending) return;
            message.Foreground = DesktopWindow.Brush("Danger");
            if (sourceBox.SelectedIndex < 0) message.Text = "请选择通话来源。";
            else
            {
                var draft = Draft();
                if (!draft.IsValid) message.Text = draft.Source == CallSource.QQ
                    ? "请输入有效的 QQ 号码和昵称（最多 64 个字符）。"
                    : "请输入以 wxid_ 开头的微信原始 ID 和昵称（最多 64 个字符）。";
                else if (rules.Any(r => r.Overlaps(draft.Source, draft.ContactId, draft.Label)))
                    message.Text = "该来源已有相同账号或昵称。请先删除原规则，避免同名冲突。";
                else
                {
                    add.IsEnabled = true;
                    message.Foreground = DesktopWindow.Brush("Subtle");
                    message.Text = "请先添加规则或清空输入，再保存。";
                }
            }
        }
        void ShowRule(IgnoreRule rule)
        {
            var item = new Grid { ColumnSpacing = 8 };
            item.ColumnDefinitions.Add(new());
            item.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            string title = $"{rule.Source.Label()} · {rule.Label}";
            item.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            var delete = new Button { Content = "删除" };
            AutomationProperties.SetName(delete, "删除忽略规则 " + title);
            delete.Click += (_, _) =>
            {
                rules.Remove(rule);
                list.Children.Remove(item);
                Refresh();
            };
            Grid.SetColumn(delete, 1);
            item.Children.Add(delete);
            list.Children.Add(item);
        }
        foreach (var rule in rules) ShowRule(rule);
        sourceBox.SelectionChanged += (_, _) => Refresh();
        id.TextChanged += (_, _) => Refresh();
        label.TextChanged += (_, _) => Refresh();
        void ClearDraft()
        {
            id.Text = label.Text = "";
            Refresh();
        }
        clear.Click += (_, _) => ClearDraft();
        add.Click += (_, _) =>
        {
            var rule = Draft();
            rules.Add(rule);
            ShowRule(rule);
            ClearDraft();
        };
        PrimaryButtonClick += (_, _) => Value = new() { Weixin = weixin.IsOn, QQ = qq.IsOn,
            TencentMeeting = meeting.IsOn, Feishu = feishu.IsOn, DingTalk = dingTalk.IsOn, Discord = discord.IsOn, Teams = teams.IsOn, Rules = rules.ToArray() };
        Refresh();
    }
}
