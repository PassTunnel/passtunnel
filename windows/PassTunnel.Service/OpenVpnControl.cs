using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// The service's end of OpenVPN's management interface (management-notes.txt): signs in, and learns what happens.
/// The session's thread calls `Handle` with every line OpenVPN sends.
///
/// The service sends something only when OpenVPN is waiting for exactly that. OpenVPN on Windows reads before it writes, and
/// what it reads makes it drop what it has not written yet (manage.c, `management_io` and `man_read`). So a command at another
/// time can cost a message, and OpenVPN sends none twice. Only `signal SIGTERM` can come at any time.
internal sealed partial class OpenVpnControl(Stream stream, Credentials? credentials)
{
    /// The first version that takes a password as Base64.
    private const int RequiredVersion = 6;

    /// What the service wants of the environment OpenVPN would give an `up` script. Of the rest nothing is kept.
    private static readonly string[] Wanted =
    [
        "ifconfig_local", "ifconfig_netmask", "tun_mtu", "trusted_ip", "trusted_ip6", "trusted_port",
        "route_vpn_gateway", "route_net_gateway", "route_redirect_gateway_ipv4", "route_redirect_gateway_ipv6"
    ];

    /// An address, a prefix or a number. Longer values are none of them.
    private const int MaxValue = 64;

    private Dictionary<string, string>? environment;
    private bool hasTooManyRoutes;
    private bool isGreeted, isSetUp, isAskedForSecret, hasSessionToken;
    private volatile bool reachedServer, isEnding;
    private string? restartReason;

    public TunnelAddress? Address { get; private set; }
    public int? Mtu { get; private set; }

    /// Comes with the address. DNS does not (`PushedOptions`).
    public ReportedRoutes? Routes { get; private set; }
    public bool IsCompleted { get; private set; }

    /// How far it got, for people.
    public string Step { get; private set; } = "waiting for the server";

    /// Why OpenVPN says it is ending.
    public string? ExitReason { get; private set; }

    /// Why this connection is over although OpenVPN could try again.
    public string? LostReason { get; private set; }

    /// Whether the server has the sign-in, or may have it. OpenVPN sends it without a word, some time after the server's first
    /// answer (state AUTH). It is certainly not sent only if OpenVPN has ended by itself without such an answer.
    public bool MayHaveSentSignIn => credentials is { IsGiven: true } && (reachedServer || !isEnding);

    [GeneratedRegex(@"\A>INFO:OpenVPN Management Interface Version (\d{1,4}) ")]
    private static partial Regex GreetingPattern();

    /// `route_metric_N` is not used: no two routes of the tunnel are the same, and none is the same as another adapter's.
    [GeneratedRegex(@"\Aroute_(?:(?:network|netmask|gateway)|ipv6_network)_([1-9]\d{0,6})\z")]
    private static partial Regex RoutePattern();

    [GeneratedRegex(@"\A>PASSWORD:Need '([^']*)' ")]
    private static partial Regex NeedPattern();

    [GeneratedRegex(@"\A>PASSWORD:Verification Failed: '([^']*)'(?: \['(.*)'\])?")]
    private static partial Regex FailedPattern();

    /// Notes how far OpenVPN got, for every line and as soon as it arrives, also when the session handles no more of them.
    public void Observe(string line)
    {
        if (line.StartsWith(">STATE:"))
        {
            var state = line.Split(',', 3).ElementAtOrDefault(1);
            if (state == "AUTH") reachedServer = true;
            else if (state == "EXITING") isEnding = true;
        }
        else if (line.StartsWith(">FATAL:")) isEnding = true;
    }

    public void Handle(string line)
    {
        if (!isGreeted)
        {
            var greeting = GreetingPattern().Match(line);
            if (!greeting.Success || int.Parse(greeting.Groups[1].Value) < RequiredVersion)
                throw new RefusedException("openvpn_not_supported", "its management interface is too old");
            // Nothing is sent yet: OpenVPN may be about to say that it waits (`Hold`).
            isGreeted = true;
        }
        else if (line.StartsWith(">PASSWORD:")) Password(line);
        else if (line.StartsWith(">UPDOWN:")) UpDown(line[8..]);
        else if (line.StartsWith(">STATE:")) State(line[7..].Split(','));
        else if (line.StartsWith(">HOLD:")) Hold();
        else if (isAskedForSecret && line.StartsWith("SUCCESS: 'Auth' username entered"))
        {
            isAskedForSecret = false;
            Send(() => credentials!.GiveSecret(stream));
        }
        // The reason of the last try says more than that there are no more servers to try.
        else if (line.StartsWith(">FATAL:"))
            ExitReason = restartReason != null && line.Contains("All connections have been") ? restartReason : Clean(line[7..]);
        // Not repeated: an error can quote the command.
        else if (line.StartsWith("ERROR:")) throw new RefusedException("internal_error", "OpenVPN refused a command");
    }

