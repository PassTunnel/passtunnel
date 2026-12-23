using System.Security.Cryptography;

namespace PassTunnel.Setup;

/// `FILES.sha256`: what the build has put into the folder. One line for each file, as `sha256sum` writes it, with `/` in the paths.
internal static class FileList
{
    public const string Name = "FILES.sha256";

    /// Made by the installer itself, so not in the list.
    public const string Uninstaller = "Uninstall.exe";

    /// The first file that is missing, different or not in the list, or null.
    public static string? Damage(string folder)
    {
        var list = Path.Combine(folder, Name);
        if (!File.Exists(list)) return $"{Name} is missing";
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Name, Uninstaller };
        foreach (var line in File.ReadLines(list))
        {
            if (line == "") continue;
            if (line.Split("  ", 2) is not [{ Length: 64 } hash, { Length: > 0 } name]) return $"{Name} has a line that is wrong";
            expected.Add(name);
            var path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return $"{name} is missing";
            using var file = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(hash, StringComparison.OrdinalIgnoreCase)) return $"{name} is different";
        }
        if (expected.Count == 2) return $"{Name} is empty";
        var extra = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/')).FirstOrDefault(name => !expected.Contains(name));
        return extra == null ? null : $"{extra} does not belong there";
    }
}
