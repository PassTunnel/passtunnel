using System.Diagnostics;
using System.Globalization;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// What an AnyConnect session needs of Windows, so that the checks can use something else.
/// <param name="Sign">As `StateDirectory.Sign`.</param>
/// <param name="TakeAdapter">One that nobody uses, and the name that the program finds it by.</param>
/// <param name="Start">The program.</param>
/// <param name="IsUsable">Whether the adapter has the address now.</param>
internal sealed record ConnectSurroundings(
    Func<FileStream?> Sign, Connections Connections, Func<(TunnelAdapter Adapter, string Name)> TakeAdapter, Func<IProgramProcess> Start, Func<ulong, TunnelAddress, bool> IsUsable)
{
    public TimeSpan ForConnect { get; init; } = TimeSpan.FromSeconds(PipeClient.ConnectSeconds);

    /// The program gives up after 90 seconds itself.
    public TimeSpan ForReconnect { get; init; } = TimeSpan.FromSeconds(100);

    /// It takes 5.5 at worst.
    public TimeSpan ForEnd { get; init; } = TimeSpan.FromSeconds(6);

    public static ConnectSurroundings OfThisComputer(StateDirectory state) => new(state.Sign, state.Connections, () =>
    {
        TrustedPath.Check(new DirectoryInfo(Path.GetDirectoryName(ConnectProgram.Path)!));
        TrustedPath.Check(new FileInfo(ConnectProgram.Path));
        var found = TapAdapter.FindIdle();
        TapAdapter.Protect(found.Adapter.Id);
        return found;
    }, () => new ChildProcess(ConnectProgram.Path, ["tunnel"]), IpHelper.IsUsable);
}

/// One run of passtunnel-connect.exe, from its start until nothing of it is left. It signs in to nothing: when its session is over, only the app can get another one.
internal sealed class ConnectSession(string owner, ConnectTarget target, ConnectSurroundings around, Slot slot, string? profileId) : SessionThread(owner)
{
    private const int MaxLogged = 4096;

    private FileStream? sign;
    private OpenVpnLog? log;
    private Connections.Connection? connection;

    /// The program may have the cookie, and it did not say that the server has not.
    private bool isCookieGiven, isCookieKept, isUp;
    private volatile bool isBroken;

    protected override bool MaySignInBeSent => isCookieGiven && !isCookieKept;
    protected override void Wipe() => target.Dispose();
    protected override void CleanUp() => CleanUp(() => connection?.End(), () => log?.Close(), () => sign?.Dispose());

    public override Reply Status => base.Status is { Code: "connected" } reply && isBroken ? reply with { Reconnecting = true } : base.Status;

    protected override Reply Run()
    {
        // From here to the end of `CleanUp`.
        sign = around.Sign();
        log = OpenVpnLog.Open(slot.LogPath);
        var connection = this.connection = around.Connections.Begin(slot, profileId);
        var (adapter, name) = around.TakeAdapter();
        connection.Use(adapter);
        connection.UseServer(target.Server);
        if (stopRequested.WaitOne(0)) return Stopped;

        using var process = around.Start();
        Log.Write($"passtunnel-connect.exe {process.Id} started on \"{slot.AdapterName}\"");
        var lines = new LineQueue();
        var output = new LineReader(process.Output, line => Hear(line, lines), Fail, ConnectProgram.MaxLine + 1);
        var input = target.Input(name);
        isCookieGiven = true;
        // On another thread, because a process that does not read must not hold up the session.
        var writing = Task.Run(() => Give(process.Input, input, target));
        try { return Watch(process, adapter, connection, lines, output); }
        catch (ProgramException e) { return Failed(e.Message); }
        finally
        {
            // By this the program knows, and tells the server. Until it is gone, everything stays as it is.
            process.Input.Dispose();
            if (!process.Exited.WaitOne(around.ForEnd)) Log.Write("passtunnel-connect.exe did not stop in time and is terminated");
            else output.Finish();
            writing.Wait(TimeSpan.FromSeconds(1));
        }
    }

    /// On the reader's thread. What the session has to act on waits for it.
    private void Hear(string line, LineQueue lines)
    {
        try
        {
            if (ConnectEvent.Read(line, target.Mask) is ConnectEvent.Said said)
            {
                Note(said.Text);
                return;
            }
        }
        // The session finds the same.
        catch (ProgramException) { }
        lines.Add(line);
        // It may be the only place that says what the server wanted.
        var shown = ConnectEvent.ForLog(line);
        shown = target.Mask.Clean(shown.Length > MaxLogged + ConnectTarget.MaxCookie ? shown[..(MaxLogged + ConnectTarget.MaxCookie)] : shown);
        Note(shown.Length > MaxLogged ? shown[..MaxLogged] : shown);
    }

