using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App;

/// `passtunnel update [--check] [--yes] [--json]`: the button "Update" for a command line, with the same `Updater`. Names, exit codes, errors and
/// words are the Mac's (docs/CLI-JSON.md), and what it does meanwhile goes to the standard error there too. One thing differs: this program lies in the folder that the installer replaces, so it has to end before the installer
/// is done. It says so with an exit code and a status of its own, and `update --check` tells afterwards how it went.
internal sealed class UpdateCommand(Updater updater, Func<bool> withBetas, IService service, TimeProvider time, TextWriter output, TextWriter errors, Func<string, bool?> ask, Action closeApp)
{
    public const string Usage = "passtunnel update [--check] [-y|--yes] [--json]";

    private const int Ok = 0, Usages = 2, Refused = 4, Available = 8, Failed = 9, IsStarted = 10, Interrupted = 130;
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <param name="withBetas">Asked again before the installer starts: the user can turn them off in the app meanwhile.</param>
    /// <param name="ask">Shows a question and returns the answer, or null when there is nobody to ask.</param>
    /// <param name="closeApp">Tells the app of this user to end, for which the installer of the service waits.</param>
    public static async Task<int> Run(string[] args, Updater updater, Func<bool> withBetas, IService service, TimeProvider time, TextWriter output, TextWriter errors,
        Func<string, bool?> ask, Action closeApp, CancellationToken cancel = default)
    {
        var command = new UpdateCommand(updater, withBetas, service, time, output, errors, ask, closeApp) { isJson = args.Contains("--json") };
        var options = args[1..].Select(option => option == "-y" ? "--yes" : option).ToArray();
        if (options.Distinct().Count() != options.Length || options.Except(["--check", "--yes", "--json"]).Any())
            return command.Error(Usages, "invalid_argument", $"Usage: {Usage}");
        try { return options.Contains("--check") ? await command.Check(cancel) : await command.Update(options.Contains("--yes"), cancel); }
        catch (UpdateFailed e) { return command.Tell(e.Problem); }
        catch (OperationCanceledException) { return command.Error(Interrupted, "cancelled", "Cancelled. Nothing was changed."); }
    }

    private bool isJson;

    private async Task<int> Check(CancellationToken cancel)
    {
        // A failure is over when that version is here after all.
        var last = updater.Installer.Last is { } known && (known.ExitCode is null or 0 || updater.IsNews(known.Version)) ? known : null;
        Release? found;
        try { found = await updater.Look(withBetas(), cancel); }
        catch (UpdateFailed e)
        {
            // Perhaps there is no network because that update went wrong.
            if (!isJson) Tell(last);
            return Tell(e.Problem, last);
        }
        var ends = found != null && await Connection() != null;
        if (isJson) Report(found == null ? "up_to_date" : "available", found, ends, last);
        else
        {
            output.WriteLine(found == null ? UpToDate : Newer(found));
            if (found != null) errors.WriteLine(updater.CanInstall && found.Statement != null ? "Run “passtunnel update” to install it." : $"It can only be installed from its page. {Page}");
            Tell(last);
        }
        return found == null ? Ok : Available;
    }

    private void Tell(LastUpdate? last)
    {
        if (last is { ExitCode: null }) output.WriteLine($"PassTunnel {last.Version} is being installed.");
        // One that went well needs no words: it is this version.
        else if (last is { ExitCode: not 0 }) output.WriteLine($"The update to {last.Version} at {Utc(last.At)} did not succeed (exit code {last.ExitCode}).");
    }

    private async Task<int> Update(bool isAgreed, CancellationToken cancel)
    {
        if (await updater.Look(withBetas(), cancel) is not { } found)
        {
            if (isJson) Report("up_to_date", null, false, null);
            else output.WriteLine(UpToDate);
            return Ok;
        }
        errors.WriteLine(Newer(found));
        // Before the question, which would be for nothing.
        if (!updater.CanInstall || found.Statement == null) return Tell(UpdateProblem.NotFromHere);
        if (!updater.Installer.HasDesktop) return Tell(UpdateProblem.NoDesktop);
        // So would be the download.
        if (await Obstacle() is { } obstacle) return Tell(obstacle);
        var ending = await Connection();
        if (ending != null && !isAgreed && Asked(ending) is { } refusal) return refusal;
        cancel.ThrowIfCancellationRequested();

        errors.WriteLine("Downloading…");
        int? stopped = null;
        var started = await updater.Install(found, _ => { }, async () =>
        {
            // Made while it downloaded.
            if (await Obstacle() is { } problem) throw new UpdateFailed(problem);
            var now = await Connection();
            if (now != null && ending?.Covers(now) != true && !isAgreed && (stopped = Asked(now)) != null) return Consent.No;
            // Last, because the question can stay open for long.
            if (found.Version.IsBeta && !withBetas())
            {
                stopped = Error(Refused, "cancelled", "Betas were turned off in the app meanwhile. Nothing was changed.");
                return Consent.No;
            }
            ending = now;
            return now != null ? Consent.YesAndDisconnect : Consent.Yes;
        }, async () => ending?.Sessions is { } sessions && await Disconnect(sessions), cancel);
        if (!started) return stopped ?? Failed;
        closeApp();
        if (isJson) Report("installing", found, ending != null, null);
        else output.WriteLine("The installer is running. It replaces this command too, so ask in a minute how it went: “passtunnel update --check”");
        return IsStarted;
    }

    /// If the service does not answer, it does not take the update either.
    private async Task<bool> Disconnect(IReadOnlyList<string> sessions)
    {
        // One that has ended by itself is as good.
        try
        {
            await Task.WhenAll(sessions.Select(session => service.Send(new Request("disconnect", SessionId: session))));
            return true;
        }
        catch (ServiceFailure) { return false; }
    }

