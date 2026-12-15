using CallJot.Settings;

namespace CallJot.Tests;

[TestClass]
public class BackgroundSettingsTests
{
    [TestMethod]
    public void MissingPhotoRetainsStyleAndLayoutAndRemovalKeepsTheOtherChoices()
    {
        var path = Path.GetTempFileName();
        try
        {
            var style = new AppearanceSettings
            {
                Style = VisualStyle.Aurora, Material = WindowMaterial.SemiTransparent,
                BackgroundPath = Path.Combine(Path.GetTempPath(), $"未挂载的图片 {Guid.NewGuid():N}.JPG"),
                BackgroundOpacity = 73, BackgroundFit = BackgroundFit.Contain
            };
            new AppSettings { Appearance = style }.Save(path);
            var loaded = AppSettings.Load(path, out var warning);
            Assert.IsNull(warning);
            Assert.AreEqual(style, loaded.Appearance);
            var removed = style with { BackgroundPath = null };
            (loaded with { Appearance = removed }).Save(path);
            Assert.AreEqual(removed, AppSettings.Load(path, out warning).Appearance);
            Assert.IsNull(warning);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    [DataRow("{\"BackgroundOpacity\":101}")]
    [DataRow("{\"BackgroundOpacity\":-1}")]
    [DataRow("{\"BackgroundFit\":255}")]
    [DataRow("{\"BackgroundPath\":\"../photo.png\"}")]
    [DataRow("{\"BackgroundPath\":\"https://example.org/photo.jpg\"}")]
    [DataRow("{\"BackgroundPath\":\"//server/share/photo.png\"}")]
    public void InvalidPhotoOptionsDoNotResetRecordingChoices(string options)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""{"AutoRecordEnabled":false,"MicrophoneDeviceId":"selected","Appearance":{{options}} }""");
            var recovered = AppSettings.Load(path, out var warning);
            Assert.IsNotNull(warning);
            Assert.AreEqual(new AppearanceSettings(), recovered.Appearance);
            Assert.IsFalse(recovered.AutoRecordEnabled);
            Assert.AreEqual("selected", recovered.MicrophoneDeviceId);
        }
        finally { File.Delete(path); }
    }
}
