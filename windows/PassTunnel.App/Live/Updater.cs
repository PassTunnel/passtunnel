using System.Globalization;
using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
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

    /// <param name="text">`1.9.0 2026-12-23T10:00:00Z`</param>
    public static LastUpdate? ReadDone(string? text) => text?.Split(' ') is [var version, var at] ? Read($"{version} 0 {at}") : null;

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

/// Who has started the installer.
public enum Started
{
    /// Nobody: the user has said no.
    No,

    /// It closes the app and shows a window.
    ByAdministrator,

    /// It shows nothing. When it has unpacked and looked at everything, it waits a minute for the app to end by itself.
    ByService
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

    /// Whether the app is open in the Windows session of somebody else. A silent update does not close it.
    bool IsOpenElsewhere { get; }

    /// Whether the setup of a silent update has nothing left to do before the app ends. Until then it can still give up, and nobody has to miss the app.
    bool WaitsForApp { get; }

    /// The version before, if the installation of this one was cut off, for example by a loss of power. Null otherwise.
    ReleaseVersion? Unfinished { get; }

    /// The last update that worked, and when.
    LastUpdate? Updated { get; }

    /// Hands the update to the service, which starts it without a question. It ends no connection and no app.
    /// <param name="installer">Read only when the service wants it.</param>
    /// <returns>One of `UpdateCodes`, or why this user may not ask.</returns>
    /// <exception cref="ServiceFailure">There is no reply.</exception>
    Task<Reply> Hand(byte[] statement, bool inBackground, Stream installer);

    /// Asks for administrator rights and has the files in the folder checked again and started. Returns when the installer runs. Not on the
    /// caller's thread, because the user takes a while to answer.
    /// <param name="chosen">What the user has seen. Another version is not installed.</param>
    /// <param name="endsConnection">Otherwise the installer stops when there is a connection.</param>
    /// <returns>Why it was not started, or null.</returns>
    Task<UpdateProblem?> Start(UpdateStatement chosen, bool endsConnection);
    LastUpdate? Last { get; }
}

/// Where the download goes. Everything of this user can change it, so what lies there is checked again by the service, or by PassTunnel.Setup after Windows' question.
public interface IUpdateFolder
{
    /// Keeps others of this user from it until it is closed.
    /// <returns>Null when another one updates already.</returns>
    /// <exception cref="IOException">There is no room, or no right to write.</exception>
    IDisposable? Open();
    Stream Create(string name);

    /// Null when it is not there.
    Stream? Read(string name);

