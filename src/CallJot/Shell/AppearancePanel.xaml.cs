using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using CallJot.Settings;
using Windows.Storage.Pickers;
using static CallJot.Shell.Appearance;

namespace CallJot.Shell;

public sealed partial class AppearancePanel : UserControl
{
    private static readonly string[] ModesText = ["跟随系统", "浅色", "深色"];
    private static readonly IReadOnlyDictionary<WindowMaterial, string> MaterialText = new Dictionary<WindowMaterial, string>
    {
        [WindowMaterial.Solid] = "纯色", [WindowMaterial.Mica] = "云母", [WindowMaterial.MicaAlt] = "云母 Alt",
        [WindowMaterial.Acrylic] = "亚克力", [WindowMaterial.Frosted] = "毛玻璃", [WindowMaterial.Smoked] = "烟玻璃",
        [WindowMaterial.Pearl] = "珠光玻璃", [WindowMaterial.Liquid] = "液态玻璃",
        [WindowMaterial.Transparent] = "透明", [WindowMaterial.SemiTransparent] = "半透明"
    };
    private readonly Dictionary<AccentTone, Button> chips = [];
    internal event Action<AppearanceSettings>? Selected;
    internal Window Owner { get; set; } = null!;
    private bool draggingOpacity;
    private readonly SolidColorBrush clear = new(Rgb(0, 0));

