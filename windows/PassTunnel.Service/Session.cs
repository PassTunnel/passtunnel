using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One run of openvpn.exe, from its start until nothing of it is left. A thread of its own does all of it, so
/// that a dead process is cleaned up without anybody asking.
internal sealed class Session(string owner, CheckedConfig config, Credentials? credentials, StateDirectory state)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RouteLossTimeout = TimeSpan.FromSeconds(3);

    private readonly ManualResetEvent stopRequested = new(false);
    private readonly TaskCompletionSource<Reply> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Reply> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Owner => owner;
    public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new Reply("connecting");

    /// The reply to `connect`: connected, or why not (then everything is already cleaned up).
    public Task<Reply> Connected => connected.Task;
    public Task<Reply> Ended => ended.Task;

    public void RequestStop() => stopRequested.Set();

    public void Start(Action<Reply> onEnd) => new Thread(() =>
    {
        Reply end;
        try { end = Run(); }
        catch (RefusedException e) { end = e.Reply; }
        catch (Exception e)
        {
            Log.Write(e.ToString());
            end = new Reply("internal_error", e.GetType().Name);
        }
        finally
        {
            credentials?.Dispose();
            CryptographicOperations.ZeroMemory(config.Text);
        }
        onEnd(end);
        connected.TrySetResult(end);
        ended.SetResult(end);
    }) { IsBackground = true }.Start();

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
            if (end.Code == "connect_failed" && log.SignInRefused) end = new Reply("sign_in_refused");
            return end with { SignInSent = credentials != null && (log.ReachedSignIn || end.Code == "sign_in_refused") };
        }
        finally
        {
            log.Close();
            state.RemoveLeftovers();
        }
    }

    private void WriteConfig(Stream input)
    {
        try
        {
            using (input) input.Write(config.Text);
        }
        catch (IOException) { /* The process has ended, and that is noticed elsewhere. */ }
        finally { CryptographicOperations.ZeroMemory(config.Text); }
    }

    private Reply Follow(
        ChildProcess process, TunnelAdapter adapter, ManagementListener listener, LineReader output, OpenVpnLog log)
    {
        // The process is alive or its handle is held, so its id belongs to no other.
        var port = listener.Port;
        bool IsOurs(IPEndPoint peer)
        {
            var id = IpHelper.ProcessConnectedTo(port, peer);
            if (id != process.Id) Log.Write($"process {id} is not openvpn.exe and may not control it");
            return id == process.Id;
        }

        using var stream = listener.Accept(IsOurs, stopRequested, process.Exited);
        if (stream == null)
        {
            if (stopRequested.WaitOne(0)) return new Reply("disconnected", "requested");
            if (!process.Exited.WaitOne(0)) return new Reply("connect_failed", "openvpn.exe does not answer");
            output.Finish();
            return new Reply("connect_failed", $"openvpn_exited 0x{process.ExitCode:X8} at its start");
        }

        var control = new OpenVpnControl(stream, credentials);
        var lines = new LineQueue();
        var reader = new LineReader(stream, lines.Add);
        try
        {
            return Watch(process, adapter, control, lines, () => { reader.Finish(); output.Finish(); });
        }
        finally
        {
            control.RequestExit();
            if (!process.Exited.WaitOne(TimeSpan.FromSeconds(10)))
                Log.Write("openvpn.exe did not stop in time and is terminated");
            else output.Finish();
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
