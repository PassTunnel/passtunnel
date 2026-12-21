using System.Diagnostics;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One run of openvpn.exe, from its start until nothing of it is left. A thread of its own does all of it, so
/// that a dead process is cleaned up without anybody asking.
internal sealed class Session(string owner, CheckedConfig config, Credentials? credentials, StateDirectory state)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LossTimeout = TimeSpan.FromSeconds(3);

    private readonly ManualResetEvent stopRequested = new(false);
    private readonly TaskCompletionSource<Reply> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Reply> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OpenVpnControl? control;
    private TunnelFilter? filter;

    public string Owner => owner;
    public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new Reply("connecting");

    /// The reply to `connect`: connected, or why not (then everything is already cleaned up).
    public Task<Reply> Connected => connected.Task;
    public Task<Reply> Ended => ended.Task;

    public void RequestStop() => stopRequested.Set();

    public void Start(Action<Reply> onEnd) => new Thread(() =>
    {
        var end = Conclude(Run, CleanUp, () => control?.MayHaveSentSignIn ?? false);
        credentials?.Dispose();
        config.Wipe();
        onEnd(end);
        connected.TrySetResult(end);
        ended.SetResult(end);
    }) { IsBackground = true }.Start();

    /// The filter last: until everything else is undone, nothing gets around the tunnel.
    private void CleanUp()
    {
        try { state.Journal.Undo(); }
        finally { filter?.Dispose(); }
    }

    /// However a session ends, its reply has the first reason, and says whether the sign-in was sent.
    internal static Reply Conclude(Func<Reply> run, Action cleanUp, Func<bool> maySignInBeSent)
    {
        var end = Try(run);
        var cleaned = Try(() => { cleanUp(); return end; });
        if (cleaned != end)
        {
            Log.Write($"cleanup: {cleaned}");
            if (end.Code != cleaned.Code) end = end with { Detail = $"{end.Detail}; {cleaned.Code} {cleaned.Detail}".TrimStart(' ', ';') };
        }
        return end with { SignInSent = maySignInBeSent() };

        static Reply Try(Func<Reply> action)
        {
            try { return action(); }
            catch (RefusedException e) { return e.Reply; }
            catch (System.ComponentModel.Win32Exception e)
            {
                Log.Write(e.ToString());
                return new Reply("internal_error", $"Windows error {e.NativeErrorCode}");
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                return new Reply("internal_error", e.GetType().Name);
            }
        }
    }

    private Reply Run()
    {
        state.Journal.Undo();
        var openvpn = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenVPN", "bin", "openvpn.exe");
        TrustedPath.Check(new DirectoryInfo(Path.GetDirectoryName(openvpn)!));
        TrustedPath.Check(new FileInfo(openvpn));
        var adapter = TunnelAdapter.FindIdle();

        var log = new OpenVpnLog(state.OpenVpnLogPath);
        try
        {
            using var listener = new ManagementListener();
            using var process = new ChildProcess(
                openvpn, OpenVpnArguments.For(config, TunnelAdapter.Name, listener.Port, credentials != null));
            Log.Write($"openvpn.exe {process.Id} started");
            var pushed = new PushedOptions();
            var output = new LineReader(process.Output, line => { pushed.Observe(line); log.Write(line); });
            // On another thread, because a process that does not read must not hold up the session.
            var writing = Task.Run(() => WriteConfig(process.Input));
            Reply end;
            try { end = Follow(process, adapter, listener, output, pushed); }
            catch (RefusedException e) { end = e.Reply; }
            writing.Wait(TimeSpan.FromSeconds(1));
            if (log.Refusal != null && control != null && end.Detail?.StartsWith("openvpn_exited") == true)
                end = control.Refusal(log.Refusal);
            return end;
        }
        finally { log.Close(); }
    }

    private void WriteConfig(Stream input)
    {
        try
        {
            using (input) input.Write(config.Text);
        }
        catch (IOException) { /* The process has ended, and that is noticed elsewhere. */ }
        finally { config.Wipe(); }
    }

    private Reply Follow(
        ChildProcess process, TunnelAdapter adapter, ManagementListener listener, LineReader output, PushedOptions pushed)
    {
        // The process is alive or its handle is held, so its id belongs to no other.
        var port = listener.Port;
        using var stream = listener.Accept(peer => IpHelper.ProcessConnectedTo(port, peer) == process.Id, stopRequested, process.Exited);
        if (stream == null)
        {
            if (stopRequested.WaitOne(0)) return new Reply("disconnected", "requested");
            if (!process.Exited.WaitOne(0)) return new Reply("connect_failed", "openvpn.exe does not answer");
            output.Finish();
            return new Reply("connect_failed", $"openvpn_exited 0x{process.ExitCode:X8} at its start");
        }

        var control = this.control = new OpenVpnControl(stream, credentials);
        var lines = new LineQueue();
        var reader = new LineReader(stream, line => { control.Observe(line); lines.Add(line); });
        try
        {
            return Watch(process, adapter, control, pushed, lines, () => { reader.Finish(); output.Finish(); });
        }
        finally
        {
            control.RequestExit();
            if (!process.Exited.WaitOne(TimeSpan.FromSeconds(10)))
                Log.Write("openvpn.exe did not stop in time and is terminated");
            else
            {
                // Its last lines can still say that the sign-in was sent.
                reader.Finish();
                output.Finish();
            }
        }
    }

    private Reply Watch(
        ChildProcess process, TunnelAdapter adapter, OpenVpnControl control, PushedOptions pushed, LineQueue lines, Action finish)
    {
        var clock = Stopwatch.StartNew();
        TunnelAddress? address = null;
        TunnelSetup? setup = null;
        TimeSpan added = default;
        TimeSpan? usable = null, completed = null, lost = null;
        var isConnected = false;

        while (true)
        {
            var signal = WaitHandle.WaitAny([stopRequested, process.Exited, lines.Ready], isConnected ? 500 : 20);
            if (signal == 0) return new Reply("disconnected", "requested");
            // OpenVPN's last words say why it ended.
            if (signal == 1) finish();

            foreach (var line in lines.Take())
            {
                control.Handle(line);
                if (control.IsCompleted) completed ??= clock.Elapsed;
                if (control.Address is not { } assigned || assigned == address) continue;
                if (address != null) return new Reply("disconnected", "address_changed");
                AddressPolicy.Check(assigned, RoutesOfOthers(adapter).Select(route => route.Prefix), control.Routes!.Server?.Address);
                IpHelper.SetMtu(adapter.Luid, control.Mtu!.Value);
                state.Journal.Make(new AddressChange(adapter.Luid, assigned.Address.ToString(), assigned.PrefixLength));
                added = clock.Elapsed;
                address = assigned;
            }

            if (signal == 1)
            {
                Log.Write($"openvpn.exe ended with 0x{process.ExitCode:X8}, reason {control.ExitReason ?? "unknown"}");
                return new Reply(
                    isConnected ? "disconnected" : "connect_failed", $"openvpn_exited {control.ExitReason}".TrimEnd());
            }
            if (control.LostReason != null)
                return new Reply(isConnected ? "disconnected" : "connect_failed", $"server_lost {control.LostReason}");

            var goesThroughTunnel = address != null && IpHelper.IsUsable(adapter.Luid, address);
            if (goesThroughTunnel) usable ??= clock.Elapsed;

            if (isConnected)
            {
                // Something else has changed the network. Doing it all again could go on for ever, and with other results, for example
                // after a move to a network that has one of the routes. So the session ends, and the app can connect again.
                if ((goesThroughTunnel ? Missing(setup!) : "route_lost") is not { } missing) lost = null;
                else if (clock.Elapsed - (lost ??= clock.Elapsed) > LossTimeout) return new Reply("disconnected", missing);
            }
            // The log tells about DNS, and it can come later than the state.
            else if (goesThroughTunnel && completed != null && pushed.IsCompleted)
            {
                setup = Apply(adapter, address!, control.Routes!, pushed);
                if (Missing(setup) is { } missing) return new Reply("connect_failed", missing);
                isConnected = true;
                var detail = $"{address}, usable {(usable!.Value - added).TotalMilliseconds:0} ms after it was added; {setup.Summary}";
                Log.Write($"connected: {detail}; completed at {completed}, added at {added}");
                connected.TrySetResult(new Reply("connected", detail, SignInSent: credentials != null, setup.LeftOut));
            }
            else if (clock.Elapsed > ConnectTimeout) return new Reply("connect_failed", "timeout");
        }
    }

    private static List<Route> RoutesOfOthers(TunnelAdapter adapter) =>
        [.. IpHelper.Routes().Where(route => route.Adapter != adapter.Luid)];

    /// The routes, the filter and DNS. The filter comes first, so that nothing can get around the tunnel while the rest is set.
    private TunnelSetup Apply(TunnelAdapter adapter, TunnelAddress address, ReportedRoutes routes, PushedOptions pushed)
    {
        if (pushed.HaveRoutesFailed) throw new RefusedException("route_not_allowed", "OpenVPN cannot read one of the routes");
        var toServer = routes.Server is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } server
            ? IpHelper.BestRoute(server.Address) : null;
        var setup = TunnelSetup.Make(
            address, adapter, config, routes, pushed.Take(config.PullsOptions), RoutesOfOthers(adapter), toServer, NameResolution.Windows);
        if (setup.Filters.Length > 0) filter = new TunnelFilter(setup.Filters);
        state.Journal.Make(setup.Changes);
        return setup;
    }

    /// What is no longer as the session has set it, or null.
    private string? Missing(TunnelSetup setup)
    {
        if (filter is { IsInPlace: false }) return "filter_lost";
        var routes = IpHelper.Routes().ToHashSet();
        if (!setup.Changes.OfType<RouteChange>().All(change => routes.Contains(change.ToRoute()))) return "route_lost";
        return setup.Changes.OfType<NameRuleChange>().All(NameResolution.Windows.HasRule) ? null : "dns_lost";
    }
}
