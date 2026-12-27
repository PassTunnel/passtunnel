using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Commands;

/// `route` and `diagnose`. They change nothing and connect nothing.
internal sealed partial class Runner
{
    private static readonly TimeSpan nameLimit = TimeSpan.FromSeconds(3), clockLimit = TimeSpan.FromSeconds(5);

    // MARK: route

    private const int MostAddresses = 8;

    /// `RouteReport` of docs/CLI-JSON.md
    private async Task<int> FindRoute()
    {
        var target = asked.Target!;
        IReadOnlyList<IPAddress> addresses = [];
        string? problem = null;
        if (AddressOf(target) is { } only) addresses = [only];
        else if (Uri.CheckHostName(target) != UriHostNameType.Dns || target.Contains('/')) throw Wrong($"“{Shown(target)}” is no address, no network and no host name.");
        else
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(from.Cancel);
            try { addresses = [.. (await from.Computer.Resolve(target, stop.Token).WaitAsync(nameLimit, from.Time, from.Cancel)).Distinct().Take(MostAddresses)]; }
            catch (TimeoutException) { problem = "resolve_timeout"; }
            catch (SocketException) { problem = "resolve_failed"; }
            if (problem == null && addresses.Count == 0) problem = "resolve_failed";
            stop.Cancel();
        }
        // Without the service the way is known all the same, and only the name of the profile is missing.
        Reply[] sessions = [];
        try { sessions = (await TunnelStatus.Read(from.Service, from.Time).WaitAsync(from.Cancel)).Sessions ?? []; }
        catch (Exception e) when (!from.Cancel.IsCancellationRequested) { Say($"{CommandLine.Explain(e).Message} So a VPN of PassTunnel is not recognized as one of a profile."); }

        var ways = addresses.Select(address => (Address: address, Route: RouteTo(address))).ToList();
        if (asked.Json)
        {
            WriteJson(new
            {
                addresses = ways.Select(way => new
                {
                    address = $"{way.Address}", gateway = way.Route?.Gateway?.ToString(), @interface = way.Route?.Adapter,
                    profile_id = ProfileOf(way.Route)?.ProfileId, profile_name = ProfileOf(way.Route) is { } session ? NameOf(session) : null,
                    route = way.Route is { } route ? new { destination = $"{route.Destination}", prefix_length = route.PrefixLength } : null,
                    via = way.Route == null ? "none" : IsTunnel(way.Route) ? "tunnel" : "outside"
                }),
                resolve_error = problem, target
            });
            return 0;
        }
        if (problem != null) Say(problem == "resolve_timeout" ? "Name resolution timed out." : "Could not resolve the host name.");
        foreach (var (address, route) in ways)
        {
            if (route == null)
            {
                WriteLine($"{address} → no route");
                continue;
            }
            var via = ProfileOf(route) is { } session ? NameOf(session) : route.IsTunnel ? "tunnel" : "outside the VPN";
            WriteLine($"{address} → {via} ({Shown(route.Adapter)}{(route.Gateway == null ? "" : $", via {route.Gateway}")})");
        }
        return 0;

