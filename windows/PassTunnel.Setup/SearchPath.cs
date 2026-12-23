using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace PassTunnel.Setup;

/// The PATH of the computer as it is in the registry, with its variables. What others have in it is never changed, not even an empty entry.
/// <param name="Text">Null when there is none.</param>
internal sealed record SearchPath(string? Text, RegistryValueKind Kind)
{
    /// The longest that the command line of Windows can work with.
    public const int Longest = 8191;

    public bool Contains(string folder) => Text?.Split(';').Any(entry => IsSame(entry, folder)) == true;

    /// False too when it is no text: then somebody has done something to it that this program does not understand.
    public bool HasRoomFor(string folder) =>
        Kind is RegistryValueKind.String or RegistryValueKind.ExpandString && (Text?.Length ?? 0) + 1 + folder.Length <= Longest;

    /// However it was written.
    private static bool IsSame(string entry, string folder) => Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'))
        .Replace('/', '\\').TrimEnd('\\').Equals(folder, StringComparison.OrdinalIgnoreCase);

    public SearchPath Add(string folder) => this with { Text = string.IsNullOrEmpty(Text) ? folder : Text + ";" + folder };

    /// <param name="wasMissing">There was no PATH before.</param>
    public SearchPath Remove(string folder, bool wasMissing)
    {
        if (Text == null) return this;
        var entries = Text.Split(';').ToList();
        var index = entries.LastIndexOf(folder);
        // A program that edits the PATH may have written it in its own way.
        if (index < 0) index = entries.FindLastIndex(entry => IsSame(entry, folder));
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
            return new(kind is RegistryValueKind.String or RegistryValueKind.ExpandString ? (string)raw : null, kind);
        }
        set
        {
            using var key = Registry.LocalMachine.OpenSubKey(EnvironmentKey, writable: true) ?? throw new IOException("Cannot change the machine environment.");
            if (value.Text == null) key.DeleteValue("Path", throwOnMissingValue: false);
            else key.SetValue("Path", value.Text, value.Kind);
            key.Flush();
            // So that Explorer gives it to the terminals that it starts from now on.
            const uint settingChange = 0x1a, abortIfHung = 2;
            _ = SendMessageTimeoutW(0xffff, settingChange, 0, "Environment", abortIfHung, 2000, out _);
        }
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint parameter, string section, uint flags, uint timeout, out nuint result);
}
