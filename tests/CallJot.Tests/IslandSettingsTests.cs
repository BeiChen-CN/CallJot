using System.Drawing;
using CallJot.Settings;

namespace CallJot.Tests;

[TestClass]
public class IslandSettingsTests
{
    [TestMethod]
    public void DefaultRemainsTopCenteredAsIslandExpands()
    {
        var work = new Rectangle(0, 0, 2560, 1392);
        var settings = new IslandSettings();
        foreach (var size in new[] { new Size(288, 60), new Size(522, 168) })
            Assert.AreEqual(new Point((2560 - size.Width) / 2, 12), settings.Place(work, size, 12));
    }

    [TestMethod]
    public void DragOnSecondaryScreenStaysInsideWorkAreaAcrossScales()
    {
        var bounds = new Rectangle(-1920, -120, 1920, 1040);
        var small = new Size(144, 30);
        var large = new Size(522, 168);
        var options = new IslandSettings().MoveTo(bounds, small, 6, new(-1120, 358), "secondary");
        Assert.AreEqual(new Point(-1120, 358), options.Place(bounds, small, 6));
        foreach (var corner in new[] { new Point(-5000, -2000), new Point(1000, -2000), new Point(-5000, 2000), new Point(1000, 2000) })
        {
            var moved = options.MoveTo(bounds, small, 6, corner, "secondary");
            var pos = moved.Place(bounds, large, 12);
            Assert.AreEqual(corner.X < 0 ? bounds.Left + 12 : bounds.Right - large.Width - 12, pos.X);
            Assert.AreEqual(corner.Y < 0 ? bounds.Top + 12 : bounds.Bottom - large.Height - 12, pos.Y);
        }
    }

    [TestMethod]
    public void SavedIslandRecoversIndependentlyOfColorAndReminderPreferences()
    {
        var path = Path.GetTempFileName();
        try
        {
            var state = new AppSettings { AutoRecordEnabled = false, Appearance = new() { Style = VisualStyle.Aurora } };
            foreach (var style in Enum.GetValues<IslandStyle>())
            {
                var options = new IslandSettings { Style = style, Scale = 150, Horizontal = 9342, Vertical = 6222, Monitor = "display-2" };
                (state with { Island = options }).Save(path);
                Assert.AreEqual(options, AppSettings.Load(path, out _).Island);
            }
            (state with { Island = new() { Scale = 200 } }).Save(path);
            var recovered = AppSettings.Load(path, out var warning);
            Assert.IsNotNull(warning);
            Assert.AreEqual(state, recovered);
        }
        finally { File.Delete(path); }
    }
}
