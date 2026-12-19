using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using CallJot.Settings;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace CallJot.Shell;

internal static class Appearance
{
    internal sealed record Swatch(string Name, int Light, int Dark);
    internal static readonly IReadOnlyDictionary<AccentTone, Swatch> Colors = new Dictionary<AccentTone, Swatch>
    {
        [AccentTone.Jade] = new("翡翠绿", 0x00765E, 0x66E5C1),
        [AccentTone.Cyan] = new("湖水青", 0x006C85, 0x5CD9F2),
        [AccentTone.Ocean] = new("海洋蓝", 0x0067BE, 0x74BEFF),
        [AccentTone.Indigo] = new("靛蓝", 0x404DC4, 0xA5AEFF),
        [AccentTone.Violet] = new("鸢尾紫", 0x7541BF, 0xCCA5FF),
        [AccentTone.Orchid] = new("兰花紫", 0x97399B, 0xF69EFA),
        [AccentTone.Rose] = new("玫瑰粉", 0xB22065, 0xFF9AC7),
        [AccentTone.Coral] = new("珊瑚红", 0xB73239, 0xFF9D93),
        [AccentTone.Amber] = new("琥珀橙", 0xA04C00, 0xFFBB6A),
        [AccentTone.Lime] = new("青柠", 0x617106, 0xCDE471),
        [AccentTone.Forest] = new("松林绿", 0x257039, 0x8DE99A),
        [AccentTone.Slate] = new("雾蓝灰", 0x4C627B, 0xBDD3EF)
    };

    internal sealed record Scene(
        string Name, string EnglishName,
        string Subtitle, string EnglishSubtitle,
        string? Art,
        int Light, int Dark,
        int LightCard, int DarkCard,
        int LightSubtle, int DarkSubtle,
        byte LightLineAlpha, byte DarkLineAlpha,
        int Highlight, int Shadow,
        bool MonospaceTimer = false);

    internal static readonly VisualStyle[] Presets =
    [
        VisualStyle.Minimal,
        VisualStyle.Classic,
        VisualStyle.Dawn,
        VisualStyle.Tape
    ];

    internal static VisualStyle NormalizeStyle(VisualStyle style) => style switch
    {
        VisualStyle.Minimal => VisualStyle.Minimal,
        VisualStyle.Classic => VisualStyle.Classic,
        VisualStyle.Dawn or VisualStyle.Sakura => VisualStyle.Dawn,
        _ => VisualStyle.Tape
    };

    private static readonly Scene FluentScene = new(
        "Fluent 原生", "Fluent", "标准 Win11 层级", "Standard Win11", null,
        0xF3F3F3, 0x202020, 0xFFFFFF, 0x2B2B2B, 0x5D5D5D, 0xC6C6C6, 18, 28, 0xE5E5E5, 0x383838);
    private static readonly Scene FlatScene = new(
        "扁平极简", "Flat", "极淡边界与留白", "Whisper borders", null,
        0xF7F8FA, 0x141517, 0xFFFFFF, 0x1C1E21, 0x646B75, 0xA8B0BA, 11, 18, 0xE6E9EE, 0x2A2D32);
    private static readonly Scene PaperScene = new(
        "暖白笔记", "Paper", "柔和纸感，适合阅读", "Warm for reading", null,
        0xF6F2EB, 0x211E1B, 0xFCFBF8, 0x2B2723, 0x6B6257, 0xC4BCB2, 20, 28, 0xE8E1D6, 0x3D3731);
    private static readonly Scene StudioScene = new(
        "工作台", "Studio", "锐利边界，等宽时间", "Crisp mono console", null,
        0xEEF1F5, 0x13161B, 0xFFFFFF, 0x1B1F27, 0x4E5866, 0xB4BECC, 32, 44, 0xD6DCE6, 0x2C3340,
        MonospaceTimer: true);

    internal static readonly IReadOnlyDictionary<VisualStyle, Scene> Scenes = new Dictionary<VisualStyle, Scene>
    {
        [VisualStyle.Minimal] = FluentScene,
        [VisualStyle.Classic] = FlatScene,
        [VisualStyle.Dawn] = PaperScene,
        [VisualStyle.Sakura] = PaperScene,
        [VisualStyle.Tape] = StudioScene,
        [VisualStyle.Vinyl] = StudioScene,
        [VisualStyle.Orbit] = StudioScene,
        [VisualStyle.Aurora] = StudioScene
    };
    internal static Scene CurrentScene => Scenes[NormalizeStyle(Current.Style)];

