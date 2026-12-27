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

    /// The app and the command line change some files both. Whoever reads one to write it again holds this meanwhile, and nobody else can.
    /// <exception cref="IOException">Somebody else has it and does not let go of it.</exception>
    IDisposable Alone();
}

/// Files of the user below `%LOCALAPPDATA%\PassTunnel`, where other users of the PC cannot read. What is secret is encrypted before it
/// gets here.
/// <param name="patience">How long `Alone` waits. Null: as in the app.</param>
public sealed class DiskFiles(string root, TimeSpan? patience = null) : IFiles
{
    private const string Unfinished = ".tmp", LockName = "changing";
    private static readonly TimeSpan Usual = TimeSpan.FromSeconds(5), Brief = TimeSpan.FromMilliseconds(100), Remembered = TimeSpan.FromSeconds(30);

    /// When somebody was last found who does not let go of the files.
    private long? refused;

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
        try
        {
            return Patiently(() =>
            {
                // The app and the command line use the same files. Whoever reads must not keep the other from replacing one.
                using var file = new FileStream(Full(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var content = new byte[file.Length];
                file.ReadExactly(content);
                return content;
            });
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// Windows refuses a file for the moment in which somebody else reads or replaces it.
    private static T Patiently<T>(Func<T> action)
    {
        for (var tries = 1; ; tries++)
        {
            try { return action(); }
            catch (Exception e) when (e is (IOException or UnauthorizedAccessException) and not (FileNotFoundException or DirectoryNotFoundException) && tries < 10)
            {
                Thread.Sleep(20);
            }
        }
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
            Patiently(() => { File.Move(unfinished, path, overwrite: true); return true; });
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

    /// Of this folder, so that another user can neither take it nor see it. Windows lets go of it when a process ends.
    ///
    /// One connect takes them many times. When another program hangs with them, only the first of these waits as long as it may, and not each: nothing else goes
    /// on meanwhile, not even Ctrl-C.
    public IDisposable Alone()
    {
        Directory.CreateDirectory(root);
        var start = Environment.TickCount64;
        var limit = (refused is { } last && start - last < Remembered.TotalMilliseconds ? Brief : patience ?? Usual).TotalMilliseconds;
        for (; ; Thread.Sleep(10))
        {
            try
            {
                var file = new FileStream(Full(LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                refused = null;
                return file;
            }
            catch (IOException) when (Environment.TickCount64 - start < limit) { }
            catch (IOException)
            {
                refused = Environment.TickCount64;
                throw;
            }
        }
    }

    private string Full(string name) => Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
}
