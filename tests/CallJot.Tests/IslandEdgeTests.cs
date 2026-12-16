using System.Drawing;
using CallJot.Settings;
using CallJot.Shell;

namespace CallJot.Tests;

[TestClass]
public class IslandEdgeTests
{
    private static readonly Rectangle Secondary = new(-1920, -240, 1920, 1040);
    private static readonly IslandSettings Dockable = new() { SnapToEdge = true, HideAtEdge = true };

    [TestMethod]
    public void DragUsesScaledSnapDistanceAndReleasesAwayFromEdge()
    {
        var bubble = new Size(288, 60);
        var near = new Point(Secondary.Left + 36, 160);
        var free = new IslandSettings().MoveTo(Secondary, bubble, 12, near, "left");
        Assert.AreEqual(near, free.Place(Secondary, bubble, 12));
        Assert.IsFalse(free.AtEdge);

        var docked = Dockable.MoveTo(Secondary, bubble, 12, near, "left");
        Assert.AreEqual(new Point(Secondary.Left, 160), docked.Place(Secondary, bubble, 12));
        Assert.IsTrue(docked.AtEdge);
        var beyond = new Point(near.X + 1, near.Y);
        var moved = docked.MoveTo(Secondary, bubble, 12, beyond, "left");
        Assert.IsFalse(moved.AtEdge);
        Assert.AreEqual(beyond, moved.Place(Secondary, bubble, 12));
        Assert.IsFalse(Dockable.MoveTo(Secondary, new(192, 40), 8, near, "left").AtEdge);
    }

    [TestMethod]
    public void DragAcrossMonitorsPreservesCornerWhenDpiOrWorkAreaChanges()
    {
        var primary = new Rectangle(0, 40, 2560, 1400);
        var original = Dockable.MoveTo(primary, new(192, 40), 8, new(2, 45), "main");
        var moved = original.MoveTo(Secondary, new(288, 60), 12, new(-296, 730), "left");
        Assert.AreEqual("left", moved.Monitor);
        Assert.AreEqual(new Point(-288, 740), moved.Place(Secondary, new(288, 60), 12));
        // The saved monitor can be unplugged. Use the available work area and the new DPI.
        Assert.AreEqual(new Point(2212, 1328), moved.Place(primary, new(348, 112), 8));
        Assert.AreEqual(new Point(0, 40), original.Place(primary, new(192, 40), 8));
    }

    [TestMethod]
    public void IndicatorStaysInsideRestoredIslandOnAllSidesIncludingCorners()
    {
        foreach (int x in new[] { 0, 4200, 10000 })
        foreach (int y in new[] { 0, 6500, 10000 })
        {
            var settings = Dockable with { Horizontal = x, Vertical = y };
            if (x == 4200 && y == 6500) continue;
            var bubble = new Size(198, 48);
            var tab = new Size(39, 39);
            var restored = new Rectangle(settings.Place(Secondary, bubble, 12), bubble);
            var indicator = new Rectangle(settings.TabPosition(Secondary, bubble, tab), tab);
            Assert.IsTrue(Secondary.Contains(indicator));
            Assert.IsTrue(restored.Contains(indicator));
            Assert.IsTrue(indicator.Top == Secondary.Top || indicator.Bottom == Secondary.Bottom ||
                indicator.Left == Secondary.Left || indicator.Right == Secondary.Right);
        }
    }

    [TestMethod]
    public void WarningEditingHoverAndVisibleContentKeepControlsAccessible()
    {
        static bool Eligible(IslandSettings settings, bool recording = true, bool warning = false,
            bool editing = false, bool hover = false, bool text = false) =>
            RecordingIsland.CanAutoHide(settings, recording, warning, editing, hover, text);

        Assert.IsTrue(Eligible(Dockable));
        Assert.IsFalse(Eligible(Dockable with { SnapToEdge = false }));
        Assert.IsFalse(Eligible(Dockable with { HideAtEdge = false }));
        Assert.IsFalse(Eligible(Dockable with { Vertical = 2000 }));
        Assert.IsFalse(Eligible(Dockable, recording: false));
        Assert.IsFalse(Eligible(Dockable, warning: true));
        Assert.IsFalse(Eligible(Dockable, editing: true));
        Assert.IsFalse(Eligible(Dockable, hover: true));
        Assert.IsFalse(Eligible(Dockable, text: true));
    }

    [TestMethod]
    public void SavedEdgePreferencesRoundTripAndLegacySettingsStayFreeFloating()
    {
        var path = Path.GetTempFileName();
        try
        {
            var settings = Dockable with { Horizontal = 10000, Vertical = 4700, Monitor = "left" };
            new AppSettings { Island = settings }.Save(path);
            Assert.AreEqual(settings, AppSettings.Load(path, out _).Island);
            File.WriteAllText(path, """{"Island":{"Horizontal":0,"Vertical":4700}}""");
            var legacy = AppSettings.Load(path, out _).Island;
            Assert.AreEqual(new Point(8, 452), legacy.Place(new(0, 0, 1920, 1000), new(192, 40), 8));
            Assert.IsFalse(legacy.HideAtEdge);
        }
        finally { File.Delete(path); }
    }
}
