using System.Diagnostics;
using System.Net;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One run of openvpn.exe, from its start until nothing of it is left. A thread of its own does all of it, so
/// that a dead process is cleaned up without anybody asking.
internal sealed class Session(string owner, CheckedConfig config, Credentials? credentials, StateDirectory state)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RouteLossTimeout = TimeSpan.FromSeconds(3);

    private readonly ManualResetEvent stopRequested = new(false);
    private readonly TaskCompletionSource<Reply> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Reply> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OpenVpnControl? control;

    public string Owner => owner;
    public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new Reply("connecting");

    /// The reply to `connect`: connected, or why not (then everything is already cleaned up).
    public Task<Reply> Connected => connected.Task;
    public Task<Reply> Ended => ended.Task;

    public void RequestStop() => stopRequested.Set();

    public void Start(Action<Reply> onEnd) => new Thread(() =>
    {
        var end = Conclude(Run, state.RemoveLeftovers, () => control?.MayHaveSentSignIn ?? false);
        credentials?.Dispose();
        config.Wipe();
        onEnd(end);
        connected.TrySetResult(end);
        ended.SetResult(end);
    }) { IsBackground = true }.Start();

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
            catch (Exception e)
            {
                Log.Write(e.ToString());
                return new Reply("internal_error", e.GetType().Name);
            }
        }
    }

    private Reply Run()
    {
        state.RemoveLeftovers();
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
            var output = new LineReader(process.Output, log.Write);
            // On another thread, because a process that does not read must not hold up the session.
            var writing = Task.Run(() => WriteConfig(process.Input));
            Reply end;
            try { end = Follow(process, adapter, listener, output, log); }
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
        ChildProcess process, TunnelAdapter adapter, ManagementListener listener, LineReader output, OpenVpnLog log)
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
            return Watch(process, adapter, control, lines, () => { reader.Finish(); output.Finish(); });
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

    private Reply Watch(ChildProcess process, TunnelAdapter adapter, OpenVpnControl control, LineQueue lines, Action finish)
    {
        var clock = Stopwatch.StartNew();
        TunnelAddress? address = null;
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
                AddressPolicy.Check(assigned, IpHelper.RoutesOfOtherAdapters(adapter.Luid));
                IpHelper.SetMtu(adapter.Luid, control.Mtu!.Value);
                // On disk first: after a crash in between, there is only an address too many to remove.
                state.WriteJournal(new Journal(adapter.Luid, assigned.Address.ToString()));
                IpHelper.AddAddress(adapter.Luid, assigned);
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
                if (goesThroughTunnel) lost = null;
                else if (clock.Elapsed - (lost ??= clock.Elapsed) > RouteLossTimeout)
                    return new Reply("disconnected", "route_lost");
            }
            else if (goesThroughTunnel && completed != null)
            {
                isConnected = true;
                var detail = $"{address}, usable {(usable!.Value - added).TotalMilliseconds:0} ms after it was added";
                Log.Write($"connected: {detail}; completed at {completed}, added at {added}");
                connected.TrySetResult(new Reply("connected", detail, SignInSent: credentials != null));
            }
            else if (clock.Elapsed > ConnectTimeout) return new Reply("connect_failed", "timeout");
        }
    }
}