    internal static void ShowArtwork(Microsoft.UI.Xaml.Controls.Image image, Scene scene, bool preview = false)
    {
        image.Visibility = scene.Art == null || HighContrast && !preview ? Visibility.Collapsed : Visibility.Visible;
        if (image.Visibility == Visibility.Visible) image.Source = ArtworkSource(image.Source, scene, preview);
    }

    internal static BitmapImage? ArtworkSource(ImageSource? source, Scene scene, bool preview = false)
    {
        if (scene.Art == null) return null;
        var uri = new Uri($"ms-appx:///Assets/{scene.Art}{(preview ? "Preview" : "")}.png");
        if (source is BitmapImage existing && existing.UriSource == uri) return existing;
        return new BitmapImage { DecodePixelHeight = preview ? 150 : 400, UriSource = uri };
    }

    private static readonly List<Window> Windows = [];
    private static readonly UISettings SystemSettings = new();
    private static readonly DispatcherQueue Queue = DispatcherQueue.GetForCurrentThread();
    internal static AppearanceSettings Current { get; private set; } = new();
    internal static bool Dark { get; private set; }
    internal static WindowMaterial EffectiveMaterial { get; private set; }
    internal static event Action? Changed;
    internal static bool Animations => Current.MotionEnabled && SystemSettings.AnimationsEnabled && !HighContrast;
    internal static bool SystemContrast { get; private set; }
    internal static bool HighContrast => SystemContrast || Current.HighContrast;
    internal static Color ContrastBackground { get; private set; }
    internal static Color ContrastForeground { get; private set; }
    internal static Color ContrastSelection { get; private set; }
    internal static Color ContrastSelectionText { get; private set; }
    internal static bool SeeThrough => EffectiveMaterial is WindowMaterial.Transparent or WindowMaterial.SemiTransparent;
    internal static bool TransparencyUnavailable { get; private set; }
    internal static ImageBrush Picture { get; } = new();
    internal static BitmapImage? Photo { get; private set; }
    internal static string? PhotoError { get; private set; }
    private static string? photoPath;

