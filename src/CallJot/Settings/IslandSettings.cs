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
    public bool SnapToEdge { get; init; }
    public bool HideAtEdge { get; init; }
    internal bool AtEdge => SnapToEdge && (Horizontal is 0 or 10000 || Vertical is 0 or 10000);
    internal bool IsValid => Enum.IsDefined(Style) && Scale is >= 75 and <= 150 &&
        Horizontal is >= 0 and <= 10000 && Vertical is >= 0 and <= 10000;

    // Normalize against the free space so both edge and centre anchors survive DPI changes.
    internal Point Place(Rectangle work, Size bubble, int inset)
    {
        int At(int start, int length, int extent, int fraction)
        {
            int margin = SnapToEdge ? 0 : Math.Min(inset, Math.Max(0, length - extent) / 2);
            return start + margin + (int)Math.Round(Math.Max(0, length - extent - 2 * margin) * (fraction / 10000d));
        }
        return new(At(work.Left, work.Width, bubble.Width, Horizontal), At(work.Top, work.Height, bubble.Height, Vertical));
    }

    internal IslandSettings MoveTo(Rectangle work, Size bubble, int inset, Point topLeft, string monitor)
    {
        int Fraction(int value, int start, int length, int extent)
        {
            int margin = SnapToEdge ? 0 : inset;
            int space = length - extent - 2 * margin;
            if (space <= 0) return 5000;
            int offset = Math.Clamp(value - start - margin, 0, space);
            // Three scaled 8-DIP insets. Pick the nearer side if the two ranges overlap.
            if (SnapToEdge && Math.Min(offset, space - offset) <= 3 * inset)
                return offset <= space - offset ? 0 : 10000;
            return (int)Math.Round(10000d * offset / space);
        }
        return this with
        {
            Horizontal = Fraction(topLeft.X, work.Left, work.Width, bubble.Width),
            Vertical = Fraction(topLeft.Y, work.Top, work.Height, bubble.Height),
            Monitor = monitor
        };
    }

    // Keep the hover target inside the restored pill, even at a corner or shared screen edge.
    internal Point TabPosition(Rectangle work, Size bubble, Size tab)
    {
        var point = Place(work, bubble, 0);
        if (Vertical is 0 or 10000)
            return new(point.X + (bubble.Width - tab.Width) / 2, Vertical == 0 ? work.Top : work.Bottom - tab.Height);
        return new(Horizontal == 0 ? work.Left : work.Right - tab.Width, point.Y + (bubble.Height - tab.Height) / 2);
    }
}
