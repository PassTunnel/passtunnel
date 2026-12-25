using System.Diagnostics;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One run of openvpn.exe, from its start until nothing of it is left. Others can run beside it, each on an adapter of its own (`Connections`).
internal sealed class Session(string owner, CheckedConfig config, Credentials? credentials, StateDirectory state, Slot slot, string? profileId) : SessionThread(owner)
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(5);

    private OpenVpnControl? control;
    private FileStream? sign;
    private OpenVpnLog? log;
    private Connections.Connection? connection;

    protected override bool MaySignInBeSent => control?.MayHaveSentSignIn ?? false;

    protected override void Wipe()
    {
        credentials?.Dispose();
        config.Wipe();
    }

    protected override void CleanUp() => CleanUp(() => connection?.End(), () => log?.Close(), () => sign?.Dispose());

    protected override Reply Run()
    {
        // From here to the end of `CleanUp`.
        sign = state.Sign();
        var log = this.log = OpenVpnLog.Open(slot.LogPath);
        var connection = this.connection = state.Connections.Begin(slot, profileId);
        TrustedPath.Check(new DirectoryInfo(Path.GetDirectoryName(OpenVpnArguments.Program)!));
        TrustedPath.Check(new FileInfo(OpenVpnArguments.Program));
        var adapter = TunnelAdapter.FindIdle(slot.AdapterName);
        // Until openvpn.exe has the adapter.
        using var turn = state.Connections.WaitForDriver(stopRequested);
        if (stopRequested.WaitOne(0)) return Stopped;
        AdapterAccess.CheckDriver(adapter.Id);
        var isRestarted = AdapterAccess.Ensure(adapter.Id, slot.AdapterName, stopRequested);
        if (stopRequested.WaitOne(0)) return Stopped;
        if (isRestarted)
        {
            // Its number can be another one now, and so can the driver.
            adapter = TunnelAdapter.FindIdle(slot.AdapterName);
            AdapterAccess.CheckDriver(adapter.Id);
        }
        connection.Use(adapter);

        using var listener = new ManagementListener();
        using var process = new ChildProcess(
            OpenVpnArguments.Program, OpenVpnArguments.For(config, slot.AdapterName, listener.Port, credentials != null));
        Log.Write($"openvpn.exe {process.Id} started on \"{slot.AdapterName}\"");
        var pushed = new PushedOptions();
        var output = new LineReader(process.Output, line =>
        {
            pushed.Observe(line);
            if (OpenVpnLines.ServerIn(line) is { } server) connection.UseServer(server);
            else if (OpenVpnLines.HasOpened(line)) turn.Dispose();
            log.Write(line);
        }, Fail);
        // On another thread, because a process that does not read must not hold up the session.
        var writing = Task.Run(() => WriteConfig(process.Input));
        Reply end;
        try { end = Follow(process, adapter, connection, turn, listener, output, pushed); }
        catch (RefusedException e) { end = e.Reply; }
        writing.Wait(TimeSpan.FromSeconds(1));
        if (log.Refusal != null && control != null && end.Reason is Reasons.OpenVpnExited or Reasons.OpenVpnNotStarted)
            end = control.Refusal(log.Refusal);
        return end;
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
        ChildProcess process, TunnelAdapter adapter, Connections.Connection connection, IDisposable turn, ManagementListener listener, LineReader output, PushedOptions pushed)
    {
        // The process is alive or its handle is held, so its id belongs to no other.
        var port = listener.Port;
        using var stream = listener.Accept(peer => IpHelper.ProcessConnectedTo(port, peer) == process.Id, stopRequested, process.Exited);
        if (stream == null)
        {
            if (stopRequested.WaitOne(0)) return Stopped;
            if (!process.Exited.WaitOne(0)) return new Reply("connect_failed", "openvpn.exe does not answer", Reason: Reasons.OpenVpnNotStarted);
            output.Finish();
            return new Reply("connect_failed", $"openvpn.exe ended with 0x{process.ExitCode:X8}", Reason: Reasons.OpenVpnNotStarted);
        }

        var control = this.control = new OpenVpnControl(stream, credentials);
        var lines = new LineQueue();
        var reader = new LineReader(stream, line => { control.Observe(line); lines.Add(line); }, Fail);
        try
        {
            return Watch(process, adapter, connection, turn, control, pushed, lines, () => { reader.Finish(); output.Finish(); });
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
        ChildProcess process, TunnelAdapter adapter, Connections.Connection connection, IDisposable turn, OpenVpnControl control, PushedOptions pushed, LineQueue lines,
        Action finish)
    {
        var clock = Stopwatch.StartNew();
        TunnelAddress? address = null;
        TimeSpan added = default;
        TimeSpan? usable = null, completed = null, lost = null;
        var isConnected = false;

        while (true)
        {
            var signal = WaitHandle.WaitAny([stopRequested, process.Exited, lines.Ready], isConnected ? 500 : 20);
            if (signal == 0) return Stopped;
            // It looks for the server's address first, and that can take long.
            if (clock.Elapsed > OpenTimeout) turn.Dispose();
            // OpenVPN's last words say why it ended.
            if (signal == 1) finish();

            foreach (var line in lines.Take() ?? throw new RefusedException("internal_error", "the program sent too much at once"))
            {
                control.Handle(line);
                if (control.IsCompleted) completed ??= clock.Elapsed;
                if (control.Address is not { } assigned || assigned == address) continue;
                if (address != null) return new Reply("disconnected", Reason: Reasons.AddressChanged);
                connection.TakeAddress(assigned, control.Mtu!.Value, control.Routes!.Server);
                added = clock.Elapsed;
                address = assigned;
            }

            if (signal == 1)
            {
                Log.Write($"openvpn.exe ended with 0x{process.ExitCode:X8}, reason {control.ExitReason ?? "unknown"}");
                return new Reply(isConnected ? "disconnected" : "connect_failed", control.ExitReason, Reason: Reasons.OpenVpnExited);
            }
            if (control.LostReason != null)
                return new Reply(isConnected ? "disconnected" : "connect_failed", control.LostReason, Reason: Reasons.ServerLost);

            var goesThroughTunnel = address != null && IpHelper.IsUsable(adapter.Luid, address);
            if (goesThroughTunnel) usable ??= clock.Elapsed;

            if (isConnected)
            {
                // Something else has changed the network. Doing it all again could go on for ever, and with other results, for example
                // after a move to a network that has one of the routes. So the session ends, and the user can connect again.
                if ((goesThroughTunnel ? connection.Missing() : Reasons.RouteLost) is not { } missing) lost = null;
                else if (clock.Elapsed - (lost ??= clock.Elapsed) > LossTimeout) return new Reply("disconnected", Reason: missing);
            }
            // The log tells about DNS, and it can come later than the state.
            else if (goesThroughTunnel && completed != null && pushed.IsCompleted)
            {
                if (pushed.HaveRoutesFailed) throw new RefusedException("route_not_allowed", "OpenVPN cannot read one of the routes");
                var setup = connection.Apply(config, control.Routes!, pushed.Take(config.PullsOptions));
                if (connection.Missing() is { } missing) return new Reply("connect_failed", Reason: missing);
                isConnected = true;
                var detail = $"{address}, usable {(usable!.Value - added).TotalMilliseconds:0} ms after it was added; {setup.Summary}";
                Log.Write($"connected: {detail}; completed at {completed}, added at {added}");
                foreach (var line in setup.Log) Log.Write(line);
                ComeUp(new Reply("connected", detail, SignInSent: credentials != null, setup.LeftOut, setup.Tunnel));
            }
            else if (clock.Elapsed > ConnectTimeout) return new Reply("connect_failed", control.Step, Reason: Reasons.Timeout);
        }
    }
}