    /// OpenVPN waits here before it connects, and again before it tries the next server of the profile. A connection that was up
    /// is not made again, and once a server may have a one-time code, no other server gets the chance to.
    private void Hold()
    {
        if (Address != null || (reachedServer && credentials is { IsOneTime: true, IsGiven: true }))
            LostReason = restartReason ?? "unknown";
        else
        {
            // The first time OpenVPN has not done anything yet, so no state is missed.
            var setUp = isSetUp ? "" : $"version {RequiredVersion}\nstate on\n";
            isSetUp = true;
            Send(() => stream.Write(Encoding.ASCII.GetBytes(setUp + "hold release\n")));
        }
    }

    /// Asks OpenVPN to say goodbye to the server and end.
    public void RequestExit() => Send(() => stream.Write("signal SIGTERM\n"u8));

    private static void Send(Action write)
    {
        try { write(); }
        catch (IOException) { /* OpenVPN has ended, and the session notices that by itself. */ }
    }

    private void Password(string line)
    {
        if (NeedPattern().Match(line) is { Success: true } need)
        {
            var what = need.Groups[1].Value;
            if (what != "Auth") throw new RefusedException("credentials_not_supported", Clean(what));
            if (credentials == null) throw new RefusedException("credentials_missing");
            isAskedForSecret = true;
            Send(() => credentials.GiveUsername(stream));
        }
        else if (FailedPattern().Match(line) is { Success: true } failed)
        {
            var refusal = Refusal(failed.Groups[2].Value);
            throw new RefusedException(refusal.Code, refusal.Detail);
        }
        // The token itself is secret and not needed.
        else if (line.StartsWith(">PASSWORD:Auth-Token:")) hasSessionToken = true;
    }

    /// What the server's `AUTH_FAILED` means, from the text after it (OpenVPN's `receive_auth_failed`).
    public Reply Refusal(string reason)
    {
        // `TEMP[backoff 42,advance no]:text`: the server could not check the sign-in.
        if (reason.StartsWith("TEMP"))
        {
            var flags = reason.StartsWith("TEMP[") ? reason.IndexOf(']') : -1;
            return Because("sign_in_unavailable", reason[(flags < 0 ? 4 : flags + 1)..].TrimStart(':'));
        }
        if (reason.StartsWith("SESSION:")) return Because("sign_in_expired", reason[8..]);
        // OpenVPN sends the token instead of the sign-in from the moment it has one.
        if (hasSessionToken) return Because("sign_in_expired", reason);
        // A dynamic challenge carries a state for the next try, not a text for people.
        if (reason.StartsWith("CRV1:")) reason = "the server asks for another step, which is not supported";
        return Because("sign_in_refused", reason);

        static Reply Because(string code, string text) => new(code, text.Length == 0 ? null : Clean(text));
    }

    /// OpenVPN tells what it would tell an `up` script, one variable per line.
    private void UpDown(string text)
    {
        if (text == "UP")
        {
            environment = [];
            hasTooManyRoutes = false;
        }
        else if (environment != null && text == "ENV,END")
        {
            Address = AddressPolicy.Parse(
                environment.GetValueOrDefault("ifconfig_local"), environment.GetValueOrDefault("ifconfig_netmask"));
            Mtu = AddressPolicy.ParseMtu(environment.GetValueOrDefault("tun_mtu"));
            Routes = ReadRoutes(environment);
            environment = null;
        }
        else if (environment != null && text.StartsWith("ENV,") && text.IndexOf('=') is > 4 and var equals
            && text.Length - equals - 1 <= MaxValue)
        {
            var name = text[4..equals];
            var number = RoutePattern().Match(name);
            if (number.Success && int.Parse(number.Groups[1].Value) > RoutePolicy.MaxRoutes) hasTooManyRoutes = true;
            else if (number.Success || Wanted.Contains(name)) environment[name] = text[(equals + 1)..];
        }
    }