    private void Note(string text) =>
        log!.Write($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c))}");

    /// Nothing of the cookie is left after that, whether the program has read it or not.
    internal static void Give(Stream stream, byte[] input, ConnectTarget target)
    {
        try
        {
            stream.Write(input);
            stream.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* The process has ended, or has to. */ }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(input);
            target.Dispose();
        }
    }

    private Reply Failed(string? detail) => new(isUp ? "disconnected" : "connect_failed", detail, Reason: Reasons.ProgramFailed);

    private Reply Watch(IProgramProcess process, TunnelAdapter adapter, Connections.Connection connection, LineQueue lines, LineReader output)
    {
        var clock = Stopwatch.StartNew();
        var isStarted = false;
        ConnectSettings? settings = null;
        DateTimeOffset? expires = null;
        TimeSpan? lost = null, broken = null;

        while (true)
        {
            var signal = WaitHandle.WaitAny([stopRequested, process.Exited, lines.Ready], isUp ? 500 : 20);
            if (signal == 0) return Stopped;
            // Its last words say why it ended.
            if (signal == 1) output.Finish();

            foreach (var line in lines.Take() ?? throw new ProgramException("it said too much at once"))
            {
                var said = ConnectEvent.Read(line, target.Mask);
                if (said == null) continue;
                if (!isStarted && said is not ConnectEvent.Started) throw new ProgramException("it does not begin with \"started\"");
                if (settings == null && said is ConnectEvent.Reconnecting or ConnectEvent.Reconnected) throw new ProgramException("it reconnects before \"up\"");
                switch (said)
                {
                    case ConnectEvent.Started started:
                        if (isStarted) throw new ProgramException("a second \"started\"");
                        if (started.Contract != ConnectProgram.Contract) throw new ProgramException($"contract {started.Contract}, not {ConnectProgram.Contract}");
                        isStarted = true;
                        break;
                    case ConnectEvent.Up up:
                        if (settings != null) throw new ProgramException("a second \"up\"");
                        settings = up.Settings;
                        if (settings.ExpiresIn is > 0 and var seconds) expires = DateTimeOffset.UtcNow.AddSeconds(seconds);
                        connection.TakeAddress(settings.Assigned, MtuFor(settings.Mtu), target.Server);
                        break;
                    case ConnectEvent.Reconnecting:
                        broken ??= clock.Elapsed;
                        isBroken = true;
                        break;
                    case ConnectEvent.Reconnected again:
                        broken = null;
                        connection.SetMtu(MtuFor(again.Mtu));
                        isBroken = false;
                        break;
                    case ConnectEvent.Ended ended:
                        // The program does not use the cookie before it has seen the key.
                        isCookieKept = settings == null && ended.Why is "certificate" or "no_connection" or "bad_input";
                        Log.Write($"passtunnel-connect.exe: {Shown(ended)}");
                        return Explain(ended);
                }
            }
            if (signal == 1) return Failed($"passtunnel-connect.exe ended with 0x{process.ExitCode:X8}");

            var isThere = settings != null && around.IsUsable(adapter.Luid, settings.Assigned);
            if (isUp)
            {
                // As with OpenVPN: something else has changed the network, and doing it all again could go on for ever.
                if ((isThere ? connection.Missing() : Reasons.RouteLost) is not { } missing) lost = null;
                else if (clock.Elapsed - (lost ??= clock.Elapsed) > LossTimeout) return new Reply("disconnected", Reason: missing);
                if (broken is { } since && clock.Elapsed - since > around.ForReconnect) return new Reply("disconnected", Reason: Reasons.ServerLost);
            }
            else if (isThere)
            {
                var setup = connection.Apply(settings!);
                if (connection.Missing() is { } missing) return new Reply("connect_failed", Reason: missing);
                isUp = true;
                var detail = $"{settings!.Address}; {setup.Summary}";
                Log.Write($"connected: {detail}");
                foreach (var line in setup.Log) Log.Write(line);
                ComeUp(new Reply("connected", detail, SignInSent: true, setup.LeftOut, setup.Tunnel, Expires: expires));
            }
            else if (clock.Elapsed > around.ForConnect) return new Reply("connect_failed", settings == null ? "waiting for the server" : "setting up the adapter", Reason: Reasons.Timeout);
        }
    }

    /// The driver takes up to 9000, but nothing larger than this gets through the internet anyway.
    private static int MtuFor(int mtu) => Math.Min(mtu, 1500);

    /// `why` is the program's, but it can be a newer one.
    private static string Shown(ConnectEvent.Ended ended) => $"{OpenVpnControl.Clean(ended.Why)}{(ended.LoggedOut ? ", logged out" : "")}{(ended.Detail is { } detail ? $", {OpenVpnControl.Clean(detail)}" : "")}";

    private Reply Explain(ConnectEvent.Ended ended)
    {
        var reply = new Reply(isUp ? "disconnected" : "connect_failed", ended.Detail is { } detail ? OpenVpnControl.Clean(detail) : null);
        return ended.Why switch
        {
            "session_refused" => reply with { Reason = Reasons.SessionRefused },
            "server_ended" => reply with { Reason = Reasons.ServerEnded, Server = ended.Server is { } server ? server with { Pin = null } : null },
            "connection_lost" => reply with { Reason = Reasons.ServerLost },
            "no_connection" => reply with { Reason = Reasons.NoConnection },
            "server_refused" => reply with { Reason = Reasons.ServerRefused, Server = ended.Server?.Message is { } words ? new(words) : null },
            "certificate" => reply with { Reason = Reasons.KeyChanged, Server = ended.Server?.Pin is { } pin ? new(Pin: pin) : null },
            "no_adapter" when !isUp => reply with { Code = "adapter_not_usable" },
            "bad_settings" => reply with { Reason = Reasons.BadSettings },
            "settings_changed" => reply with { Reason = Reasons.SettingsChanged },
            "timeout" => reply with { Reason = Reasons.Timeout },
            // Also "requested": nobody has asked it to end.
            _ => Failed(Shown(ended))
        };
    }
}
