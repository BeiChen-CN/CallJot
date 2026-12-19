using System.Text.Json.Serialization;

namespace CallJot.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<ThemeMode>))]
internal enum ThemeMode { System, Light, Dark }

[JsonConverter(typeof(JsonStringEnumConverter<WindowMaterial>))]
internal enum WindowMaterial { Solid, Mica, Frosted, Acrylic, Liquid, MicaAlt, Smoked, Pearl, Transparent, SemiTransparent }

[JsonConverter(typeof(JsonStringEnumConverter<BackgroundFit>))]
internal enum BackgroundFit { Cover, Contain, Stretch }

[JsonConverter(typeof(JsonStringEnumConverter<SurfaceDensity>))]
internal enum SurfaceDensity { Airy, Standard, Dense }

[JsonConverter(typeof(JsonStringEnumConverter<AccentTone>))]
internal enum AccentTone { Jade, Cyan, Ocean, Indigo, Violet, Orchid, Rose, Coral, Amber, Lime, Forest, Slate }

[JsonConverter(typeof(JsonStringEnumConverter<VisualStyle>))]
internal enum VisualStyle { Classic, Dawn, Orbit, Vinyl, Minimal, Aurora, Sakura, Tape }

internal sealed record AppearanceSettings
{
    public ThemeMode Mode { get; init; } = ThemeMode.System;
    public VisualStyle Style { get; init; } = VisualStyle.Minimal;
    public bool LibraryTiles { get; init; }
    public bool MotionEnabled { get; init; } = true;
    public bool HighContrast { get; init; }
    public int MotionSpeed { get; init; } = 100;
    public int MotionIntensity { get; init; } = 100;
    public WindowMaterial Material { get; init; } = WindowMaterial.Mica;
    public SurfaceDensity Density { get; init; } = SurfaceDensity.Standard;
    public AccentTone Accent { get; init; } = AccentTone.Ocean;

    public int? CustomRgb { get; init; }
    public bool UseCustom { get; init; }
    public string? BackgroundPath { get; init; }
    public int BackgroundOpacity { get; init; } = 45;
    public BackgroundFit BackgroundFit { get; init; }

    internal bool IsValid => Enum.IsDefined(Style) && Enum.IsDefined(Mode) && Enum.IsDefined(Material) && Enum.IsDefined(Density) && Enum.IsDefined(Accent) &&
        Enum.IsDefined(BackgroundFit) && BackgroundOpacity is >= 0 and <= 100 &&
        MotionSpeed is >= 50 and <= 200 && MotionIntensity is >= 0 and <= 100 &&
        (BackgroundPath == null || IsLocalImagePath(BackgroundPath)) &&
        (CustomRgb is >= 0 and <= 0xFFFFFF || (CustomRgb == null && !UseCustom));

    // A photo can move or be temporarily unavailable. Keep the user's other preferences in that case.
    internal static bool IsLocalImagePath(string path) => path is [_, ':', ..] &&
        Path.IsPathFullyQualified(path) && !path.Contains('\0') &&
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp";

    // Retain the original color for the picker and glass tint. Adjust only the foreground variant.
    internal static int ReadableAccent(int rgb, bool dark)
    {
        static double Channel(int value)
        {
            double s = (value & 255) / 255d;
            return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4);
        }
        for (int step = 0; step <= 100; step++)
        {
            int Blend(int channel) => ((channel & 255) * (100 - step) + (dark ? 255 : 0) * step) / 100;
            int result = Blend(rgb >> 16) << 16 | Blend(rgb >> 8) << 8 | Blend(rgb);
            double luminance = .2126 * Channel(result >> 16) + .7152 * Channel(result >> 8) + .0722 * Channel(result);
            if (dark ? luminance >= .53 : luminance <= .11) return result;
        }
        return dark ? 0xFFFFFF : 0;
    }
}
