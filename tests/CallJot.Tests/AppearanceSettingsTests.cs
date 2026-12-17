using CallJot.Settings;

namespace CallJot.Tests;

[TestClass]
public class AppearanceSettingsTests
{
    [TestMethod]
    public void PortableThemeExcludesUserPathsAndRejectsUnknownOrUnsafeFields()
    {
        var style = new AppearanceSettings { BackgroundPath = @"C:\Personal\avatar.png", HighContrast = true, MotionSpeed = 130, MotionIntensity = 50, Style = VisualStyle.Orbit };
        var layout = new WorkspaceSettings { ShowRecent = false, RecentFirst = true };
        var text = WorkspaceTheme.Export(style, layout);
        Assert.DoesNotContain("Personal", text);
        var restored = WorkspaceTheme.Parse(text);
        Assert.AreEqual(style with { BackgroundPath = null }, restored.Appearance);
        Assert.AreEqual(layout, restored.Layout);
        Assert.ThrowsExactly<InvalidDataException>(() => WorkspaceTheme.Parse(text.Replace("130", "500")));
        Assert.ThrowsExactly<InvalidDataException>(() => WorkspaceTheme.Parse(text.Insert(1, "\"AutoTranscribe\": true,")));
        Assert.ThrowsExactly<InvalidDataException>(() => WorkspaceTheme.Parse(text.Insert(text.IndexOf("\"MotionSpeed\"", StringComparison.Ordinal), "\"BackgroundPath\": \"C:/private.png\",")));
    }

    [TestMethod]
    public void PreviousSettingsRetainDeviceAndReminderWhenAppearanceIsAbsentOrUnknown()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"AutoRecordEnabled":false,"MicrophoneDeviceId":"selected"}""");
            var previous = AppSettings.Load(path, out var warning);
            Assert.IsNull(warning);
            Assert.AreEqual(ThemeMode.System, previous.Appearance.Mode);
            Assert.AreEqual(VisualStyle.Classic, previous.Appearance.Style);
            Assert.IsFalse(previous.Appearance.LibraryTiles);
            Assert.AreEqual(SurfaceDensity.Standard, previous.Appearance.Density);
            File.WriteAllText(path, """{"Appearance":{"Material":"Liquid","Mode":"Dark"}}""");
            var existing = AppSettings.Load(path, out warning);
            Assert.IsNull(warning);
            Assert.AreEqual(WindowMaterial.Liquid, existing.Appearance.Material);
            Assert.AreEqual(ThemeMode.Dark, existing.Appearance.Mode);
            File.WriteAllText(path, """{"AutoRecordEnabled":false,"MicrophoneDeviceId":"selected","Appearance":{"Mode":100}}""");
            var recovered = AppSettings.Load(path, out warning);
            Assert.IsNotNull(warning);
            Assert.IsFalse(recovered.AutoRecordEnabled);
            Assert.AreEqual("selected", recovered.MicrophoneDeviceId);
            Assert.AreEqual(previous, recovered);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    [DataRow(0x000000)]
    [DataRow(0xFFFFFF)]
    [DataRow(0xFFCA00)]
    [DataRow(0x3260DC)]
    public void CustomColorSurvivesRestartAndKeepsButtonLabelsReadable(int rgb)
    {
        var path = Path.GetTempFileName();
        try
        {
            var settings = new AppSettings { Appearance = new() { CustomRgb = rgb, UseCustom = true } };
            settings.Save(path);
            Assert.AreEqual(settings, AppSettings.Load(path, out _));
            static double Channel(int value)
            {
                double v = (value & 255) / 255d;
                return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
            }
            static double Luminance(int c) => .2126 * Channel(c >> 16) + .7152 * Channel(c >> 8) + .0722 * Channel(c);
            double light = Luminance(AppearanceSettings.ReadableAccent(rgb, false));
            double dark = Luminance(AppearanceSettings.ReadableAccent(rgb, true));
            Assert.IsGreaterThanOrEqualTo(4.5, 1.05 / (light + .05));
            Assert.IsGreaterThanOrEqualTo(4.5, (dark + .05) / (Luminance(0x12141B) + .05));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void InvalidCustomColorCannotReplaceValidPreferences()
    {
        Assert.IsFalse(new AppearanceSettings { UseCustom = true }.IsValid);
        Assert.IsFalse(new AppearanceSettings { CustomRgb = -1 }.IsValid);
        Assert.IsFalse(new AppearanceSettings { CustomRgb = 0x1000000 }.IsValid);
    }

    [TestMethod]
    public void StyleAndLibraryViewPersistWithoutChangingTheCustomPalette()
    {
        var path = Path.GetTempFileName();
        try
        {
            var appearance = new AppearanceSettings { Material = WindowMaterial.Acrylic, Mode = ThemeMode.Dark, UseCustom = true, CustomRgb = 0x124ACE };
            foreach (var style in Enum.GetValues<VisualStyle>())
            {
                var selected = appearance with { Style = style, LibraryTiles = true };
                new AppSettings { Appearance = selected }.Save(path);
                var saved = AppSettings.Load(path, out var warning);
                Assert.IsNull(warning);
                Assert.AreEqual(selected, saved.Appearance);
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void SavingAppearanceDoesNotResetOtherPreferences()
    {
        var path = Path.GetTempFileName();
        try
        {
            var original = new AppSettings { AutoRecordEnabled = false, MicrophoneDeviceId = "external", Ai = new() { Mode = ModelMode.Chat, Model = "speech" } };
            foreach (var material in Enum.GetValues<WindowMaterial>())
            foreach (var density in Enum.GetValues<SurfaceDensity>())
            {
                var appearance = new AppearanceSettings { Material = material, Density = density, Mode = ThemeMode.Dark, Accent = AccentTone.Violet };
                var settings = original with { Appearance = appearance };
                settings.Save(path);
                var restored = AppSettings.Load(path, out var warning);
                Assert.IsNull(warning);
                Assert.AreEqual(settings, restored);
            }
        }
        finally { File.Delete(path); }
    }
}
