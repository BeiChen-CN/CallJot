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

    internal sealed record Scene(string Name, string? Art, int Light, int Dark, int Highlight, int Shadow);
    internal static readonly IReadOnlyDictionary<VisualStyle, Scene> Scenes = new Dictionary<VisualStyle, Scene>
    {
        [VisualStyle.Classic] = new("经典", "Studio", 0xF5F7FA, 0x1B1C20, 0x9EDFC8, 0x24675C),
        [VisualStyle.Dawn] = new("晨岚", "Dawn", 0xFFF6EF, 0x251C24, 0xFFBE98, 0x864D59),
        [VisualStyle.Orbit] = new("星轨", "Orbit", 0xF2F2FF, 0x15162A, 0xB4AEFF, 0x5542B7),
        [VisualStyle.Vinyl] = new("黑胶", "Vinyl", 0xFCF6E8, 0x211D19, 0xF9C87F, 0x935326),
        [VisualStyle.Minimal] = new("极简", null, 0xF6F7F8, 0x18191B, 0xD7DCE4, 0x383C43),
        [VisualStyle.Aurora] = new("极光湖", "Aurora", 0xECF8F7, 0x101F2B, 0x8BD7CA, 0x16515B),
        [VisualStyle.Sakura] = new("春樱", "Sakura", 0xFFF5F7, 0x2A1D2A, 0xF9BED2, 0x934867),
        [VisualStyle.Tape] = new("磁带", "Tape", 0xEFF8FD, 0x152537, 0x9FD4F1, 0x2F6180)
    };
    internal static Scene CurrentScene => Scenes[Current.Style];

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
        var tone = Rgb(Dark ? scene.Shadow : scene.Highlight);
        bool illustrated = settings.Style is not (VisualStyle.Classic or VisualStyle.Minimal);
        var card = Rgb(Dark ? 0x2B2C31 : 0xFFFFFF);
        if (illustrated) card = Mix(card, tone, Dark ? .20 : .09);
        var ink = Rgb(Dark ? 0xFFFFFF : 0x10151A);
        var onAccent = Rgb(Dark ? 0x12141B : 0xFFFFFF);
        Set("Accent", accent);
        Set("AccentTextFillColorPrimaryBrush", accent);
        Set("AccentFillColorDefaultBrush", accent);
        Set("AccentFillColorSecondaryBrush", Mix(accent, page, .08));
        Set("AccentFillColorTertiaryBrush", Mix(accent, page, .16));
        Set("TextOnAccentFillColorPrimaryBrush", onAccent);
        Set("TextOnAccentFillColorSecondaryBrush", onAccent);
        Set("AccentText", onAccent);
        Set("Mint", Mix(card, accent, Dark ? .13 : .09));
        Set("Subtle", Rgb(Dark ? 0xDADEE7 : 0x394655));
        Set("Danger", Rgb(Dark ? 0xFFA29A : 0xB42318));
        Set("TimerInk", Mix(ink, illustrated ? tone : accent, Dark ? .16 : .28));
        Set("MeterTrack", Mix(card, ink, .16));
        if (settings.Style == VisualStyle.Minimal) Gradient("StudioFill", card, card);
        else if (illustrated) Gradient("StudioFill", Mix(card, tone, .15), Mix(card, tone, .90));
        else Gradient("StudioFill", Mix(card, accent, .06), Mix(card, accent, Dark ? .25 : .22));
        ApplyMaterial(page, card, ink, illustrated ? tone : accent);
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
            WindowMaterial.Mica => (0, 112, 202, .01),
            WindowMaterial.MicaAlt => (0, 50, 174, .05),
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
        var line = Mix(ink, accent, illustrated ? .25 : 0, Dark ? (byte)42 : (byte)30);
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
