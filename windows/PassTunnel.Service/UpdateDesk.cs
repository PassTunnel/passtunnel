using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Win32;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.Service;

/// Takes an installer from a member and has PassTunnel.Setup install it, so that Windows asks nobody for an administrator
/// (docs/WINDOWS_PRIVILEGED_SERVICE.md, "Updates"). The bytes come through the pipe: no file of a user is opened, and no path is taken from anybody.
/// <param name="key">The public key for updates, or null: then there are none.</param>
/// <param name="folder">Where only administrators can write.</param>
/// <param name="isNewer">Whether a version may take the place of the installed one.</param>
/// <param name="lastFailure">When the last update failed, or null when it did not.</param>
/// <param name="setup">Runs PassTunnel.Setup with these words until it ends. Null: it does not end.</param>
internal sealed class UpdateDesk(string? key, SessionManager sessions, string folder, Func<ReleaseVersion, bool> isNewer, Func<DateTimeOffset?> lastFailure,
    Func<string, Task<int?>> setup, TimeProvider time)
{
    /// The setup looks for these.
    public const string Installer = "installer.exe", Statement = "statement";
    internal const int EachHour = 5;
    private static readonly TimeSpan ForReply = TimeSpan.FromSeconds(5), Hour = TimeSpan.FromHours(1);

    /// Without a byte, and in all.
    internal TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan Longest { get; init; } = TimeSpan.FromMinutes(2);

    /// One for the whole computer: it is 60 MB on the disk.
    private int isBusy;

    /// When each user has sent an installer in the last hour.
    private readonly Dictionary<string, List<long>> sent = [];

    /// Refuses before the first byte of the installer whatever can be refused by then.
    public async Task<Reply> Handle(Caller caller, Request request, Stream pipe, CancellationToken stop)
    {
        if (request is not { Statement: { } text, Config: null, Username: null, Secret: null, OneTime: null, ProfileId: null, SessionId: null, All: null }) return new("bad_request");
        if (key == null || UpdateStatement.Read(text, key) is not { } about) return new(UpdateCodes.NotGenuine);
        if (!isNewer(about.Version)) return new(UpdateCodes.NotNewer);
        // Before the connection: whoever ends one for the update would have done so for nothing.
        if (IsSoonAfterFailure || !HasTurn(caller.User)) return new(UpdateCodes.Later);
        if (sessions.ObstacleToUpdate(caller.User) is { } obstacle) return obstacle;
        if (Interlocked.CompareExchange(ref isBusy, 1, 0) != 0) return new(UpdateCodes.InProgress);
        try
        {
            // Both can have changed since.
            if (IsSoonAfterFailure || !HasTurn(caller.User, takes: true)) return new(UpdateCodes.Later);
            Log.Write($"update to {about.Version} for {caller.User}");
            MakeFolder();
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                limit.CancelAfter(ForReply);
                await Frame.Write(pipe, new Reply(UpdateCodes.SendInstaller), limit.Token);
            }
            if (!await Receive(about, pipe, stop)) return new(UpdateCodes.NotGenuine);
            Written(() => { File.WriteAllBytes(Path.Combine(folder, Statement), text); return true; });
            // Session and user are of the client's token, so none of these words comes from outside.
            var reply = Explain(await setup($"update {about.Version} {about.Sha256} --for {caller.WindowsSession} {caller.User}{(request.Background == true ? " --background" : "")}"));
            Log.Write($"update to {about.Version}: {reply.Code} {reply.Detail}");
            return reply;
        }
        finally
        {
            Clear();
            Volatile.Write(ref isBusy, 0);
        }
    }

    /// Of the setup's exit codes (docs/WINDOWS_INSTALLER.md). It has a copy of its own when it ends with 0.
    private static Reply Explain(int? code) => code switch
    {
        0 => new(UpdateCodes.Started),
        20 => new(UpdateCodes.NotNewer),
        23 => new(UpdateCodes.NotGenuine),
        25 => new(UpdateCodes.InProgress),
        28 => new(UpdateCodes.AppOpen),
        _ => new(UpdateCodes.Failed, code?.ToString(CultureInfo.InvariantCulture) ?? "the setup does not end")
    };

    /// The clock can have been set back.
    private bool IsSoonAfterFailure => lastFailure() is { } failed && (time.GetUtcNow() - failed).Duration() < Hour;

    private bool HasTurn(string user, bool takes = false)
    {
        lock (sent)
        {
            var turns = sent.TryGetValue(user, out var known) ? known : sent[user] = [];
            turns.RemoveAll(turn => time.GetElapsedTime(turn) >= Hour);
            if (turns.Count >= EachHour) return false;
            if (takes) turns.Add(time.GetTimestamp());
            return true;
        }
    }

    /// Never more than was signed.
    /// <returns>Whether it is the installer that was signed.</returns>
    /// <exception cref="OperationCanceledException">The client is too slow, or the service stops.</exception>
    private async Task<bool> Receive(UpdateStatement about, Stream pipe, CancellationToken stop)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var longest = CancellationTokenSource.CreateLinkedTokenSource(stop);
        longest.CancelAfter(Longest);
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(longest.Token);
        using (var file = Written(() => new FileStream(Path.Combine(folder, Installer), FileMode.CreateNew, FileAccess.Write, FileShare.None, 0)))
        {
            var buffer = new byte[128 * 1024];
            for (var left = about.Size; left > 0;)
            {
                silence.CancelAfter(Silence);
                var read = await pipe.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), silence.Token);
                if (read == 0) throw new EndOfStreamException();
                hash.AppendData(buffer, 0, read);
                Written(() => { file.Write(buffer, 0, read); return true; });
                left -= read;
            }
        }
        return about.IsHash(hash.GetHashAndReset());
    }

    /// Tells a full disk from a client that has left, who gets no reply.
    private static T Written<T>(Func<T> write)
    {
        try { return write(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RefusedException(UpdateCodes.Failed, e.Message); }
    }

    private void MakeFolder()
    {
        Clear();
        // Its rights come from the folder it is in.
        Written(() => Directory.CreateDirectory(folder));
    }

    /// Also at the start, because a service that crashed or a computer that lost power has not done it.
    public void Clear()
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"files of an update: {e.Message}"); }
    }

    public static UpdateDesk OfThisComputer(SessionManager sessions, StateDirectory state) =>
        new(UpdateKey.Built, sessions, state.UpdatePath, IsNewer, () => FailureIn(Value(UpdateResult.Last) as string), RunSetup, TimeProvider.System);

    private static object? Value(string name)
    {
        using var values = Registry.LocalMachine.OpenSubKey(InstalledVersion.Key);
        return values?.GetValue(name);
    }

    /// After a power cut it is not: then nobody would have to wait.
    public static bool IsBeingInstalled => InstalledVersion.IsAtWork(Value, AppContext.BaseDirectory);

    private static bool IsNewer(ReleaseVersion version) => InstalledVersion.Read(Value).GivesWayTo(version, InstalledVersion.Of(typeof(UpdateDesk).Assembly));

    /// Not one that only came at a bad moment, nor one that is at work: the setup notices that.
    internal static DateTimeOffset? FailureIn(string? last) =>
        last?.Split(' ') is [_, var result, var at] && int.TryParse(result, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code != 0 && !UpdateResult.IsOnlyLater(code)
        && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// An ordinary child and in no job: it outlives the service, which it has replaced.
    private static async Task<int?> RunSetup(string words)
    {
        var program = new FileInfo(Path.Combine(AppContext.BaseDirectory, "PassTunnel.Setup.exe"));
        TrustedPath.Check(program);
        using var process = Process.Start(new ProcessStartInfo(program.FullName, words) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory })!;
        // It waits for its copy, which has 4 minutes.
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { return null; }
        return process.ExitCode;
    }
}