    /// <returns>Null when the user said yes.</returns>
    private int? Asked(Ending ending) => ask($"{ending.Words} Continue? [y/N] ") switch
    {
        true => null,
        false => Error(Refused, "cancelled", "Cancelled. Nothing was changed."),
        null => Error(Refused, "input_required", $"{ending.Words} Add --yes if that is fine.")
    };

    /// The connections that the update would end.
    /// <param name="Sessions">What the service calls them. Without that nobody can agree to their end.</param>
    private sealed record Ending(IReadOnlyList<string>? Sessions = null)
    {
        /// Whether a yes to this one is a yes to `now` as well. It is when some have ended since, and not when there is another one.
        public bool Covers(Ending now) => Sessions == null ? now.Sessions == null : now.Sessions?.Except(Sessions).Any() == false;

        /// What the user has to know about it first.
        public string Words => (Sessions is { Count: > 1 } several ? $"You have {several.Count} VPN connections." : "You have a VPN connection.") + " The update ends all VPN connections on this PC.";
    }

    /// Why the service would not take an update now, or null.
    private async Task<UpdateProblem?> Obstacle()
    {
        if (updater.Installer.IsOpenElsewhere) return UpdateProblem.OtherUser;
        try
        {
            // The service tells nobody of somebody else's connection, and ends it for nobody.
            return (await TunnelStatus.Read(service, time).ConfigureAwait(false)).Sessions is not { Length: > 0 } && updater.Installer.HasConnection ? UpdateProblem.OtherUser : null;
        }
        // Nor would one that says nothing, or nothing that makes sense.
        catch (Exception e) { return Updater.Explain((e as ServiceFailure)?.State) ?? UpdateProblem.NoService; }
    }

    /// Of this user. Null when there is none.
    private async Task<Ending?> Connection()
    {
        try
        {
            if ((await TunnelStatus.Read(service, time).ConfigureAwait(false)).Sessions is { Length: > 0 } there)
                return new(there.All(session => session.SessionId != null) ? [.. there.Select(session => session.SessionId!)] : null);
        }
        catch (ServiceFailure e) when (e.State is ServiceState.NotInstalled or ServiceState.NotRunning or ServiceState.NoAccess or ServiceState.Limited) { }
        // Better one question too many.
        catch (Exception) { return new(); }
        return null;
    }

    private int Tell(UpdateProblem problem, LastUpdate? last = null) => problem switch
    {
        UpdateProblem.NoAnswer => Error(Failed, "update_failed", "GitHub did not answer, or the download did not finish. Nothing was changed. " + Page, last),
        UpdateProblem.NotGenuine => Error(Failed, "update_failed", "The download is not the update it should be, so it is not installed. Nothing was changed. " + Page),
        UpdateProblem.NoRoom => Error(Failed, "update_failed", "There is not enough space on the disk for the update. Nothing was changed."),
        UpdateProblem.NoDesktop => Error(Failed, "update_unavailable", "PassTunnel can be updated only in a session with a desktop, not over SSH. Nothing was changed. “passtunnel update --check” works here. " + Page),
        UpdateProblem.Busy => Error(Failed, "update_in_progress", "PassTunnel is being installed or updated already."),
        UpdateProblem.NoService => Error(Failed, "update_unavailable", "The PassTunnel service, which installs updates, does not answer. Nothing was changed. “passtunnel diagnose” says what is wrong with it. " + Page),
        UpdateProblem.NoAccess => Error(Failed, "update_unavailable", "The PassTunnel service, which installs updates, does not answer you: access denied. Nothing was changed. Check membership in PassTunnel Users. " + Page),
        UpdateProblem.OtherUser => Error(Failed, "update_unavailable", "Another user of this PC is connected or has PassTunnel open, and an update does not end that. Nothing was changed. Try again when they are done."),
        UpdateProblem.Connected => Error(Failed, "update_failed", "There is a VPN connection that the update would end, and that nobody has agreed to end. Nothing was changed. Try again, or disconnect it first."),
        UpdateProblem.Later => Error(Failed, "update_failed", "There were too many tries in the last hour, or one has just failed. Nothing was changed. Try again in an hour."),
        UpdateProblem.NotFromHere => Error(Failed, "update_unavailable", "This version can only be installed from its page. " + Page),
        _ => Error(Failed, "update_failed", "The update was not installed. The version you have still works. " + Page)
    };

    private const string Page = "Downloads: https://github.com/PassTunnel/passtunnel/releases";

    private string UpToDate => $"PassTunnel {updater.Own} is up to date.";
    private string Newer(Release found) => $"PassTunnel {found.Version} is available. Installed: {updater.Own}.";

    private int Error(int exit, string code, string message, LastUpdate? last = null)
    {
        if (isJson) output.WriteLine(JsonSerializer.Serialize(new { error = new { code, message }, last_update = Written(last) }, Json));
        else errors.WriteLine(message);
        return exit;
    }

    private void Report(string status, Release? found, bool ends, LastUpdate? last) => output.WriteLine(JsonSerializer.Serialize(new
    {
        ends_connections = found == null ? (bool?)null : ends,
        last_update = Written(last),
        new_version = found?.Version.ToString(),
        status,
        version = updater.Own.ToString()
    }, Json));

    private static object? Written(LastUpdate? last) => last == null ? null : new
    {
        at = Utc(last.At), exit_code = last.ExitCode, status = last.ExitCode switch { null => "installing", 0 => "installed", _ => "failed" }, version = last.Version.ToString()
    };

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
