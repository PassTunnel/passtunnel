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
internal sealed class UpdateCommand(Updater updater, bool withBetas, IService service, TimeProvider time, TextWriter output, TextWriter errors, Func<string, bool?> ask)
{
    public const string Usage = "passtunnel update [--check] [-y|--yes] [--json]";

    private const int Ok = 0, Usages = 2, Refused = 4, Available = 8, Failed = 9, Started = 10, Interrupted = 130;
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <param name="ask">Shows a question and returns the answer, or null when there is nobody to ask.</param>
    public static async Task<int> Run(string[] args, Updater updater, bool withBetas, IService service, TimeProvider time, TextWriter output, TextWriter errors,
        Func<string, bool?> ask, CancellationToken cancel = default)
    {
        var command = new UpdateCommand(updater, withBetas, service, time, output, errors, ask) { isJson = args.Contains("--json") };
        var options = args[1..].Select(option => option == "-y" ? "--yes" : option).ToArray();
        if (options.Distinct().Count() != options.Length || options.Except(["--check", "--yes", "--json"]).Any())
            return command.Error(Usages, "invalid_argument", $"Usage: {Usage}");
        try { return options.Contains("--check") ? await command.Check() : await command.Update(options.Contains("--yes"), cancel); }
        catch (UpdateFailed e) { return command.Tell(e.Problem); }
        catch (OperationCanceledException) { return command.Error(Interrupted, "cancelled", "Cancelled. Nothing was changed."); }
    }

    private bool isJson;

    private async Task<int> Check()
    {
        // A failure is over when that version is here after all.
        var last = updater.Installer.Last is { } known && (known.ExitCode is null or 0 || known.Version > updater.Own) ? known : null;
        var found = await updater.Look(withBetas);
        var ends = found != null && await EndsConnection();
        if (isJson) Report(found == null ? "up_to_date" : "available", found, ends, last);
        else
        {
            output.WriteLine(found == null ? UpToDate : Newer(found));
            if (found != null) errors.WriteLine("Run “passtunnel update” to install it.");
            if (last is { ExitCode: null }) output.WriteLine($"PassTunnel {last.Version} is being installed.");
            // One that went well needs no words: it is this version.
            else if (last is { ExitCode: not 0 }) output.WriteLine($"The update to {last.Version} at {Utc(last.At)} did not succeed (exit code {last.ExitCode}).");
        }
        return found == null ? Ok : Available;
    }

    private async Task<int> Update(bool isAgreed, CancellationToken cancel)
    {
        if (await updater.Look(withBetas) is not { } found)
        {
            if (isJson) Report("up_to_date", null, false, null);
            else output.WriteLine(UpToDate);
            return Ok;
        }
        errors.WriteLine(Newer(found));
        // Before the question, which would be for nothing.
        if (!updater.CanInstall || found.Statement == null) return Tell(UpdateProblem.NotFromHere);
        if (!updater.Installer.HasDesktop) return Tell(UpdateProblem.NoDesktop);
        var ends = await EndsConnection();
        if (ends && !isAgreed && Asked() is { } refusal) return refusal;

        errors.WriteLine("Downloading…");
        int? stopped = null;
        var isStarted = await updater.Install(found, _ => { }, async () =>
        {
            // Made while it downloaded.
            if (!ends && (ends = await EndsConnection()) && !isAgreed && (stopped = Asked()) != null) return false;
            errors.WriteLine("Windows asks for an administrator to replace PassTunnel.");
            return true;
        }, cancel);
        if (!isStarted) return stopped ?? Failed;
        if (isJson) Report("installing", found, ends, null);
        else output.WriteLine("The installer is running. It replaces this command too, so ask in a minute how it went: “passtunnel update --check”");
        return Started;
    }

    /// <returns>Null when the user said yes.</returns>
    private int? Asked() => ask("The update ends the VPN connection. Continue? [y/N] ") switch
    {
        true => null,
        false => Error(Refused, "cancelled", "Cancelled. Nothing was changed."),
        null => Error(Refused, "input_required", "The update ends the VPN connection. Add --yes if that is fine.")
    };

    /// Of this user. The service tells nobody about a connection of somebody else.
    private async Task<bool> EndsConnection()
    {
        try { return (await TunnelStatus.Read(service, time).ConfigureAwait(false)).Code is "connected" or "connecting"; }
        catch (ServiceFailure e) when (e.State is ServiceState.NotInstalled or ServiceState.NotRunning or ServiceState.NoAccess) { return false; }
        // Better one question too many.
        catch (Exception) { return true; }
    }

    private int Tell(UpdateProblem problem) => problem switch
    {
        UpdateProblem.NoAnswer => Error(Failed, "update_failed", "GitHub did not answer, or the download did not finish. Nothing was changed. " + Page),
        UpdateProblem.NotGenuine => Error(Failed, "update_failed", "The download is not the update it should be, so it was deleted. Nothing was changed. " + Page),
        UpdateProblem.NoRoom => Error(Failed, "update_failed", "There is not enough space on the disk for the update. Nothing was changed."),
        UpdateProblem.Declined => Error(Refused, "auth_cancelled", "The question of Windows was cancelled. PassTunnel was not updated."),
        UpdateProblem.NoDesktop => Error(Failed, "update_unavailable", "PassTunnel can be updated only in a session with a desktop, not over SSH. Nothing was changed. “passtunnel update --check” works here. " + Page),
        UpdateProblem.Busy => Error(Failed, "update_in_progress", "PassTunnel is being installed or updated already."),
        UpdateProblem.NotFromHere => Error(Failed, "update_unavailable", "This version can only be installed from its page. " + Page),
        _ => Error(Failed, "update_failed", "The update was not installed. The version you have still works. " + Page)
    };

    private const string Page = "Downloads: https://github.com/PassTunnel/passtunnel/releases";

    private string UpToDate => $"PassTunnel {updater.Own} is up to date.";
    private string Newer(Release found) => $"PassTunnel {found.Version} is available. Installed: {updater.Own}.";

    private int Error(int exit, string code, string message)
    {
        if (isJson) output.WriteLine(JsonSerializer.Serialize(new { error = new { code, message } }));
        else errors.WriteLine(message);
        return exit;
    }

    private void Report(string status, Release? found, bool ends, LastUpdate? last) => output.WriteLine(JsonSerializer.Serialize(new
    {
        ends_connections = found == null ? (bool?)null : ends,
        last_update = last == null ? null : new
        {
            at = Utc(last.At), exit_code = last.ExitCode, status = last.ExitCode switch { null => "installing", 0 => "installed", _ => "failed" }, version = last.Version.ToString()
        },
        new_version = found?.Version.ToString(),
        status,
        version = updater.Own.ToString()
    }, Json));

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
