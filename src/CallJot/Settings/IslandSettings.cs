using System.Drawing;
using System.Text.Json.Serialization;

namespace CallJot.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<IslandStyle>))]
internal enum IslandStyle { Graphite, Porcelain, Aurora, Sunset, Compact }

internal sealed record IslandSettings
{
    public IslandStyle Style { get; init; }
    public int Scale { get; init; } = 100;
    public int Horizontal { get; init; } = 5000;
    public int Vertical { get; init; }
    public string? Monitor { get; init; }
    internal bool IsValid => Enum.IsDefined(Style) && Scale is >= 75 and <= 150 &&
        Horizontal is >= 0 and <= 10000 && Vertical is >= 0 and <= 10000;

    // Normalize against the free space so both edge and centre anchors survive DPI changes.
    internal Point Place(Rectangle work, Size bubble, int inset)
    {
        int At(int start, int length, int extent, int fraction)
        {
            int margin = Math.Min(inset, Math.Max(0, length - extent) / 2);
            return start + margin + (int)Math.Round(Math.Max(0, length - extent - 2 * margin) * (fraction / 10000d));
        }
        return new(At(work.Left, work.Width, bubble.Width, Horizontal), At(work.Top, work.Height, bubble.Height, Vertical));
    }

    internal IslandSettings MoveTo(Rectangle work, Size bubble, int inset, Point topLeft, string monitor)
    {
        int Fraction(int value, int start, int length, int extent)
        {
            int space = length - extent - 2 * inset;
            if (space <= 0) return 5000;
            return (int)Math.Round(10000 * Math.Clamp((value - start - inset) / (double)space, 0, 1));
        }
        return this with
        {
            Horizontal = Fraction(topLeft.X, work.Left, work.Width, bubble.Width),
            Vertical = Fraction(topLeft.Y, work.Top, work.Height, bubble.Height),
            Monitor = monitor
        };
    }
}
