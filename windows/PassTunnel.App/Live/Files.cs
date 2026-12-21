namespace PassTunnel.App.Live;

/// The app's folder. Names are relative and use `/`.
public interface IFiles
{
    /// The files in a folder below, without what a write that broke off has left.
    IReadOnlyList<string> List(string folder);

    /// Null when there is none.
    byte[]? Read(string name);

    /// All of it or nothing: whatever happens, the file has either its old content or the new one.
    void Write(string name, ReadOnlySpan<byte> content);
    void Delete(string name);
}

/// Files of the user below `%LOCALAPPDATA%\PassTunnel`, where other users of the PC cannot read. What is secret is encrypted before it
/// gets here.
public sealed class DiskFiles(string root) : IFiles
{
    private const string Unfinished = ".tmp";

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "PassTunnel");

    public IReadOnlyList<string> List(string folder)
    {
        var directory = new DirectoryInfo(Full(folder));
        if (!directory.Exists) return [];
        return [.. directory.GetFiles().Select(file => file.Name).Where(name => !name.EndsWith(Unfinished)).Order(StringComparer.Ordinal).Select(name => $"{folder}/{name}")];
    }

    public byte[]? Read(string name)
    {
        try { return File.ReadAllBytes(Full(name)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public void Write(string name, ReadOnlySpan<byte> content)
    {
        var path = Full(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var unfinished = path + Unfinished;
        try
        {
            using (var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }
            File.Move(unfinished, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(unfinished); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* The next write replaces it. */ }
            throw;
        }
    }

    public void Delete(string name)
    {
        try { File.Delete(Full(name)); }
        catch (DirectoryNotFoundException) { }
    }

    private string Full(string name) => Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
}
