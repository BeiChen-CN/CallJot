using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using CallJot.Settings;
using Screen = System.Windows.Forms.Screen;

namespace CallJot.Shell;

internal sealed class IslandEditor : StackPanel
{
    private static readonly string[] Names = ["曜黑", "瓷白", "极光", "落日", "迷你"];
    private readonly StackPanel options = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly ComboBox display = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Screen[] screens = Screen.AllScreens;
    private readonly Slider scale = new() { Minimum = 75, Maximum = 150, StepFrequency = 5 };
    private readonly Slider horizontal = new() { Minimum = 0, Maximum = 100, StepFrequency = 1 };
    private readonly Slider vertical = new() { Minimum = 0, Maximum = 100, StepFrequency = 1 };
    private readonly TextBlock scaleText = new(), xText = new(), yText = new();
    private readonly CheckBox snap = new() { Content = "拖动时吸附到屏幕边缘" };
    private readonly CheckBox hide = new() { Content = "贴边后自动收起，悬停展开" };
    private bool loading;
    internal IslandSettings Value { get; private set; }
    internal event Action<IslandSettings>? PreviewChanged;
    internal static string Describe(IslandSettings value) => $"{Names[(int)value.Style]} · {value.Scale}%";

    internal IslandEditor(IslandSettings value)
    {
        Value = value;
        Spacing = 12;
        Padding = new(0, 2, 8, 0);
        AutomationProperties.SetAutomationId(options, "IslandChoices");
        foreach (var style in Enum.GetValues<IslandStyle>())
        {
            string name = Names[(int)style];
            var label = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            label.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left });
            label.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var button = new Button { Content = label, CornerRadius = new(17), Height = 34, Padding = new(11, 0, 11, 0),
                HorizontalContentAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => LoadValue(Value with { Style = style });
            options.Children.Add(button);
        }
        Children.Add(options);
        if (screens.Length > 1)
        {
            display.Items.Add("主显示器");
            foreach (var screen in screens) display.Items.Add($"{screen.DeviceName.Split('\\').Last()} · {screen.Bounds.Width} × {screen.Bounds.Height}");
            AutomationProperties.SetName(display, "显示器");
            display.SelectionChanged += (_, _) =>
            {
                if (!loading) LoadValue(Value with { Monitor = display.SelectedIndex > 0 ? screens[display.SelectedIndex - 1].DeviceName : null });
            };
            Children.Add(display);
        }
        AddSlider("大小", scale, scaleText, n => Value with { Scale = n });
        AddSlider("水平", horizontal, xText, n => Value with { Horizontal = n * 100 });
        AddSlider("垂直", vertical, yText, n => Value with { Vertical = n * 100 });
        var anchors = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        string[] labels = ["左上", "顶部居中", "右上", "左下", "底部居中", "右下"];
        for (int i = 0; i < 3; i++) anchors.ColumnDefinitions.Add(new());
        for (int i = 0; i < 2; i++) anchors.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int i = 0; i < labels.Length; i++)
        {
            int x = i % 3, y = i / 3;
            var button = new Button { Content = labels[i], HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => LoadValue(Value with { Horizontal = x * 5000, Vertical = y * 10000 });
            Grid.SetColumn(button, x);
            Grid.SetRow(button, y);
            anchors.Children.Add(button);
        }
        Children.Add(anchors);
        snap.Click += (_, _) => LoadValue(Value with { SnapToEdge = snap.IsChecked == true,
            HideAtEdge = snap.IsChecked == true && Value.HideAtEdge });
        hide.Click += (_, _) => LoadValue(Value with { HideAtEdge = hide.IsChecked == true });
        Children.Add(snap);
        Children.Add(hide);
        Children.Add(new TextBlock { Text = "收起时保留录制红点。有警告、显示字幕或编辑位置时保持展开。",
            TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Hint"] });
        var footer = new Grid();
        footer.Children.Add(new TextBlock { Text = "可直接拖动灵动岛", Style = (Style)Application.Current.Resources["Hint"] });
        var reset = new Button { Content = "恢复默认", HorizontalAlignment = HorizontalAlignment.Right };
        reset.Click += (_, _) => LoadValue(new());
        footer.Children.Add(reset);
        Children.Add(footer);
        LoadValue(value);
    }

    private void AddSlider(string title, Slider slider, TextBlock value, Func<int, IslandSettings> update)
    {
        var row = new Grid { ColumnSpacing = 14 };
        row.ColumnDefinitions.Add(new() { Width = new(36) });
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = new(44) });
        row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(slider, title);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(value, 2);
        value.VerticalAlignment = VerticalAlignment.Center;
        value.HorizontalAlignment = HorizontalAlignment.Right;
        row.Children.Add(slider);
        row.Children.Add(value);
        Children.Add(row);
        slider.ValueChanged += (_, e) => { if (!loading) LoadValue(update((int)e.NewValue)); };
    }

    internal void LoadValue(IslandSettings next)
    {
        loading = true;
        bool animate = Value.Style != next.Style && IsLoaded;
        Value = next;
        for (int i = 0; i < options.Children.Count; i++)
        {
            var button = (Button)options.Children[i];
            bool chosen = (int)next.Style == i;
            if (animate || !IsLoaded) Motion.SelectChip(button, chosen, animate);
        }
        if (screens.Length > 1) display.SelectedIndex = Array.FindIndex(screens, s => s.DeviceName == next.Monitor) + 1;
        snap.IsChecked = next.SnapToEdge;
        hide.IsEnabled = next.SnapToEdge;
        hide.IsChecked = next.SnapToEdge && next.HideAtEdge;
        scale.Value = next.Scale;
        horizontal.Value = Math.Round(next.Horizontal / 100d);
        vertical.Value = Math.Round(next.Vertical / 100d);
        scaleText.Text = $"{scale.Value}%";
        xText.Text = $"{horizontal.Value}%";
        yText.Text = $"{vertical.Value}%";
        loading = false;
        PreviewChanged?.Invoke(next);
    }
}
