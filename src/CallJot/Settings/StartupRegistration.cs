using Microsoft.Win32;

namespace CallJot.Settings;

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WeChatCallRecorder";
    internal const string TrayArgument = "--tray";
    internal static string Command(string executable) => $"\"{executable}\" {TrayArgument}";
    private static string CurrentCommand => Command(Environment.ProcessPath!);

    internal static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return StringComparer.OrdinalIgnoreCase.Equals(key?.GetValue(ValueName) as string, CurrentCommand);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(ValueName, CurrentCommand, RegistryValueKind.String);
            else if (StringComparer.OrdinalIgnoreCase.Equals(key.GetValue(ValueName) as string, CurrentCommand))
                key.DeleteValue(ValueName, false);
        }
    }
}