    private ReportedRoutes ReadRoutes(Dictionary<string, string> environment)
    {
        if (hasTooManyRoutes) throw new RefusedException("route_not_allowed", $"more than {RoutePolicy.MaxRoutes} routes");
        string? Value(string name) => environment.GetValueOrDefault(name);
        IEnumerable<string> Numbers(string kind) => Enumerable.Range(1, RoutePolicy.MaxRoutes).Select(i => $"{kind}_{i}").Where(environment.ContainsKey);

        IPEndPoint? server = null;
        if ((Ipv4.Parse(Value("trusted_ip")) ?? (IPAddress.TryParse(Value("trusted_ip6"), out var ipv6) ? ipv6 : null)) is { } address
            && ushort.TryParse(Value("trusted_port"), out var port))
            server = new IPEndPoint(address, port);
        return new ReportedRoutes(
            server, Ipv4.Parse(Value("route_vpn_gateway")), Ipv4.Parse(Value("route_net_gateway")),
            // 2 is `block-local`.
            int.TryParse(Value("route_redirect_gateway_ipv4"), out var redirect) ? redirect : 0, Value("route_redirect_gateway_ipv6") != null,
            [.. Numbers("route_network").Select(name => (Value(name), Value(name.Replace("network", "netmask")), Value(name.Replace("network", "gateway"))))],
            [.. Numbers("route_ipv6_network").Select(name => environment[name])]);
    }

    private void State(string[] fields)
    {
        if (fields.Length < 3) return;
        Step = fields[1] switch
        {
            "CONNECTING" or "TCP_CONNECT" or "WAIT" or "RECONNECTING" => "waiting for the server",
            "AUTH" => "signing in",
            "GET_CONFIG" => "waiting for the server's settings",
            "ASSIGN_IP" or "ADD_ROUTES" or "CONNECTED" => "setting up the adapter",
            _ => Step
        };
        if (fields[1] == "CONNECTED")
        {
            // "ROUTE_ERROR" and "ERROR" instead of "SUCCESS" mean that something is missing, and OpenVPN does not say "SUCCESS" later.
            if (fields[2] != "SUCCESS") throw new RefusedException("internal_error", $"OpenVPN is connected, but with {Clean(fields[2])}");
            IsCompleted = true;
        }
        if (fields[1] == "RECONNECTING") restartReason = Clean(fields[2]);
        if (fields[1] == "EXITING") ExitReason ??= Clean(fields[2]);
    }

    /// Text that the server can have a hand in: one line of printable characters, not too long.
    internal static string Clean(string text) =>
        new([.. text.Take(200).Select(c => char.IsControl(c) || char.IsSurrogate(c) ? '?' : c)]);
}

/// What only OpenVPN's log says, and early. Nothing depends on it alone: without these words, a session that comes up at the same time can get in the way of this one.
internal static partial class OpenVpnLines
{
    private const string Time = @"\A\d{4}-\d\d-\d\d \d\d:\d\d:\d\d ";

    [GeneratedRegex(Time + @"(?:TCP/UDP: Preserving recently used remote address: |Attempting to establish TCP connection with |[A-Za-z0-9_-]{1,20} link remote: )\[AF_INET6?\]([0-9A-Fa-f.:]{2,45}):(\d{1,5})\z")]
    private static partial Regex ServerPattern();

    [GeneratedRegex(Time + @"ovpn-dco device \[[^\]]*\] opened\z")]
    private static partial Regex OpenedPattern();

    /// Where it connects to now.
    public static IPEndPoint? ServerIn(string line) =>
        ServerPattern().Match(line) is { Success: true } found && ushort.TryParse(found.Groups[2].Value, out var port) && port != 0
        && (Ipv4.Parse(found.Groups[1].Value) ?? (found.Groups[1].Value.Contains(':') && IPAddress.TryParse(found.Groups[1].Value, out var ipv6) ? ipv6 : null)) is { } address
            ? new(address, port) : null;

    /// The driver has let it into the adapter.
    public static bool HasOpened(string line) => OpenedPattern().IsMatch(line);
}

/// Where openvpn.exe connects to. A port of 127.0.0.1, because OpenVPN on Windows offers nothing better, so anybody on
/// the machine can connect too: only the process this service started is let in.
internal sealed class ManagementListener : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };

    public ManagementListener() => listener.Start();

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// Null when one of `ends` is set first, or OpenVPN does not come.
    public NetworkStream? Accept(Func<IPEndPoint, bool> isOurs, params WaitHandle[] ends)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var hasSaid = false;
        while (DateTime.UtcNow < deadline)
        {
            var isPending = listener.Pending();
            if (WaitHandle.WaitAny(ends, isPending ? 0 : 10) != WaitHandle.WaitTimeout) return null;
            if (!isPending) continue;
            if (AcceptOurs(isOurs) is { } stream) return stream;
            // Once: anybody can connect here as often as they like.
            if (!hasSaid) Log.Write("something other than openvpn.exe connected to its control port and was turned away");
            hasSaid = true;
        }
        return null;
    }

    private NetworkStream? AcceptOurs(Func<IPEndPoint, bool> isOurs)
    {
        Socket? socket = null;
        try
        {
            socket = listener.AcceptSocket();
            if (socket.RemoteEndPoint is IPEndPoint peer && isOurs(peer))
            {
                socket.SendTimeout = 5000;
                var stream = new NetworkStream(socket, ownsSocket: true);
                socket = null;
                listener.Stop();
                return stream;
            }
        }
        catch (SocketException) { /* It is gone again. */ }
        finally { socket?.Dispose(); }
        return null;
    }

    public void Dispose() => listener.Dispose();
}