    public AppearancePanel()
    {
        InitializeComponent();
        Motion.Shadow(Slider, 6, 2);
        foreach (var (style, scene) in Scenes)
        {
            var tile = new StackPanel { Spacing = 5 };
            var frame = new Grid { Height = 78, CornerRadius = new(8) };
            var gradient = new LinearGradientBrush { EndPoint = new(1, .55) };
            gradient.GradientStops.Add(new() { Color = Rgb(scene.Light) });
            gradient.GradientStops.Add(new() { Color = Rgb(scene.Highlight), Offset = 1 });
            frame.Background = gradient;
            if (scene.Art != null)
            {
                var art = new Image { Height = 78, Stretch = Stretch.UniformToFill };
                ShowArtwork(art, scene, true);
                frame.Children.Add(art);
            }
            else
            {
                frame.Children.Add(new TextBlock { Text = "00:00:00", FontFamily = new FontFamily("Consolas"),
                    FontSize = 18, Foreground = new SolidColorBrush(Rgb(0x37404A)), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center });
            }
            var caption = new Grid { Margin = new(6, 1, 6, 0) };
            caption.Children.Add(new TextBlock { Text = scene.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            caption.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 14, HorizontalAlignment = HorizontalAlignment.Right, Foreground = DesktopWindow.Brush("Accent") });
            tile.Children.Add(frame);
            tile.Children.Add(caption);
            var button = Choice(scene.Name, tile);
            button.Padding = new(4, 4, 4, 7);
            button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.CornerRadius = new(12);
            button.Click += (_, _) => Select(Current with { Style = style });
            Grid.SetColumn(button, (int)style % 4);
            Grid.SetRow(button, (int)style / 4);
            StyleChoices.Children.Add(button);
            Motion.Press(button);
        }
        foreach (var mode in Enum.GetValues<ThemeMode>())
        {
            var button = Choice(ModesText[(int)mode], ModesText[(int)mode]);
            button.Width = 100;
            button.Height = 40;
            button.Click += (_, _) => Select(Current with { Mode = mode });
            Modes.Children.Add(button);
        }
        foreach (var (material, label) in MaterialText)
        {
            var panel = new StackPanel { Spacing = 5 };
            var preview = Preview(material);
            var shadow = new Border { IsHitTestVisible = false };
            var frame = new Grid { Height = 44 };
            frame.Children.Add(shadow);
            frame.Children.Add(preview);
            panel.Children.Add(frame);
            panel.Children.Add(new TextBlock { Text = label, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center });
            var button = Choice(label, panel);
            button.Padding = new(5);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.CornerRadius = new(10);
            button.Click += (_, _) => Select(Current with { Material = material });
            button.Tag = material;
            Grid.SetColumn(button, Materials.Children.Count % Materials.ColumnDefinitions.Count);
            Grid.SetRow(button, Materials.Children.Count / Materials.ColumnDefinitions.Count);
            Materials.Children.Add(button);
            Motion.Lift(button, frame, shadow);
            Motion.Press(button);
        }
        foreach (var (tone, color) in Appearance.Colors)
        {
            var mark = new FontIcon { Glyph = "\uE73E", FontSize = 15, Foreground = DesktopWindow.Brush("AccentText") };
            var chip = new Border { Width = 30, Height = 30, CornerRadius = new(15), Child = mark };
            var button = Choice(color.Name, chip);
            button.Width = button.Height = 44;
            button.CornerRadius = new(22);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            ToolTipService.SetToolTip(button, color.Name);
            button.Click += (_, _) => Select(Current with { Accent = tone, UseCustom = false });
            Grid.SetColumn(button, (int)tone);
            Swatches.Children.Add(button);
            chips.Add(tone, button);
            Motion.Press(button);
        }
        RemovePhoto.Click += (_, _) => Select(Current with { BackgroundPath = null });
        PhotoFit.SelectionChanged += (_, _) =>
        {
            if (PhotoFit.SelectedIndex >= 0) Select(Current with { BackgroundFit = (BackgroundFit)PhotoFit.SelectedIndex });
        };
        // Preview while dragging. Persist once on release, or immediately for keyboard and accessibility input.
        PhotoOpacity.AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => draggingOpacity = true), true);
        PhotoOpacity.AddHandler(PointerCaptureLostEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(FinishOpacity), true);
        PhotoOpacity.AddHandler(PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(FinishOpacity), true);
        PhotoOpacity.ValueChanged += (_, e) =>
        {
            int value = (int)e.NewValue;
            OpacityLabel.Text = $"{value}%";
            if (draggingOpacity)
            {
                if (Photo != null) Picture.Opacity = value / 100d;
            }
            else if (Current.BackgroundPath != null) Select(Current with { BackgroundOpacity = value });
        };
        Motion.Press(PickPhotoButton);
        Motion.Press(RemovePhoto);
        Contrast.Click += (_, _) => Select(Current with { HighContrast = Contrast.IsChecked == true });
        Reset.Click += (_, _) => Select(new());
        Motion.Press(Reset);
        Motion.Press(EditCustom);
    }

    private void FinishOpacity(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (!draggingOpacity) return;
        draggingOpacity = false;
        if (Current.BackgroundPath != null) Select(Current with { BackgroundOpacity = (int)PhotoOpacity.Value });
    }

    private async void PickPhoto(object sender, RoutedEventArgs args)
    {
        PickPhotoButton.IsEnabled = RemovePhoto.IsEnabled = Reset.IsEnabled = false;
        Windows.Storage.StorageFile file;
        Microsoft.UI.Xaml.Media.Imaging.BitmapImage image;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(Owner));
            foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".bmp" }) picker.FileTypeFilter.Add(extension);
            file = await picker.PickSingleFileAsync();
            if (file == null) return;
            if (!AppearanceSettings.IsLocalImagePath(file.Path))
            {
                ShowPhotoHint("请选择本地的 JPG、PNG 或 BMP 图片。", true);
                return;
            }
            image = await DecodePhotoAsync(file);
        }
        catch (Exception e) when (PhotoReadFailure(e))
        {
            ShowPhotoHint($"无法选择背景图片。{e.Message}", true);
            return;
        }
        finally { PickPhotoButton.IsEnabled = RemovePhoto.IsEnabled = Reset.IsEnabled = true; }
        UsePhoto(file.Path, image);
        Select(Current with { BackgroundPath = file.Path });
    }

    private void ShowPhotoHint(string? message, bool error)
    {
        PhotoHint.Text = message ?? "";
        PhotoHint.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        PhotoHint.Foreground = DesktopWindow.Brush(error ? "Danger" : "Subtle");
    }

    private Button Choice(string label, object content)
    {
        var button = new Button
        {
            Content = content, BorderThickness = new(2), Padding = new(0),
            Background = clear, BorderBrush = clear
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static Grid Preview(WindowMaterial material)
    {
        var (start, end, opacity) = material switch
        {
            WindowMaterial.Solid => (0x8494A8, 0x8494A8, 255),
            WindowMaterial.Mica => (0xB1C9EF, 0x8879C1, 194),
            WindowMaterial.MicaAlt => (0x7883BB, 0x474178, 115),
            WindowMaterial.Smoked => (0x6A7583, 0x172336, 52),
            WindowMaterial.Pearl => (0x80D5F9, 0xE8A0D6, 115),
            WindowMaterial.Frosted => (0x75CAB8, 0x438AC3, 153),
            WindowMaterial.Acrylic => (0xEEAC8E, 0x9649B3, 92),
            WindowMaterial.Transparent => (0x255C87, 0x71DAD1, 0),
            WindowMaterial.SemiTransparent => (0x255C87, 0x71DAD1, 142),
            _ => (0x6687EB, 0x24D7C6, 58)
        };
        var backdrop = new LinearGradientBrush { EndPoint = new(1, 1) };
        backdrop.GradientStops.Add(new() { Color = Rgb(start) });
        backdrop.GradientStops.Add(new() { Color = Rgb(end), Offset = 1 });
        if (material == WindowMaterial.Pearl) backdrop.GradientStops.Insert(1, new() { Color = Rgb(0xF8E2FF), Offset = .52 });
        var sample = new Grid { Height = 44, CornerRadius = new(9), Background = backdrop };
        var sheet = new Border
        {
            Margin = new(7, 8, 7, 8), CornerRadius = new(material == WindowMaterial.Liquid ? 14 : 5),
            Background = new SolidColorBrush(Rgb(0xFFFFFF, (byte)opacity)), BorderThickness = new(1),
            BorderBrush = new SolidColorBrush(Rgb(0xFFFFFF, material == WindowMaterial.Liquid ? (byte)255 : (byte)130))
        };
        var lines = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 6, 0) };
        var bars = new SolidColorBrush(opacity < 150 && material != WindowMaterial.Pearl ? Rgb(0xFFFFFF, 223) : Rgb(0x3A5163, 124));
        lines.Children.Add(new Border { Background = bars, Width = 13, Height = 3, CornerRadius = new(2), HorizontalAlignment = HorizontalAlignment.Left });
        lines.Children.Add(new Border { Background = bars, Opacity = .65, Height = 4, CornerRadius = new(2) });
        sheet.Child = lines;
        sample.Children.Add(sheet);
        return sample;
    }

    private void DensityChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Density.SelectedIndex >= 0) Select(Current with { Density = (SurfaceDensity)Density.SelectedIndex });
    }

    private void Select(AppearanceSettings value)
    {
        if (value == Current) return;
        Selected?.Invoke(value);
    }

    private static string AccentLabel => Current.UseCustom ? $"自定义 #{Current.CustomRgb:X6}" : Appearance.Colors[Current.Accent].Name;
    internal string Description => $"{CurrentScene.Name} · {ModesText[(int)Current.Mode]} · {MaterialText[Current.Material]} · {AccentLabel}" +
        (Current.BackgroundPath == null ? "" : " · 自定义背景");

    private async void PickCustom(object sender, RoutedEventArgs args)
    {
        var picker = new ColorPicker
        {
            Color = Current.CustomRgb is int saved ? Rgb(saved) : ((SolidColorBrush)DesktopWindow.Brush("Accent")).Color,
            IsAlphaEnabled = false, IsHexInputVisible = true, IsColorChannelTextInputVisible = true,
            IsColorPreviewVisible = true, IsMoreButtonVisible = false, IsColorSliderVisible = true,
            ColorSpectrumShape = ColorSpectrumShape.Box, HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(picker, "自定义强调色");
        var preview = new Border { CornerRadius = new(6), Height = 40, Padding = new(12, 0, 12, 0) };
        var sample = new TextBlock { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = DesktopWindow.Brush("AccentText"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        preview.Child = sample;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(picker);
        panel.Children.Add(preview);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "自定义颜色", Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "应用颜色", CloseButtonText = "取消"
        };
        int Value() => (picker.Color.R << 16) | (picker.Color.G << 8) | picker.Color.B;
        void Preview()
        {
            dialog.RequestedTheme = Dark ? ElementTheme.Dark : ElementTheme.Light;
            int display = AppearanceSettings.ReadableAccent(Value(), Dark);
            preview.Background = new SolidColorBrush(Rgb(display));
            sample.Text = $"按钮预览  #{display:X6}";
        }
        picker.ColorChanged += (_, _) => Preview();
        Preview();
        Appearance.Changed += Preview;
        try
        {
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                Select(Current with { UseCustom = true, CustomRgb = Value() });
        }
        finally { Appearance.Changed -= Preview; }
    }

    internal void Refresh(bool animate)
    {
        StyleName.Text = CurrentScene.Name;
        bool customPhoto = Current.BackgroundPath != null;
        PickPhotoLabel.Text = customPhoto ? "更换图片" : "选择图片";
        AutomationProperties.SetName(PickPhotoButton, PickPhotoLabel.Text);
        PhotoName.Text = customPhoto ? Path.GetFileName(Current.BackgroundPath) : "跟随界面风格";
        ToolTipService.SetToolTip(PhotoName, Current.BackgroundPath);
        PhotoOptions.Visibility = RemovePhoto.Visibility = customPhoto ? Visibility.Visible : Visibility.Collapsed;
        if (HighContrast) PhotoPreview.Visibility = Visibility.Collapsed;
        else if (Photo != null) { PhotoPreview.Source = Photo; PhotoPreview.Visibility = Visibility.Visible; }
        else ShowArtwork(PhotoPreview, CurrentScene, true);
        PhotoFit.SelectedIndex = (int)Current.BackgroundFit;
        if (!draggingOpacity) PhotoOpacity.Value = Current.BackgroundOpacity;
        OpacityLabel.Text = $"{(int)PhotoOpacity.Value}%";
        ShowPhotoHint(PhotoError ?? (customPhoto ? HighContrast ? "高对比度模式下已隐藏图片。" : "只保存图片路径，移除背景会保留原文件。" : null), PhotoError != null);
        Density.SelectedIndex = (int)Current.Density;
        Density.IsEnabled = EffectiveMaterial != WindowMaterial.Solid;
        for (int i = 0; i < StyleChoices.Children.Count; i++)
        {
            var button = (Button)StyleChoices.Children[i];
            bool selected = i == (int)Current.Style;
            var caption = (Grid)((StackPanel)button.Content).Children[1];
            caption.Children[1].Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            Mark(button, selected);
        }
        Contrast.IsChecked = HighContrast;
        Contrast.IsEnabled = !SystemContrast;
        ModeHint.Visibility = SystemContrast || Current.Mode == ThemeMode.System ? Visibility.Visible : Visibility.Collapsed;
        ModeHint.Text = SystemContrast ? "Windows 对比度主题" : Dark ? "系统深色" : "系统浅色";
        MaterialHint.Text = HighContrast ? "高对比度已启用，材质、强调色与背景偏好会保留。" : Current.Material != EffectiveMaterial
            ? TransparencyUnavailable && Current.Material is WindowMaterial.Transparent or WindowMaterial.SemiTransparent
                ? "桌面合成不可用，已临时使用纯色。" : "当前环境不支持所选材质，已使用纯色。请检查 Windows 的透明效果和对比度主题。"
            : SeeThrough ? "主窗口背景可透出后方内容，文字和卡片保留衬色。需要开启 Windows 透明效果。" : "";
        MaterialHint.Visibility = MaterialHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ColorName.Text = AccentLabel;
        CustomName.Text = Current.CustomRgb is int rgb ? $"#{rgb:X6}" : "HEX / RGB";
        ColorSample.Background = Current.CustomRgb is int custom ? new SolidColorBrush(Rgb(custom)) : DesktopWindow.Brush("StudioFill");
        AutomationProperties.SetItemStatus(EditCustom, Current.UseCustom ? "已选择" : "");
        Motion.Slide(Slide, (int)Current.Mode * 100, animate && IsLoaded);
        for (int i = 0; i < Modes.Children.Count; i++)
        {
            var button = (Button)Modes.Children[i];
            bool selected = i == (int)Current.Mode;
            button.IsEnabled = !SystemContrast;
            button.Foreground = DesktopWindow.Brush(selected ? "AccentText" : "Subtle");
            AutomationProperties.SetItemStatus(button, selected ? "已选择" : "");
        }
        foreach (Button option in Materials.Children) Mark(option, (WindowMaterial)option.Tag == Current.Material);
        foreach (var (tone, button) in chips)
        {
            var chip = (Border)button.Content;
            var palette = Appearance.Colors[tone];
            chip.Background = new SolidColorBrush(Rgb(Dark ? palette.Dark : palette.Light));
            bool active = !Current.UseCustom && tone == Current.Accent;
            chip.Child.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            Mark(button, active);
        }
    }

    private void Mark(Button button, bool selected)
    {
        button.BorderBrush = selected ? DesktopWindow.Brush("Accent") : clear;
        AutomationProperties.SetItemStatus(button, selected ? "已选择" : "");
    }
}