        Reply? ProfileOf(Route? route) => route == null ? null : sessions.FirstOrDefault(session =>
            session is { ProfileId: not null, Tunnel.Address: { } own } && route.Addresses.Any(address => $"{address}" == own));
        bool IsTunnel(Route route) => route.IsTunnel || ProfileOf(route) != null;
    }

    private Route? RouteTo(IPAddress address)
    {
        try { return from.Computer.RouteTo(address); }
        catch (Win32Exception) { throw new CommandProblem("internal", "Windows did not say which way it takes."); }
    }

    /// An address, or that of a network such as 10.0.0.0/8. Null if it is neither.
    private static IPAddress? AddressOf(string target)
    {
        var parts = target.Split('/');
        // "10" and "0x0a000001" are addresses for .NET, and nobody means them.
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address) || address.AddressFamily == AddressFamily.InterNetwork && parts[0].Count(letter => letter == '.') != 3) return null;
        if (parts.Length == 1) return address;
        var bytes = address.GetAddressBytes();
        if (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out var length) || length > bytes.Length * 8) return null;
        for (var bit = length; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        return new(bytes);
    }

    // MARK: diagnose

    /// `DiagnoseReport`. The exit code is 0, whatever it finds.
    private async Task<int> Diagnose()
    {
        var (service, state) = await StateOfService();
        var isOnline = from.Computer.IsOnline;
        var profiles = store.All.Select(Check).ToList();
        var (clock, clockError) = asked.CheckClock ? await CheckClock() : default;
        if (asked.Json)
        {
            WriteJson(new
            {
                app_path = from.AppPath,
                clock = clock is { } known ? new { checked_at = known.CheckedAt, offset_seconds = known.Seconds, server = known.Server, source = "time_server" } : null,
                clock_error = clockError,
                damaged = store.Damaged, helper = new { error = service?.Message, responding = service == null, state },
                network = isOnline is { } online ? new { online } : null,
                profiles = profiles.Select(check => new
                {
                    asks_for = check.AsksFor, id = check.Profile.Id, name = check.Profile.Name, ok = check.Problems.Count == 0, password_saved = check.Profile.Password != null,
                    problems = check.Problems.Select(problem => new { code = problem.Code, message = problem.Message }),
                    server = check.Profile.IsAccount ? null : check.Profile.Server, totp_saved = check.Profile.CodeSecret != null, type = CommandLine.TypeOf(check.Profile)
                }),
                version = from.Version, windows_version = from.Computer.WindowsVersion
            });
            return 0;
        }
        WriteLine($"PassTunnel {from.Version}  {from.AppPath}");
        WriteLine($"Windows {from.Computer.WindowsVersion}");
        WriteLine(service == null ? "Service: running" : $"Service: {service.Message}");
        if (isOnline is { } isOn) WriteLine($"Network: {(isOn ? "online" : "offline")}");
        foreach (var (profile, asks, problems) in profiles)
        {
            WriteLine($"{(problems.Count == 0 ? "ok " : "bad")}  {NameOf(profile)}  {profile.Id}, {CommandLine.TypeOf(profile)}{(profile.IsAccount ? "" : $", {Shown(profile.Server)}")}");
            foreach (var problem in problems) WriteLine($"       {problem.Message}");
            if (asks.Count > 0) WriteLine($"       This profile asks for: {string.Join(", ", asks.Select(field => field == "otp" ? "one-time code" : field))}.");
        }
        foreach (var file in store.Damaged) WriteLine($"bad  The file {Shown(file)} cannot be read. It stays as it is.");
        if (clock != null) WriteLine(Describe(clock));
        else if (clockError != null) WriteLine($"The clock could not be checked: {clockError}");
        return 0;
    }

    /// <returns>What is wrong with the service, or null, and the word of `HelperReport` for whether it is there.</returns>
    private async Task<(CommandProblem?, string)> StateOfService()
    {
        try
        {
            await TunnelStatus.Read(from.Service, from.Time).WaitAsync(from.Cancel);
            return (null, "enabled");
        }
        catch (Exception e) when (!from.Cancel.IsCancellationRequested)
        {
            var problem = CommandLine.Explain(e);
            return (problem, problem.Code == "helper_not_installed" ? "not_installed" : "enabled");
        }
    }

    /// What would keep it from connecting, as far as that can be seen without the server. For an account, from giving out what is saved.
    private (StoredProfile Profile, IReadOnlyList<string> AsksFor, IReadOnlyList<CommandProblem> Problems) Check(StoredProfile profile)
    {
        var problems = new List<CommandProblem>();
        if (profile.IsUserNameMissing) problems.Add(new("credentials_missing", "No user name is saved."));
        if (!store.CanReadSecrets(profile)) problems.Add(Unreadable(profile));
        else if (!profile.IsAccount)
        {
            byte[]? config = null;
            try { ProfileFile.Review(Library, config = store.Config(profile), folder: null).Dispose(); }
            catch (RefusedFile e) { problems.Add(new("config_invalid", string.Join(' ', e.Message.Split('\n').Select(Shown)))); }
            finally { SecretBytes.Wipe(config); }
        }
        return (profile, [.. new[] { profile.AsksPassword ? "password" : null, profile.AsksCode ? "otp" : null }.OfType<string>()], problems);
    }

    /// <param name="Seconds">How far the clock of this PC is behind.</param>
    private sealed record Clock(string CheckedAt, long Seconds, string Server);

    /// Codes that were made with a clock that is so far off are likely refused.
    private const int TooFar = 15;

    private async Task<(Clock?, string?)> CheckClock()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(from.Cancel);
        try
        {
            var (server, ahead) = await from.Computer.AskTime(stop.Token).WaitAsync(clockLimit, from.Time, from.Cancel);
            return (new(Plain.Utc(from.Time.GetUtcNow()), (long)Math.Round(ahead.TotalSeconds), Shown(server)), null);
        }
        catch (TimeoutException) { return (null, "The time server did not answer."); }
        catch (Exception e) when (e is IOException or SocketException) { return (null, "The time server did not answer, or not with a time."); }
        finally { stop.Cancel(); }
    }

    private static string Describe(Clock clock) => Math.Abs(clock.Seconds) switch
    {
        < TooFar => $"The clock of this PC is right ({clock.Server}).",
        var seconds => $"The clock of this PC is {seconds} s {(clock.Seconds > 0 ? "behind" : "ahead")} ({clock.Server}). One-time codes are likely refused until it is right."
    };
}
