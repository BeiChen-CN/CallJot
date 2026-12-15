namespace CallJot.Settings;

internal static class UserPaths
{
    private const string PreviousName = "WeChatCallRecorder";
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    internal static string Data => Path.Combine(Local, "CallJot");
    internal static string Recordings => Path.Combine(Documents, "CallJot", "Recordings");
    internal static string LegacyRecording(string name) => Path.Combine(Documents, PreviousName, "Recordings", name);

    internal static string? Migrate(string local, string documents)
    {
        var old = Path.Combine(local, PreviousName);
        var next = Path.Combine(local, "CallJot");
        var oldMedia = Path.Combine(documents, PreviousName, "Recordings");
        var nextMedia = Path.Combine(documents, "CallJot", "Recordings");
        if (!Directory.Exists(old) && !Directory.Exists(oldMedia)) return null;
        try
        {
            Directory.CreateDirectory(next);
            var settings = Path.Combine(next, "settings.json");
            CopyOnce(Path.Combine(old, "settings.json"), settings);
            CopyOnce(Path.Combine(old, "weixin.rules.json"), Path.Combine(next, "weixin.rules.json"));
            foreach (var folder in new[] { "Models", "Playback" })
            {
                string source = Path.Combine(old, folder), destination = Path.Combine(next, folder);
                if (Directory.Exists(source) && !Directory.Exists(destination)) Directory.Move(source, destination);
            }
            bool sourceExists = Directory.Exists(oldMedia);
            if (sourceExists && !Directory.Exists(nextMedia))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(nextMedia)!);
                Directory.Move(oldMedia, nextMedia);
                sourceExists = false;
            }
            if (File.Exists(settings) && !sourceExists && Directory.Exists(nextMedia))
            {
                var prefs = AppSettings.Load(settings, out var warning);
                if (warning == null && Path.TrimEndingDirectorySeparator(prefs.OutputDirectory).Equals(oldMedia, StringComparison.OrdinalIgnoreCase))
                    (prefs with { OutputDirectory = nextMedia }).Save(settings);
            }
            return sourceExists ? "新旧录音目录均存在，已分别保留。可在设置中选择目录。" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "旧目录迁移未完成，原文件已保留 · " + ex.Message;
        }
    }

    private static void CopyOnce(string source, string target)
    {
        if (!File.Exists(source) || File.Exists(target)) return;
        var partial = target + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.Copy(source, partial); File.Move(partial, target); }
        finally { File.Delete(partial); }
    }

    internal static string? Migrate() => Migrate(Local, Documents);
}
