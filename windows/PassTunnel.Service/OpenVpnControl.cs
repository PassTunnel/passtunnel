using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// The service's end of OpenVPN's management interface (management-notes.txt): signs in, and learns what happens.
/// The session's thread calls `Handle` with every line OpenVPN sends.
internal sealed partial class OpenVpnControl(Stream stream, Credentials? credentials)
{
    /// The first version that takes a password as Base64.
    private const int RequiredVersion = 6;

    private Dictionary<string, string>? environment;
    private bool isGreeted;

    public TunnelAddress? Address { get; private set; }
    public int? Mtu { get; private set; }
    public bool IsCompleted { get; private set; }

    /// Why OpenVPN says it is ending.
    public string? ExitReason { get; private set; }

    [GeneratedRegex(@"\A>INFO:OpenVPN Management Interface Version (\d{1,4}) ")]
    private static partial Regex GreetingPattern();

    [GeneratedRegex(@"\A>PASSWORD:Need '([^']*)' ")]
    private static partial Regex NeedPattern();

    [GeneratedRegex(@"\A>PASSWORD:Verification Failed: '([^']*)'(?: \['(.*)'\])?")]
    private static partial Regex FailedPattern();

    public void Handle(string line)
    {
        if (!isGreeted)
        {
            var greeting = GreetingPattern().Match(line);
            if (!greeting.Success || int.Parse(greeting.Groups[1].Value) < RequiredVersion)
                throw new RefusedException("openvpn_not_supported", "its management interface is too old");
            isGreeted = true;
            // OpenVPN waits for the last of these before it does anything, so no message is missed.
            Send(() => stream.Write(Encoding.ASCII.GetBytes($"version {RequiredVersion}\nstate on\nhold release\n")));
        }
        else if (line.StartsWith(">PASSWORD:")) Password(line);
        else if (line.StartsWith(">UPDOWN:")) UpDown(line[8..]);
        else if (line.StartsWith(">STATE:")) State(line[7..].Split(','));
        else if (line.StartsWith(">FATAL:")) ExitReason = Clean(line[7..]);
        // Not repeated: an error can quote the command.
        else if (line.StartsWith("ERROR:")) throw new RefusedException("internal_error", "OpenVPN refused a command");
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
            Send(() => credentials.Answer(stream));
        }
        else if (FailedPattern().Match(line) is { Success: true } failed)
        {
            var reason = failed.Groups[2].Value;
            // A dynamic challenge carries a state for the next try, not a text for people.
            if (reason.StartsWith("CRV1:")) reason = "the server asks for another step, which is not supported";
            throw new RefusedException("sign_in_refused", reason.Length == 0 ? null : Clean(reason));
        }
        // Everything else, such as `Auth-Token:`, is secret and not needed.
    }

    /// OpenVPN tells what it would tell an `up` script, one variable per line.
    private void UpDown(string text)
    {
        if (text == "UP") environment = [];
        else if (environment != null && text == "ENV,END")
        {
            Address = AddressPolicy.Parse(
                environment.GetValueOrDefault("ifconfig_local"), environment.GetValueOrDefault("ifconfig_netmask"));
            Mtu = AddressPolicy.ParseMtu(environment.GetValueOrDefault("tun_mtu"));
            environment = null;
        }
        else if (environment != null && text.StartsWith("ENV,") && text.IndexOf('=') is > 4 and var equals)
            environment[text[4..equals]] = text[(equals + 1)..];
    }

    private void State(string[] fields)
    {
        if (fields.Length < 3) return;
        // "ROUTE_ERROR" and "ERROR" instead of "SUCCESS" mean that something is missing.
        if (fields[1] == "CONNECTED" && fields[2] == "SUCCESS") IsCompleted = true;
        if (fields[1] == "EXITING") ExitReason ??= Clean(fields[2]);
    }

    /// Text that the server can have a hand in: one line of printable characters, not too long.
    internal static string Clean(string text) =>
        new([.. text.Take(200).Select(c => char.IsControl(c) || char.IsSurrogate(c) ? '?' : c)]);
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
        while (DateTime.UtcNow < deadline)
        {
            if (!listener.Pending())
            {
                if (WaitHandle.WaitAny(ends, 10) != WaitHandle.WaitTimeout) return null;
                continue;
            }
            var socket = listener.AcceptSocket();
            if (isOurs((IPEndPoint)socket.RemoteEndPoint!))
            {
                listener.Stop();
                socket.SendTimeout = 5000;
                return new NetworkStream(socket, ownsSocket: true);
            }
            socket.Dispose();
        }
        return null;
    }

    public void Dispose() => listener.Dispose();
}

/// Reads lines on a thread of its own until the other side closes, so that OpenVPN never waits for the service.
internal sealed class LineReader
{
    private const int MaxLine = 8192;
    private readonly Thread thread;

    /// `onLine` is called on the reader's thread. What is over 8 KiB of a line is left out.
    public LineReader(Stream stream, Action<string> onLine)
    {
        thread = new Thread(() =>
        {
            var line = new byte[MaxLine];
            var length = 0;
            var buffer = new byte[4096];
            try
            {
                while (stream.Read(buffer) is > 0 and var count)
                    foreach (var value in buffer.AsSpan(0, count))
                    {
                        if (value == '\n')
                        {
                            onLine(Encoding.UTF8.GetString(line, 0, length).TrimEnd('\r'));
                            length = 0;
                        }
                        else if (length < MaxLine) line[length++] = value;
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
    /// Far more than a session has. A process that floods the service must not fill its memory.
    private const int MaxWaiting = 10_000;

    private readonly ConcurrentQueue<string> lines = new();
    public AutoResetEvent Ready { get; } = new(false);

    public void Add(string line)
    {
        if (lines.Count < MaxWaiting) lines.Enqueue(line);
        Ready.Set();
    }

    public IEnumerable<string> Take()
    {
        while (lines.TryDequeue(out var line)) yield return line;
    }
}

/// What OpenVPN prints, for administrators, without what could hold a secret.
internal sealed class OpenVpnLog(string path)
{
    private const int MaxLength = 1024 * 1024;

    // OpenVPN sends the user name and password right after the TLS handshake (`VPNLog.credentialsSent` in Swift).
    private static readonly string[] SentMarkers = ["Control Channel: ", "Peer Connection Initiated"];

    private readonly StreamWriter writer = new(path, append: false) { AutoFlush = true };
    private int length;

    public bool ReachedSignIn { get; private set; }

    /// Also said on the management interface, unless that broke off first.
    public bool SignInRefused { get; private set; }

    public void Write(string line)
    {
        lock (writer)
        {
            if (SentMarkers.Any(line.Contains)) ReachedSignIn = true;
            if (line.Contains("AUTH: Received control message: AUTH_FAILED")) ReachedSignIn = SignInRefused = true;
            // OpenVPN repeats the commands it gets, with the user name.
            if (line.Contains("MANAGEMENT: CMD ") || length > MaxLength || !writer.BaseStream.CanWrite) return;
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
