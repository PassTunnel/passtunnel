using Microsoft.Win32;

namespace PassTunnel.App.Windows;

/// "Start with Windows": an entry of this user, for which no administrator is needed. It also shows in the Task Manager, where the user can
/// turn it off without the app knowing.
internal static class StartupEntry
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "PassTunnel";

    private static string Command => $"\"{Environment.ProcessPath}\" {Program.InBackground}";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(Name) as string == Command;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            if (value) key.SetValue(Name, Command);
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}
