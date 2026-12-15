using CallJot.Settings;
namespace CallJot.Tests;

[TestClass]
public class PathMigrationTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ExistingFilesAndCustomSettingsSurviveMigration(bool conflict)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string documents = Path.Combine(dir.FullName, "Documents");
            string old = Path.Combine(dir.FullName, "WeChatCallRecorder");
            string oldFolder = Path.Combine(documents, "WeChatCallRecorder", "Recordings");
            string folder = Path.Combine(documents, "CallJot", "Recordings");
            Directory.CreateDirectory(oldFolder);
            File.WriteAllText(Path.Combine(oldFolder, "meeting.wav"), "old");
            new AppSettings { OutputDirectory = oldFolder, AutoRecordEnabled = false }.Save(Path.Combine(old, "settings.json"));
            if (conflict)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "meeting.wav"), "new");
            }
            UserPaths.Migrate(dir.FullName, documents);
            UserPaths.Migrate(dir.FullName, documents);
            var settings = AppSettings.Load(Path.Combine(dir.FullName, "CallJot", "settings.json"), out _);
            Assert.IsFalse(settings.AutoRecordEnabled);
            Assert.AreEqual(conflict ? oldFolder : folder, settings.OutputDirectory);
            Assert.AreEqual("old", File.ReadAllText(Path.Combine(settings.OutputDirectory, "meeting.wav")));
            if (conflict) Assert.AreEqual("new", File.ReadAllText(Path.Combine(folder, "meeting.wav")));
        }
        finally { dir.Delete(true); }
    }
}