/// Reads lines on a thread of its own until the other side closes, so that OpenVPN never waits for the service.
internal sealed class LineReader
{
    private readonly Thread thread;

    /// Both are called on the reader's thread. An exception there would end the service, so `onFailure` gets what `onLine` throws, and the next line comes all the same: a program that nobody reads
    /// could not end. What is over `maxLine` bytes of a line is left out.
    public LineReader(Stream stream, Action<string> onLine, Action<Exception> onFailure, int maxLine = 8192)
    {
        thread = new Thread(() =>
        {
            var line = new byte[maxLine];
            var length = 0;
            var buffer = new byte[4096];
            try
            {
                while (stream.Read(buffer) is > 0 and var count)
                    foreach (var value in buffer.AsSpan(0, count))
                    {
                        if (value == '\n')
                        {
                            try { onLine(Encoding.UTF8.GetString(line, 0, length).TrimEnd('\r')); }
                            catch (Exception e) { onFailure(e); }
                            length = 0;
                        }
                        else if (length < maxLine) line[length++] = value;
                    }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { /* The end, too. */ }
        }) { IsBackground = true };
        thread.Start();
    }

    /// Waits until everything was read, after the process has ended.
    public void Finish() => thread.Join(TimeSpan.FromSeconds(2));
}

/// Lines for the session's thread, with something to wait on.
internal sealed class LineQueue
{
    /// In characters, and far more than OpenVPN sends. A process that floods the service must not fill its memory.
    internal const int MaxWaiting = 1024 * 1024;

    private readonly object gate = new();
    private List<string> lines = [];
    private int waiting;
    private bool isOver;
    public AutoResetEvent Ready { get; } = new(false);

    public void Add(string line)
    {
        lock (gate)
        {
            // With something for the string itself, so that empty lines count too.
            if (!isOver) waiting += line.Length + 32;
            if (waiting <= MaxWaiting) lines.Add(line);
            else
            {
                isOver = true;
                lines = [];
            }
        }
        Ready.Set();
    }

    /// What there is now, and no more, so that the session gets to look at other things too. Null once it was too much.
    public List<string>? Take()
    {
        lock (gate)
        {
            if (isOver) return null;
            var taken = lines;
            lines = [];
            waiting = 0;
            return taken;
        }
    }
}

/// What OpenVPN prints, for administrators, without what could hold a secret.
internal sealed partial class OpenVpnLog(Stream file)
{
    private const int MaxLength = 1024 * 1024;

    private const string AuthFailed = "AUTH: Received control message: AUTH_FAILED";

    /// Session tokens, the user name that comes with one, and the state of a dynamic challenge.
    [GeneratedRegex(@"(?<=auth-token(?:-user)? )[^,']+|(?<=SESS_ID_)[^,' ]+|(?<=CRV1:).*")]
    private static partial Regex SecretPattern();

    /// The writer's own encoding would throw at half of a surrogate pair.
    private readonly StreamWriter writer = new(file, new UTF8Encoding(false)) { AutoFlush = true };
    private int length;

    /// <exception cref="RefusedException">The setup has it open, and stops the service now.</exception>
    public static OpenVpnLog Open(string path) => new(Shared(path, FileMode.Create));

    /// Sessions share it with each other, and with whoever reads. The setup shares it with no program that writes.
    internal static FileStream Shared(string path, FileMode mode)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        try { return new(path, mode, FileAccess.Write, FileShare.ReadWrite); }
        catch (IOException e) when (e.HResult == sharingViolation)
        {
            Log.Write("openvpn.log is held by the setup, so nobody connects now");
            throw new RefusedException(UpdateCodes.Updating);
        }
    }

    /// What came with the server's refusal, or null without one. The management interface says it too, unless it broke off first.
    public string? Refusal { get; private set; }

    public void Write(string line)
    {
        lock (writer)
        {
            if (line.IndexOf(AuthFailed) is >= 0 and var at) Refusal = line[(at + AuthFailed.Length)..].TrimStart(',');
            // OpenVPN repeats the commands it gets, with the user name.
            if (line.Contains("MANAGEMENT: CMD ") || length > MaxLength || !writer.BaseStream.CanWrite) return;
            line = SecretPattern().Replace(line, "[removed]");
            length += line.Length + 1;
            try { writer.Write(line + "\n"); }
            catch (IOException) { /* A log that cannot be written must not end a session. */ }
        }
    }

    public void Close()
    {
        lock (writer) writer.BaseStream.Dispose();
    }
}
