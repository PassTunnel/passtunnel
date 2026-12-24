using System.Globalization;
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
public sealed record LastUpdate(ReleaseVersion Version, int? ExitCode, DateTimeOffset At)
{
    /// <param name="read">`1.9.0 0 2026-12-23T10:00:00Z`, with `-` in the middle while it works.</param>
    /// <param name="runs">Whether PassTunnel.Setup or the installer is still at it. Otherwise it was ended in the middle.</param>
    public static LastUpdate? Read(Func<string?> read, Func<bool> runs)
    {
        var last = Read(read());
        if (last is not { ExitCode: null } || runs()) return last;
        // It can have written its end and gone since the first look.
        last = Read(read());
        return last is { ExitCode: null } ? last with { ExitCode = 1 } : last;
    }

    private static LastUpdate? Read(string? text)
    {
        if (text?.Split(' ') is not [var name, var result, var at] || ReleaseVersion.Parse(name) is not { } version
            || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return null;
        return new(version, int.TryParse(result, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null, time);
    }
}

/// What the user has agreed to when everything is there.
public enum Consent
{
    No,

    /// But if there is a connection after all, nothing happens.
    Yes,
    YesAndDisconnect
}

/// What only Windows can do about an update.
public interface IUpdateInstaller
{
    /// Whether this is the installed app. Only that one is replaced by an installer.
    bool IsInstalled { get; }

    /// Whether Windows can ask this person for administrator rights here.
    bool HasDesktop { get; }

    /// Whether anybody on this PC has a connection, or is just making one. Not who.
    bool HasConnection { get; }

    /// Asks for administrator rights and has the files in the folder checked again and started. Returns when the installer runs. Not on the
    /// caller's thread, because the user takes a while to answer.
    /// <param name="chosen">What the user has seen. Another version is not installed.</param>
    /// <param name="endsConnection">Otherwise the installer stops when there is a connection.</param>
    /// <returns>Why it was not started, or null.</returns>
    Task<UpdateProblem?> Start(UpdateStatement chosen, bool endsConnection);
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

    /// Looks no further than this, so that no answer keeps it busy. All releases of years.
    private const int Pages = 5;

    /// <param name="proves">Whether to read what the newest release has signed too, also when that is the installed one. GitHub counts these downloads,
    /// so their number says how many copies look for updates, as that of the Mac's signed feed does.</param>
    /// <returns>Null when there is nothing newer.</returns>
    /// <exception cref="UpdateFailed">There is no answer, or none that makes sense.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    public async Task<Release?> Look(bool withBetas, CancellationToken cancel, bool proves = false)
    {
        for (var page = 1; page <= Pages; page++)
        {
            if (await releases.List(page, cancel) is not { } answer || !Release.TryRead(answer, withBetas, out var found, out var count)) throw new UpdateFailed(UpdateProblem.NoAnswer);
            // The first page is enough, unless it has only releases for others: the later ones are older.
            if (found == null && count == IReleases.PerPage) continue;
            if (proves && found != null) found = await Prove(found, cancel);
            return found?.Version > own ? found : null;
        }
        return null;
    }

    /// <returns>Without the statement when this copy could not install the release with it, for example because the key has changed. Then only its page is offered.</returns>
    private async Task<Release> Prove(Release release, CancellationToken cancel)
    {
        if (key == null || release.Statement == null) return release;
        using var text = new MemoryStream();
        // Without an answer now, the click asks again.
        if (!await releases.Download(release.Statement.Value, UpdateStatement.MaxBytes, text, _ => { }, cancel)) return release;
        return UpdateStatement.Read(text.ToArray(), key)?.Version == release.Version ? release : release with { Statement = null };
    }

    /// Downloads the update, checks it and has it started.
    /// <param name="progress">From 0 to 1, on any thread.</param>
    /// <param name="mayStart">Asked when everything is there. `No` ends it without a problem.</param>
    /// <returns>Whether the installer has started.</returns>
    /// <exception cref="UpdateFailed">Nothing was started.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    public async Task<bool> Install(Release release, Action<double> progress, Func<Task<Consent>> mayStart, CancellationToken cancel)
    {
        if (!CanInstall || release.Statement == null) throw new UpdateFailed(UpdateProblem.NotFromHere);
        if (!installer.HasDesktop) throw new UpdateFailed(UpdateProblem.NoDesktop);
        try
        {
            using var held = folder.Open() ?? throw new UpdateFailed(UpdateProblem.Busy);
            if (installer.Last is { ExitCode: null }) throw new UpdateFailed(UpdateProblem.Busy);
            var statement = await Fetch(release, progress, cancel);
            var consent = await mayStart();
            cancel.ThrowIfCancellationRequested();
            if (consent == Consent.No) return false;
            if (await installer.Start(statement, consent == Consent.YesAndDisconnect) is { } problem) throw new UpdateFailed(problem);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateFailed(NoRoom.Contains(e.HResult) ? UpdateProblem.NoRoom : UpdateProblem.Failed);
        }
        // Not when it was started: the setup has its own copy, but may only just be done with these.
        finally { folder.Clear(); }
    }

    private async Task<UpdateStatement> Fetch(Release release, Action<double> progress, CancellationToken cancel)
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
        return statement;
    }
}
