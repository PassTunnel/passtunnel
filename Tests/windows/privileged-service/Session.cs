using System.Diagnostics;

namespace PassTunnel.WindowsPrototype;

/// One run of openvpn.exe, from its start until nothing of it is left. A thread of its own does all of it, so
/// that a dead process is cleaned up without anybody asking.
internal sealed class Session(string owner, Profile profile, StateDirectory state)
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

        // OpenVPN would create the event if it did not exist. Made here, only SYSTEM can set it.
        var eventName = $@"Global\PassTunnelPrototype-{Guid.NewGuid():N}";
        using var exitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, eventName, out var isNew);
        if (!isNew) throw new RefusedException("internal_error", "exit event exists");

        try
        {
            File.WriteAllText(state.ConfigPath, ConfigPolicy.Render(profile, TunnelAdapter.Name));
            var log = LogTail.StartSession(state.OpenVpnLogPath);
            using var process = new ChildProcess(
                openvpn, ["--config", state.ConfigPath, "--log", state.OpenVpnLogPath, "--service", eventName, "0"],
                state.DirectoryPath);
            Log.Write($"openvpn.exe {process.Id} started");
            try
            {
                return Watch(process, adapter, log);
            }
            finally
            {
                exitEvent.Set();
                if (!process.Exited.WaitOne(TimeSpan.FromSeconds(10)))
                    Log.Write("openvpn.exe did not stop in time and is terminated");
            }
        }
        finally
        {
            state.RemoveLeftovers();
        }
    }

    private Reply Watch(ChildProcess process, TunnelAdapter adapter, LogTail log)
    {
        var clock = Stopwatch.StartNew();
        TunnelAddress? address = null;
        TimeSpan added = default;
        TimeSpan? usable = null, completed = null, lost = null;
        var isConnected = false;

        while (true)
        {
            var signal = WaitHandle.WaitAny([stopRequested, process.Exited], isConnected ? 500 : 20);
            if (signal == 0) return new Reply("disconnected", "requested");

            foreach (var line in log.ReadLines())
            {
                if (OpenVpnLog.IsCompleted(line)) completed ??= clock.Elapsed;
                if (OpenVpnLog.Address(line) is not { } assigned || assigned == address) continue;
                if (address != null) return new Reply("disconnected", "address_changed");
                AddressPolicy.Check(assigned, IpHelper.RoutesOfOtherAdapters(adapter.Luid));
                // On disk first: after a crash in between, there is only an address too many to remove.
                state.WriteJournal(new Journal(adapter.Luid, assigned.Address.ToString()));
                IpHelper.AddAddress(adapter.Luid, assigned);
                added = clock.Elapsed;
                address = assigned;
            }

            if (signal == 1)
                return new Reply(isConnected ? "disconnected" : "connect_failed", "openvpn_exited");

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
                connected.TrySetResult(new Reply("connected", detail));
            }
            else if (clock.Elapsed > ConnectTimeout) return new Reply("connect_failed", "timeout");
        }
    }
}

/// Follows a file another process is writing.
internal sealed class LogTail
{
    private readonly string path;

    private LogTail(string path) => this.path = path;

    // Before launching OpenVPN: the first poll can beat --log truncation and replay a stale address.
    public static LogTail StartSession(string path)
    {
        File.Delete(path);
        return new LogTail(path);
    }

    private const long MaxBytes = 10 * 1024 * 1024;
    private long position;
    private string partial = "";

    public IEnumerable<string> ReadLines()
    {
        if (!File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length < position) throw new RefusedException("disconnected", "log_truncated");
        if (length > MaxBytes) throw new RefusedException("disconnected", "log_too_large");
        stream.Position = position;
        var bytes = new byte[length - position];
        stream.ReadExactly(bytes);
        position += bytes.Length;
        var lines = (partial + System.Text.Encoding.Latin1.GetString(bytes)).Split('\n');
        partial = lines[^1];
        return lines[..^1].Select(line => line.TrimEnd('\r'));
    }
}
