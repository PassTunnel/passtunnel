using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace PassTunnel.Setup;

/// The raw machine value. Do not expand variables, normalize other entries or pass the string through NSIS.
internal sealed record SearchPath(string? Text, RegistryValueKind Kind)
{
    public bool Contains(string folder) => Text?.Split(';').Any(entry =>
        entry.Trim().Trim('"').TrimEnd('\\', '/').Replace('/', '\\').Equals(folder, StringComparison.OrdinalIgnoreCase)) == true;

    public SearchPath Add(string folder) => this with { Text = string.IsNullOrEmpty(Text) ? folder : Text + ";" + folder };

    public SearchPath Remove(string folder, bool wasMissing)
    {
        if (Text == null) return this;
        var entries = Text.Split(';').ToList();
        var index = entries.LastIndexOf(folder);
        if (index < 0) return this;
        entries.RemoveAt(index);
        return this with { Text = wasMissing && entries.Count == 0 ? null : string.Join(';', entries) };
    }
}

internal sealed partial class WindowsMachine
{
    private const string EnvironmentKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    public string CommandFolder => Path.Combine(FolderOf(Place.Installed), "bin");

    public SearchPath MachinePath
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(EnvironmentKey) ?? throw new IOException("Cannot read the machine environment.");
            var raw = key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw == null) return new(null, RegistryValueKind.ExpandString);
            var kind = key.GetValueKind("Path");
            if (raw is not string text || kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
                throw new IOException("Unexpected machine PATH type.");
            return new(text, kind);
        }
        set
        {
            using var key = Registry.LocalMachine.OpenSubKey(EnvironmentKey, writable: true) ?? throw new IOException("Cannot change the machine environment.");
            if (value.Text == null) key.DeleteValue("Path", throwOnMissingValue: false);
            else key.SetValue("Path", value.Text, value.Kind);
            key.Flush();
            // Explorer gives the new environment to terminals it starts from now on.
            const uint settingChange = 0x1a, abortIfHung = 2;
            _ = SendMessageTimeoutW(0xffff, settingChange, 0, "Environment", abortIfHung, 2000, out _);
        }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint parameter, string section, uint flags, uint timeout, out nuint result);
}
