using System.Text.Json.Serialization;

namespace CallJot.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<ThemeMode>))]
internal enum ThemeMode { System, Light, Dark }

[JsonConverter(typeof(JsonStringEnumConverter<WindowMaterial>))]
internal enum WindowMaterial { Solid, Mica, Frosted, Acrylic, Liquid, MicaAlt, Smoked, Pearl }

[JsonConverter(typeof(JsonStringEnumConverter<SurfaceDensity>))]
internal enum SurfaceDensity { Airy, Standard, Dense }

[JsonConverter(typeof(JsonStringEnumConverter<AccentTone>))]
internal enum AccentTone { Jade, Cyan, Ocean, Indigo, Violet, Orchid, Rose, Coral, Amber, Lime, Forest, Slate }

[JsonConverter(typeof(JsonStringEnumConverter<VisualStyle>))]
internal enum VisualStyle { Classic, Dawn, Orbit, Vinyl, Minimal, Aurora, Sakura, Tape }

internal sealed record AppearanceSettings
{
    public ThemeMode Mode { get; init; } = ThemeMode.System;
    public VisualStyle Style { get; init; } = VisualStyle.Classic;
    public bool LibraryTiles { get; init; }
    public WindowMaterial Material { get; init; } = WindowMaterial.Mica;
    public SurfaceDensity Density { get; init; } = SurfaceDensity.Standard;
    public AccentTone Accent { get; init; } = AccentTone.Jade;

    public int? CustomRgb { get; init; }
    public bool UseCustom { get; init; }

    internal bool IsValid => Enum.IsDefined(Style) && Enum.IsDefined(Mode) && Enum.IsDefined(Material) && Enum.IsDefined(Density) && Enum.IsDefined(Accent) &&
        (CustomRgb is >= 0 and <= 0xFFFFFF || (CustomRgb == null && !UseCustom));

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