    /// By whoever has opened it.
    void Empty();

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
        return held;
    }

    /// The statement first: where it is, the installer is whole.
    public void Empty()
    {
        foreach (var name in new[] { Statement, Installer }) File.Delete(Path.Combine(folder, name));
    }

    public Stream? Read(string name)
    {
        try { return new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public Stream Create(string name) => new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write, FileShare.None);

    public void Clear()
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            using (var held = Open())
            {
                if (held == null) return;
                Empty();
            }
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

    public void Clear() => folder.Clear();

    /// Newer than this version. After an installation that was cut off also this one, which finishes it.
    public bool IsNews(ReleaseVersion version) => version > own || version == own && installer.Unfinished is { } before && before < own;

    /// An update that was downloaded before and is still one. Its installer is only looked at when it is used.
    public UpdateStatement? Kept => key != null && ReadStatement() is { } text && UpdateStatement.Read(text, key) is { } about && IsNews(about.Version) ? about : null;

    private byte[]? ReadStatement()
    {
        using var file = folder.Read(UpdateFolder.Statement);
        if (file == null || file.Length > UpdateStatement.MaxBytes) return null;
        var text = new byte[file.Length];
        file.ReadExactly(text);
        return text;
    }

    /// Whether the downloaded installer is still the signed one. Not on this thread: it has 60 MB.
    private Task<bool> IsWhole(UpdateStatement about) => Task.Run(() =>
    {
        using var file = folder.Read(UpdateFolder.Installer);
        return file?.Length == about.Size && about.IsHash(SHA256.HashData(file));
    });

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
            return found != null && IsNews(found.Version) ? found : null;
        }
        return null;
    }

    /// <returns>Without the statement when this copy could not install the release with it, for example because the key has changed. Then only its page is offered.</returns>
    public async Task<Release> Prove(Release release, CancellationToken cancel)
    {
        if (key == null || release.Statement == null) return release;
        using var text = new MemoryStream();
        // Without an answer now, the click asks again.
        if (!await releases.Download(release.Statement.Value, UpdateStatement.MaxBytes, text, _ => { }, cancel)) return release;
        return UpdateStatement.Read(text.ToArray(), key)?.Version == release.Version ? release with { Proof = text.ToArray() } : release with { Statement = null };
    }

    /// Downloads the update, if it is not there yet, checks it and has it started.
    /// <param name="progress">From 0 to 1, on any thread.</param>
    /// <param name="mayStart">Asked when everything is there. `No` ends it without a problem.</param>
    /// <param name="isAgreed">After `YesAndDisconnect`: whether what is connected now is still what the user has agreed to end.</param>
    /// <param name="disconnect">Ends those that the user has agreed to end, and no other. Only when the service wants nothing else. Returns whether it has.</param>
    /// <param name="asks">The service does not do it, so Windows asks for an administrator now.</param>
    /// <exception cref="UpdateFailed">Nothing was started.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    public async Task<Started> Install(Release release, Action<double> progress, Func<Task<Consent>> mayStart, Func<Task<bool>> isAgreed, Func<Task<bool>> disconnect, Action asks, CancellationToken cancel)
    {
        if (!CanInstall || release.Statement == null) throw new UpdateFailed(UpdateProblem.NotFromHere);
        if (!installer.HasDesktop) throw new UpdateFailed(UpdateProblem.NoDesktop);
        // What was there before this stays for `SilentUpdate`.
        var wasKept = false;
        try
        {
            using var held = folder.Open() ?? throw new UpdateFailed(UpdateProblem.Busy);
            if (installer.Last is { ExitCode: null }) throw new UpdateFailed(UpdateProblem.Busy);
            var statement = Kept is { } kept && kept.Version == release.Version && await IsWhole(kept) ? kept : null;
            wasKept = statement != null;
            statement ??= await Load(release, progress, cancel);
            var consent = await mayStart();
            cancel.ThrowIfCancellationRequested();
            return consent == Consent.No ? Started.No : await Start(statement, consent == Consent.YesAndDisconnect, isAgreed, disconnect, asks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Explain(e); }
        // By now the service or the setup has its own copy.
        finally { if (!wasKept) folder.Clear(); }
    }

    private static UpdateFailed Explain(Exception e) => new(NoRoom.Contains(e.HResult) ? UpdateProblem.NoRoom : UpdateProblem.Failed);

    /// The service first, because then Windows asks nobody.
    private async Task<Started> Start(UpdateStatement about, bool endsConnection, Func<Task<bool>> isAgreed, Func<Task<bool>> disconnect, Action asks)
    {
        var reply = await Hand(about, inBackground: false);
        if (reply?.Code == ConnectCodes.AlreadyConnected && endsConnection && await disconnect())
        {
            // The yes is used up.
            endsConnection = false;
            reply = await Hand(about, inBackground: false);
        }
        endsConnection = endsConnection && await isAgreed();
        switch (reply?.Code)
        {
            // Of somebody whom nobody has asked. The setup would refuse it too, after a question of Windows.
            case ConnectCodes.AlreadyConnected or ConnectCodes.InUse when !endsConnection: throw new UpdateFailed(UpdateProblem.Failed);
            case UpdateCodes.Started: return Started.ByService;
            case UpdateCodes.NotGenuine or UpdateCodes.NotNewer: throw new UpdateFailed(UpdateProblem.NotGenuine);
            case UpdateCodes.InProgress or UpdateCodes.Updating: throw new UpdateFailed(UpdateProblem.Busy);
        }
        asks();
        return await installer.Start(about, endsConnection) is { } problem ? throw new UpdateFailed(problem) : Started.ByAdministrator;
    }

    /// <returns>Null when there is no reply.</returns>
    private async Task<Reply?> Hand(UpdateStatement about, bool inBackground)
    {
        if (ReadStatement() is not { } text) return null;
        // Another one can have taken its place since it was checked, also a genuine one.
        if (UpdateStatement.Read(text, key!) != about) return new(UpdateCodes.NotGenuine);
        await using var file = folder.Read(UpdateFolder.Installer);
        if (file == null) return null;
        try { return await installer.Hand(text, inBackground, file); }
        // The installer can have ended the service before it said so.
        catch (ServiceFailure) { return installer.Last is { ExitCode: null } running && running.Version == about.Version ? new(UpdateCodes.Started) : null; }
    }

    /// For a silent update: downloads it and keeps it. Without the statement, which was read before.
    /// <exception cref="UpdateFailed">Nothing is there.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    public async Task<UpdateStatement> Fetch(Release release, CancellationToken cancel)
    {
        var isDone = false;
        try
        {
            using var held = folder.Open() ?? throw new UpdateFailed(UpdateProblem.Busy);
            var statement = await Load(release, _ => { }, cancel);
            isDone = true;
            return statement;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Explain(e); }
        finally { if (!isDone) folder.Clear(); }
    }

    /// Has the service install what `Fetch` has kept. Asks nobody, whatever happens.
    /// <param name="mayStart">Asked last.</param>
    /// <returns>The reply of the service, or what it would say. Null when there is none.</returns>
    public async Task<Reply?> InstallKept(UpdateStatement about, Func<bool> mayStart)
    {
        try
        {
            using var held = folder.Open();
            if (held == null || installer.Last is { ExitCode: null }) return new(UpdateCodes.InProgress);
            // Also when only the statement is gone or another one: then it is downloaded anew.
            if (Kept != about || !await IsWhole(about)) return new(UpdateCodes.NotGenuine);
            return mayStart() ? await Hand(about, inBackground: true) : new(UpdateCodes.Later);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task<UpdateStatement> Load(Release release, Action<double> progress, CancellationToken cancel)
    {
        folder.Empty();
        using var text = new MemoryStream();
        if (release.Proof is { } proof) text.Write(proof);
        else if (!await releases.Download(release.Statement!.Value, UpdateStatement.MaxBytes, text, _ => { }, cancel)) throw new UpdateFailed(UpdateProblem.NoAnswer);
        // It must be about the version that was found: an older one with its own true signature is no update.
        if (UpdateStatement.Read(text.ToArray(), key!) is not { } statement || statement.Version != release.Version || !IsNews(statement.Version))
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
