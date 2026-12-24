using System.Diagnostics;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One run of openvpn.exe, from its start until nothing of it is left. Others can run beside it, each on an adapter of its own (`Connections`). A thread of its own does all of it, so
/// that a dead process is cleaned up without anybody asking.
internal sealed class Session(string owner, CheckedConfig config, Credentials? credentials, StateDirectory state, Slot slot, string? profileId) : ISession
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(PipeClient.ConnectSeconds);
    private static readonly TimeSpan LossTimeout = TimeSpan.FromSeconds(3), OpenTimeout = TimeSpan.FromSeconds(5);

    private readonly Stopwatch connecting = new();
    private readonly ManualResetEvent stopRequested = new(false);
    private readonly TaskCompletionSource<Reply> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Reply> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OpenVpnControl? control;
    private FileStream? sign;
    private OpenVpnLog? log;
    private Connections.Connection? connection;
    private string? stopReason;

    public string Owner => owner;
    public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new Reply("connecting");

    public Task<Reply> Connected => connected.Task;
    public Task<Reply> Ended => ended.Task;

    public void RequestStop(string reason)
    {
        Interlocked.CompareExchange(ref stopReason, reason, null);
        stopRequested.Set();
    }

    private Reply Stopped => new("disconnected", Reason: stopReason);

    public void Start(Action<Reply> onEnd) => new Thread(() =>
    {
        connecting.Start();
        var end = Conclude(Run, CleanUp, () => control?.MayHaveSentSignIn ?? false);
        credentials?.Dispose();
        config.Wipe();
        onEnd(end);
        connected.TrySetResult(end);
        ended.SetResult(end);
    }) { IsBackground = true }.Start();

    private void CleanUp() => CleanUp(() => connection?.End(), () => log?.Close(), () => sign?.Dispose());

    /// The sign at the very end: by it the setup sees that it is over.
    internal static void CleanUp(Action undo, Action closeLog, Action removeSign)
    {
        try { undo(); }
        finally
        {
            try { closeLog(); }
            finally { removeSign(); }
        }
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
        // From here to the end of `CleanUp`.
        sign = state.Sign();
        var log = this.log = OpenVpnLog.Open(slot.LogPath);
        var connection = this.connection = state.Connections.Begin(slot, profileId);
        // The installer's own copy, which no other program updates or removes (docs/WINDOWS_INSTALLER.md).
        var openvpn = Path.Combine(AppContext.BaseDirectory, "openvpn", "openvpn.exe");
        TrustedPath.Check(new DirectoryInfo(Path.GetDirectoryName(openvpn)!));
        TrustedPath.Check(new FileInfo(openvpn));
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
            openvpn, OpenVpnArguments.For(config, slot.AdapterName, listener.Port, credentials != null));
        Log.Write($"openvpn.exe {process.Id} started on \"{slot.AdapterName}\"");
        var pushed = new PushedOptions();
        var output = new LineReader(process.Output, line =>
        {
            pushed.Observe(line);
            if (OpenVpnLines.ServerIn(line) is { } server) connection.UseServer(server);
            else if (OpenVpnLines.HasOpened(line)) turn.Dispose();
            log.Write(line);
        });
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
        var reader = new LineReader(stream, line => { control.Observe(line); lines.Add(line); });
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

            foreach (var line in lines.Take())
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
                connected.TrySetResult(new Reply("connected", detail, SignInSent: credentials != null, setup.LeftOut, setup.Tunnel,
                    Since: DateTimeOffset.UtcNow, ConnectMilliseconds: connecting.ElapsedMilliseconds));
            }
            else if (clock.Elapsed > ConnectTimeout) return new Reply("connect_failed", control.Step, Reason: Reasons.Timeout);
        }
    }
}