    internal static async Task<BitmapImage> DecodePhotoAsync(StorageFile file)
    {
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var image = new BitmapImage();
        const int maxSide = 2560;
        if (Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight) > maxSide)
        {
            if (decoder.OrientedPixelWidth >= decoder.OrientedPixelHeight) image.DecodePixelWidth = maxSide;
            else image.DecodePixelHeight = maxSide;
        }
        stream.Seek(0);
        await image.SetSourceAsync(stream);
        return image;
    }

    internal static bool PhotoReadFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException;

    internal static void UsePhoto(string path, BitmapImage image)
    {
        photoPath = path;
        Photo = image;
        PhotoError = null;
        if (Current.BackgroundPath == path) Changed?.Invoke();
    }

    private static async void RestorePhoto(string? path)
    {
        photoPath = path;
        Photo = null;
        PhotoError = null;
        if (path == null) return;
        BitmapImage image;
        try { image = await DecodePhotoAsync(await StorageFile.GetFileFromPathAsync(path)); }
        catch (Exception e) when (PhotoReadFailure(e))
        {
            if (photoPath != path || Photo != null) return;
            PhotoError = "无法读取背景图片，已显示当前风格。请重新选择图片。";
            Changed?.Invoke();
            return;
        }
        if (photoPath == path && Photo == null) UsePhoto(path, image);
    }

    static Appearance()
    {
        // WinUI resolves the built-in aliases before application brushes are loaded.
        var resources = Application.Current.Resources;
        foreach (var name in new[] { "ToggleSwitchFillOn", "ToggleSwitchStrokeOn", "AccentButtonBackground" })
        {
            resources[name] = resources["Accent"];
            resources[name + "PointerOver"] = resources["AccentFillColorSecondaryBrush"];
            resources[name + "Pressed"] = resources["AccentFillColorTertiaryBrush"];
        }
        foreach (var name in new[] { "ToggleSwitchKnobFillOn", "AccentButtonForeground" })
        {
            resources[name] = resources["AccentText"];
            resources[name + "PointerOver"] = resources["AccentText"];
            resources[name + "Pressed"] = resources["AccentText"];
        }
        resources["NavigationViewSelectionIndicatorForeground"] = resources["Accent"];
        SystemSettings.ColorValuesChanged += (_, _) => Queue.TryEnqueue(() => Apply(Current));
        SystemSettings.AdvancedEffectsEnabledChanged += (_, _) => Queue.TryEnqueue(() => Apply(Current));
    }

    internal static void Attach(Window window)
    {
        Windows.Add(window);
        window.Closed += (_, _) => Windows.Remove(window);
        ApplyWindow(window);
    }

    private static void ApplyWindow(Window window)
    {
        var root = (FrameworkElement)window.Content;
        root.RequestedTheme = Dark ? ElementTheme.Dark : ElementTheme.Light;
        var title = window.AppWindow.TitleBar;
        title.ButtonForegroundColor = HighContrast ? ContrastForeground : Rgb(Dark ? 0xFFFFFF : 0x171717);
        title.ButtonInactiveForegroundColor = HighContrast ? ContrastForeground : Rgb(Dark ? 0xAAAAAA : 0x666666);
        title.ButtonHoverForegroundColor = HighContrast ? ContrastSelectionText : title.ButtonForegroundColor;
        title.ButtonHoverBackgroundColor = HighContrast ? ContrastSelection : Rgb(Dark ? 0xFFFFFF : 0, 25);
        if (SeeThrough && window is MainWindow)
        {
            if (window.SystemBackdrop is not DesktopTransparency)
                window.SystemBackdrop = new DesktopTransparency(WinRT.Interop.WindowNative.GetWindowHandle(window), () =>
                {
                    TransparencyUnavailable = true;
                    Queue.TryEnqueue(() => Apply(Current));
                });
        }
        else if (EffectiveMaterial == WindowMaterial.Solid || (SeeThrough && !DesktopAcrylicController.IsSupported()))
            window.SystemBackdrop = null;
        else if (EffectiveMaterial is WindowMaterial.Mica or WindowMaterial.MicaAlt)
        {
            var kind = EffectiveMaterial == WindowMaterial.Mica ? MicaKind.Base : MicaKind.BaseAlt;
            if (window.SystemBackdrop is MicaBackdrop mica) mica.Kind = kind;
            else window.SystemBackdrop = new MicaBackdrop { Kind = kind };
        }
        else if (window.SystemBackdrop is not DesktopAcrylicBackdrop)
            window.SystemBackdrop = new DesktopAcrylicBackdrop();
    }

    internal static Color Rgb(int rgb, byte alpha = 255) => Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    internal static Color Mix(Color a, Color b, double amount, byte alpha = 255) => Color.FromArgb(alpha,
        (byte)(a.R + (b.R - a.R) * amount), (byte)(a.G + (b.G - a.G) * amount), (byte)(a.B + (b.B - a.B) * amount));
    private static void Set(string name, Color color) => ((SolidColorBrush)DesktopWindow.Brush(name)).Color = color;
    private static void Gradient(string name, params Color[] colors)
    {
        var stops = ((LinearGradientBrush)DesktopWindow.Brush(name)).GradientStops;
        for (int i = 0; i < colors.Length; i++) stops[i].Color = colors[i];
    }

    internal static void Apply(AppearanceSettings settings)
    {
        Current = settings;
        SystemContrast = System.Windows.Forms.SystemInformation.HighContrast;
        Dark = SystemContrast ? System.Drawing.SystemColors.Window.GetBrightness() < .5f : settings.Mode == ThemeMode.Dark ||
            settings.Mode == ThemeMode.System && SystemSettings.GetColorValue(UIColorType.Background).R < 128;
        if (photoPath != settings.BackgroundPath) RestorePhoto(settings.BackgroundPath);
        EffectiveMaterial = HighContrast || !SystemSettings.AdvancedEffectsEnabled ? WindowMaterial.Solid : settings.Material switch
        {
            WindowMaterial.Solid => WindowMaterial.Solid,
            WindowMaterial.Transparent or WindowMaterial.SemiTransparent => TransparencyUnavailable ? WindowMaterial.Solid : settings.Material,
            WindowMaterial.Mica or WindowMaterial.MicaAlt => MicaController.IsSupported() ? settings.Material : WindowMaterial.Solid,
            _ => DesktopAcrylicController.IsSupported() ? settings.Material : WindowMaterial.Solid
        };
        if (HighContrast)
        {
            ApplyContrast();
            foreach (var window in Windows) ApplyWindow(window);
            Changed?.Invoke();
            return;
        }
        var swatch = Colors[settings.Accent];
        var accent = Rgb(settings.UseCustom && settings.CustomRgb is int rgb
            ? AppearanceSettings.ReadableAccent(rgb, Dark) : Dark ? swatch.Dark : swatch.Light);
        var scene = CurrentScene;
        var page = Rgb(Dark ? scene.Dark : scene.Light);
        var card = Rgb(Dark ? scene.DarkCard : scene.LightCard);
        var ink = Rgb(Dark ? 0xFFFFFF : 0x1A1A1A);
        var onAccent = Rgb(Dark ? 0x12141B : 0xFFFFFF);
        Set("Accent", accent);
        Set("AccentTextFillColorPrimaryBrush", accent);
        Set("AccentFillColorDefaultBrush", accent);
        Set("AccentFillColorSecondaryBrush", Mix(accent, page, .08));
        Set("AccentFillColorTertiaryBrush", Mix(accent, page, .16));
        Set("TextOnAccentFillColorPrimaryBrush", onAccent);
        Set("TextOnAccentFillColorSecondaryBrush", onAccent);
        Set("AccentText", onAccent);
        Set("Mint", Mix(card, ink, Dark ? .08 : .045));
        Set("Subtle", Rgb(Dark ? scene.DarkSubtle : scene.LightSubtle));
        Set("Danger", Rgb(Dark ? 0xFF99A4 : 0xC42B1C));
        Set("TimerInk", ink);
        Set("MeterTrack", Mix(card, ink, .10));
        Gradient("StudioFill", card, card);
        ApplyMaterial(page, card, ink, accent);
        foreach (var window in Windows) ApplyWindow(window);
        Changed?.Invoke();
    }

    private static void ApplyContrast()
    {
        ContrastBackground = Rgb(SystemContrast ? System.Drawing.SystemColors.Window.ToArgb() : Dark ? 0 : 0xFFFFFF);
        ContrastForeground = Rgb(SystemContrast ? System.Drawing.SystemColors.WindowText.ToArgb() : Dark ? 0xFFFFFF : 0);
        ContrastSelection = Rgb(SystemContrast ? System.Drawing.SystemColors.Highlight.ToArgb() : Dark ? 0xFFEF69 : 0x003F91);
        ContrastSelectionText = Rgb(SystemContrast ? System.Drawing.SystemColors.HighlightText.ToArgb() : Dark ? 0 : 0xFFFFFF);
        foreach (var name in new[] { "Surface", "PageBrush", "StageBrush" }) Set(name, ContrastBackground);
        Set("MeterTrack", Mix(ContrastBackground, ContrastForeground, .29));
        Set("Mint", Mix(ContrastBackground, ContrastForeground, .16));
        foreach (var name in new[] { "Subtle", "TimerInk", "Danger", "Line", "AccentTextFillColorPrimaryBrush" }) Set(name, ContrastForeground);
        foreach (var name in new[] { "Accent", "AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush" }) Set(name, ContrastSelection);
        foreach (var name in new[] { "AccentText", "TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSecondaryBrush" }) Set(name, ContrastSelectionText);
        Gradient("PanelFill", ContrastBackground, ContrastBackground, ContrastBackground);
        Gradient("PanelEdge", ContrastForeground, ContrastForeground, ContrastForeground);
        Gradient("StudioFill", ContrastBackground, ContrastBackground);
    }

    private static void ApplyMaterial(Color page, Color card, Color ink, Color accent)
    {
        bool liquid = EffectiveMaterial == WindowMaterial.Liquid;
        var (baseAlpha, pageAlpha, cardAlpha, tint) = EffectiveMaterial switch
        {
            WindowMaterial.Mica => (0, 88, 212, .0),
            WindowMaterial.MicaAlt => (0, 40, 186, .02),
            WindowMaterial.Acrylic => (0, 42, 136, .07),
            WindowMaterial.Frosted => (66, 125, 180, .11),
            WindowMaterial.Smoked => (108, 88, 164, .03),
            WindowMaterial.Pearl => (53, 80, 156, .04),
            WindowMaterial.Liquid => (18, 32, 108, .14),
            WindowMaterial.Transparent => (0, 0, 182, 0d),
            WindowMaterial.SemiTransparent => (128, 42, 208, .05),
            _ => (255, 255, 255, 0d)
        };
        if (EffectiveMaterial == WindowMaterial.Smoked)
        {
            page = Mix(page, Rgb(Dark ? 0x05060B : 0x99A7B5), .78);
            card = Mix(card, Rgb(Dark ? 0x090F18 : 0xE0E6EE), .56);
        }
        byte Alpha(int value) => (byte)(Current.Density switch
        {
            SurfaceDensity.Airy when value < 255 => value * .64,
            SurfaceDensity.Dense when value > 0 => value + (255 - value) * .52,
            _ => value
        });
        Set("Surface", Mix(page, accent, tint, Alpha(baseAlpha)));
        // Secondary windows have no image layer. Keep their own text and controls on a stable surface.
        Set("PageBrush", Mix(page, accent, tint, SeeThrough ? (byte)220 : Alpha(pageAlpha)));
        bool photo = Current.BackgroundPath != null && !HighContrast;
        bool illustrated = !HighContrast && CurrentScene.Art != null && !SeeThrough;
        byte stageAlpha = Alpha(pageAlpha);
        if (photo || illustrated) stageAlpha = Math.Min(stageAlpha, photo ? (byte)40 : (byte)72);
        Set("StageBrush", Mix(page, accent, tint, stageAlpha));
        var line = Mix(ink, accent, 0, Dark ? CurrentScene.DarkLineAlpha : CurrentScene.LightLineAlpha);
        Set("Line", line);
        byte CardOpacity(int value) => photo || SeeThrough ? Math.Max(Alpha(value), Dark ? (byte)178 : (byte)170) : Alpha(value);
        var fill = Mix(card, accent, tint / 2, CardOpacity(cardAlpha));
        var white = Rgb(0xFFFFFF);
        if (liquid)
        {
            Gradient("PanelFill", Mix(card, white, Dark ? .16 : .8, CardOpacity(164)), fill, Mix(card, accent, .12, CardOpacity(162)));
            Gradient("PanelEdge", Rgb(0xFFFFFF, Dark ? (byte)132 : (byte)242), Rgb(0xFFFFFF, 38), Mix(white, accent, .28, 124));
        }
        else if (EffectiveMaterial == WindowMaterial.Pearl)
        {
            var blue = Rgb(0x87D9FA);
            var rose = Rgb(0xF5AADA);
            Gradient("PanelFill", Mix(card, blue, .16, CardOpacity(180)), fill, Mix(card, rose, .14, CardOpacity(180)));
            Gradient("PanelEdge", Mix(white, blue, .66, 177), Rgb(0xFFFFFF, 85), Mix(white, rose, .68, 177));
        }
        else if (EffectiveMaterial == WindowMaterial.Smoked)
        {
            Gradient("PanelFill", Mix(card, ink, .045, CardOpacity(189)), fill, Mix(card, page, .14, CardOpacity(182)));
            Gradient("PanelEdge", Rgb(0xFFFFFF, 77), line, Rgb(0, 54));
        }
        else
        {
            if (illustrated && !photo)
                Gradient("PanelFill", Mix(card, accent, Dark ? .16 : .09, fill.A), fill, Mix(card, accent, .05, fill.A));
            else Gradient("PanelFill", fill, fill, fill);
            var rim = EffectiveMaterial == WindowMaterial.Frosted || SeeThrough
                ? Rgb(0xFFFFFF, Dark ? (byte)84 : (byte)228) : line;
            Gradient("PanelEdge", rim, line, illustrated ? Mix(ink, accent, .65, 70) : line);
        }
    }
}
