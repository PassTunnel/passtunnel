using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.Shared;

namespace PassTunnel.App.Live;

/// Ends an update. The installed version is as it was.
public sealed class UpdateFailed(UpdateProblem problem) : Exception(problem.ToString())
{
    public UpdateProblem Problem => problem;
}

/// How the last installer ended that this app or `passtunnel update` has started. Written by PassTunnel.Setup.
/// <param name="ExitCode">Null while it works.</param>
public sealed record LastUpdate(ReleaseVersion Version, int? ExitCode, DateTimeOffset At);

/// What only Windows can do about an update.
public interface IUpdateInstaller
{
    /// Whether this is the installed app. Only that one is replaced by an installer.
    bool IsInstalled { get; }

    /// Whether Windows can ask this person for administrator rights here.
    bool HasDesktop { get; }

    /// Asks for administrator rights and has the files in the folder checked again and started. Returns when the installer has started. Not on the
    /// caller's thread, because the user takes a while to answer.
    /// <returns>Why it was not started, or null.</returns>
    Task<UpdateProblem?> Start();
    LastUpdate? Last { get; }
}

/// Where the download goes. Everything of this user can change it, so what lies there is checked again by PassTunnel.Setup, after Windows' question.
public interface IUpdateFolder
{
    /// Keeps others of this user from it until it is closed. What was there is gone.
    /// <returns>Null when another one updates already.</returns>
    /// <exception cref="IOException">There is no room, or no right to write.</exception>
    IDisposable? Open();
    Stream Create(string name);

    /// If nobody uses it.
    void Clear();
}

/// `%LOCALAPPDATA%\PassTunnel\update`
public sealed class UpdateFolder(string root) : IUpdateFolder
{
    /// PassTunnel.Setup looks for these.
    public const string Name = "update", Installer = "installer.exe", Statement = "statement";
    private const string Lock = "lock";

    private readonly string folder = Path.Combine(root, Name);

    public IDisposable? Open()
    {
        Directory.CreateDirectory(folder);
        FileStream held;
        try { held = new FileStream(Path.Combine(folder, Lock), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) when (File.Exists(Path.Combine(folder, Lock))) { return null; }
        try
        {
            foreach (var name in new[] { Statement, Installer }) File.Delete(Path.Combine(folder, name));
            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    public Stream Create(string name) => new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write, FileShare.None);

    public void Clear()
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            using (var held = Open()) { if (held == null) return; }
            Directory.Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* The next start tries again. */ }
    }
}

/// Finds an update, fetches it, checks it and starts it. The button and `passtunnel update` both do it with this and nothing else.
/// <param name="key">The public key, or null: then nothing can be installed from here.</param>
public sealed class Updater(IReleases releases, IUpdateFolder folder, IUpdateInstaller installer, string? key, ReleaseVersion own)
{
    /// ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL and ERROR_DISK_QUOTA_EXCEEDED, as .NET has them.
    private static readonly int[] NoRoom = [unchecked((int)0x80070027), unchecked((int)0x80070070), unchecked((int)0x8007050F)];

    public ReleaseVersion Own => own;
    public bool CanInstall => key != null && installer.IsInstalled;
    public IUpdateInstaller Installer => installer;

    /// Of an app that has ended in the middle.
    public void Clear() => folder.Clear();

    /// <returns>Null when there is nothing newer.</returns>
    /// <exception cref="UpdateFailed">There is no answer, or none that makes sense.</exception>
    public async Task<Release?> Look(bool withBetas)
    {
        if (await releases.List() is not { } answer || !Release.TryRead(answer, withBetas, out var found)) throw new UpdateFailed(UpdateProblem.NoAnswer);
        return found?.Version > own ? found : null;
    }

    /// Downloads the update, checks it and has it started.
    /// <param name="progress">From 0 to 1, on any thread.</param>
    /// <param name="mayStart">Asked when everything is there. False ends it without a problem.</param>
    /// <returns>Whether the installer has started.</returns>
    /// <exception cref="UpdateFailed">Nothing was started.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    public async Task<bool> Install(Release release, Action<double> progress, Func<Task<bool>> mayStart, CancellationToken cancel)
    {
        if (!CanInstall || release.Statement == null) throw new UpdateFailed(UpdateProblem.NotFromHere);
        if (!installer.HasDesktop) throw new UpdateFailed(UpdateProblem.NoDesktop);
        try
        {
            using var held = folder.Open() ?? throw new UpdateFailed(UpdateProblem.Busy);
            if (installer.Last is { ExitCode: null }) throw new UpdateFailed(UpdateProblem.Busy);
            await Fetch(release, progress, cancel);
            if (!await mayStart()) return false;
            cancel.ThrowIfCancellationRequested();
            if (await installer.Start() is { } problem) throw new UpdateFailed(problem);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateFailed(NoRoom.Contains(e.HResult) ? UpdateProblem.NoRoom : UpdateProblem.Failed);
        }
        // Not when it was started: the setup has its own copy, but may only just be done with these.
        finally { folder.Clear(); }
    }

    private async Task Fetch(Release release, Action<double> progress, CancellationToken cancel)
    {
        using var text = new MemoryStream();
        if (!await releases.Download(release.Statement!.Value, UpdateStatement.MaxBytes, text, _ => { }, cancel)) throw new UpdateFailed(UpdateProblem.NoAnswer);
        // It must be about the version that was found: an older one with its own true signature is no update.
        if (UpdateStatement.Read(text.ToArray(), key!) is not { } statement || statement.Version != release.Version || !(statement.Version > own))
            throw new UpdateFailed(UpdateProblem.NotGenuine);

        using var hash = SHA256.Create();
        long got = 0;
        await using (var file = folder.Create(UpdateFolder.Installer))
        // Passes everything on to the file.
        await using (var both = new CryptoStream(file, hash, CryptoStreamMode.Write))
        {
            var isWhole = await releases.Download(release.Installer, statement.Size, both, bytes => progress(Math.Min(1, (double)(got = bytes) / statement.Size)), cancel);
            if (got > statement.Size) throw new UpdateFailed(UpdateProblem.NotGenuine);
            if (!isWhole || got < statement.Size) throw new UpdateFailed(UpdateProblem.NoAnswer);
            await both.FlushFinalBlockAsync(cancel);
        }
        if (!statement.IsHash(hash.Hash!)) throw new UpdateFailed(UpdateProblem.NotGenuine);
        await using var beside = folder.Create(UpdateFolder.Statement);
        await beside.WriteAsync(text.ToArray(), cancel);
    }
}
