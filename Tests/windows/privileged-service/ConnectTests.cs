using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// passtunnel-connect.exe against the ocserv of Tests/windows/connect/ocserv.sh, for run-connect-tests.ps1. It runs as SYSTEM, starts the program as the
/// service starts openvpn.exe, and sets the network from what the program reports and from nothing else.
internal static class ConnectTests
{
    private const string Host = "vpn.example.com", Page = "http://10.212.0.80/", Inside = "intranet.corp.example.com";
    private const int Plain = 4431, Full = 4433, SessionLimit = 4435, IdleLimit = 4436;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.Zero }) { Timeout = TimeSpan.FromSeconds(3) };
    // Only for the tests' own switches.
    private static readonly HttpClient Control = new(new SocketsHttpHandler { UseProxy = false, SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true } });
    private static readonly List<string> Failures = [];
    private static string program = "", server = "", pin = "", output = "";
    private static TunnelAdapter tap = null!;

    private static void Say(string text)
    {
        Console.WriteLine(text);
        File.AppendAllText(output, text + "\n");
    }

    private static void Step(string title, Func<string> body)
    {
        var clock = Stopwatch.StartNew();
        try { Say($"PASS {title}: {body()} ({clock.Elapsed.TotalSeconds:0.0} s)"); }
        catch (Exception e)
        {
            Failures.Add(title);
            Say($"FAIL {title}: {e.GetType().Name} {e.Message} ({clock.Elapsed.TotalSeconds:0.0} s)");
        }
    }

    private static void Expect(bool holds, string what)
    {
        if (!holds) throw new InvalidOperationException(what);
    }

    /// <param name="args">"adapter" or "tunnels", the program, the server's address and key, and the file for the results.</param>
    public static int Run(string[] args)
    {
        (program, server, pin, output) = (args[1], args[2], args[3], args[4]);
        Say($"runs as {WindowsIdentity.GetCurrent().Name}");
        var found = NetworkInterface.GetAllNetworkInterfaces().First(a => a.Name == "PassTunnel TAP");
        var id = Guid.Parse(found.Id);
        Win32.Check(Native.ConvertInterfaceGuidToLuid(ref id, out var luid));
        tap = new TunnelAdapter(luid, id);
        if (args[0] == "adapter") Step("only the service's programs may open the adapter", () => { SetAccess("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;LS)"); return found.Description; });
        else Tunnels();
        Say(Failures.Count == 0 ? "all steps passed" : $"{Failures.Count} steps failed: {string.Join(", ", Failures)}");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static void Tunnels()
    {
        Step("split tunnel, split DNS, DTLS", () => Session("yes"));
        Step("TLS alone", () => Session("no"));
        Step("the cookie of a session that was ended", () =>
        {
            var cookie = SignIn(Plain);
            using (var tunnel = new Tunnel(cookie, Plain))
            {
                tunnel.SetUp();
                tunnel.Finish();
            }
            using var again = new Tunnel(cookie, Plain);
            return again.End("session_refused", 20);
        });
        Step("everything into the tunnel", () =>
        {
            using var tunnel = new Tunnel(SignIn(Full), Full);
            var up = tunnel.SetUp("10.212.0.80/32");
            Expect(up.GetProperty("full").GetBoolean() && up.GetProperty("all_names").GetBoolean(), up.GetRawText());
            return $"{up.GetRawText()}; {tunnel.Finish()}";
        });
        Step("DTLS goes silent and comes back", () =>
        {
            using var tunnel = new Tunnel(SignIn(Plain), Plain);
            Expect(tunnel.SetUp().GetProperty("udp").GetBoolean(), "no DTLS");
            Switch("do/silence");
            string back;
            try
            {
                var clock = Stopwatch.StartNew();
                tunnel.WaitFor("transport", 100);
                WaitForPage(30);
                back = $"over TLS after {clock.Elapsed.TotalSeconds:0} s";
            }
            finally { Switch("do/sound"); }
            var again = Stopwatch.StartNew();
            Expect(tunnel.WaitFor("transport", 100, 2).GetProperty("udp").GetBoolean(), "not back");
            return $"{back}, over DTLS again {again.Elapsed.TotalSeconds:0} s after that; {tunnel.Finish()}";
        });
        Step("cut, and taken up again", () =>
        {
            using var tunnel = new Tunnel(SignIn(Plain), Plain);
            tunnel.SetUp();
            Switch("do/cut/plain");
            tunnel.WaitFor("reconnecting", 20);
            var end = tunnel.WaitFor("reconnected", 60).GetRawText();
            WaitForPage(20);
            return $"{end}; {tunnel.Finish()}";
        });
        Step("an administrator ends the session", () =>
        {
            using var tunnel = new Tunnel(SignIn(Plain), Plain);
            tunnel.SetUp();
            Switch("do/kick/plain");
            return tunnel.End("server_ended", 30);
        });
        Step("the server ends an idle session", () =>
        {
            using var tunnel = new Tunnel(SignIn(IdleLimit), IdleLimit);
            tunnel.WaitFor("up", 60);
            return $"idle {tunnel.WaitFor("up", 1).GetProperty("idle")}; {tunnel.End("server_ended", 90, "limit", "idle")}";
        });
        Step("the server ends a session after its time", () =>
        {
            using var tunnel = new Tunnel(SignIn(SessionLimit), SessionLimit);
            var up = tunnel.SetUp();
            for (var i = 0; i < 80 && !tunnel.HasEnded; i++)
            {
                try { Http.GetStringAsync(Page).Wait(); } catch (AggregateException) { }
                Thread.Sleep(1000);
            }
            return $"expires {up.GetProperty("expires")}; {tunnel.End("server_ended", 10, "limit", "session")}";
        });
        Step("stopped while it connects", () =>
        {
            using var tunnel = new Tunnel(SignIn(Plain), Plain);
            Thread.Sleep(50);
            return tunnel.Stop();
        });
        Step("the program is killed", () =>
        {
            var cookie = SignIn(Plain);
            using (var tunnel = new Tunnel(cookie, Plain))
            {
                tunnel.SetUp();
                tunnel.Kill();
            }
            using var again = new Tunnel(cookie, Plain);
            again.SetUp();
            return $"the session could be taken up again; {again.Finish()}";
        });
        // The last one, because the server is gone after it.
        Step("the server is gone", () =>
        {
            using var tunnel = new Tunnel(SignIn(Plain), Plain);
            tunnel.SetUp();
            Switch("do/stop/plain");
            tunnel.WaitFor("reconnecting", 100);
            return tunnel.End("connection_lost", 110);
        });
    }

    private static string Session(string udp)
    {
        using var tunnel = new Tunnel(SignIn(Plain), Plain, udp);
        var up = tunnel.SetUp();
        Expect(up.GetProperty("udp").GetBoolean() == (udp == "yes") && up.GetProperty("dtls").ValueKind == (udp == "yes" ? JsonValueKind.String : JsonValueKind.Null), up.GetRawText());
        Expect(up.GetProperty("include")[0].GetString() == "10.212.0.0/16" && up.GetProperty("exclude")[0].GetString() == "10.212.99.0/24" && !up.GetProperty("full").GetBoolean()
            && up.GetProperty("names")[0].GetString() == "corp.example.com" && up.GetProperty("banner").GetString() == "Welcome to Acme", up.GetRawText());
        Expect(Switch("do/users/plain").Contains("alice"), "the server knows nothing of it");
        var clock = Stopwatch.StartNew();
        using var large = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var size = large.GetByteArrayAsync(Page + "large").Result.Length;
        var speed = size * 8 / 1e6 / clock.Elapsed.TotalSeconds;
        var name = Dns.GetHostAddresses(Inside).Single().ToString();
        Expect(name == "10.212.0.80", name);
        var end = tunnel.Finish();
        Thread.Sleep(500);
        Expect(!Switch("do/users/plain").Contains("alice"), "the server still has the session");
        return $"{up.GetRawText()}, {size} bytes at {speed:0} Mbit/s, the name leads to {name}; {end}, and the server has no session any more";
    }

    private static string SignIn(int port)
    {
        using var child = new ChildProcess(program, ["signin"]);
        child.Input.Write(Encoding.UTF8.GetBytes($"protocol=anyconnect\nhost={Host}\nport={port}\nusername=alice\npassword=example-password\npin={pin}\n\n"));
        child.Input.Flush();
        using var reader = new StreamReader(child.Output);
        var last = "";
        while (reader.ReadLine() is { } line)
        {
            var parsed = JsonDocument.Parse(line).RootElement;
            if (parsed.TryGetProperty("event", out var what) && what.GetString() == "signed_in") return parsed.GetProperty("cookie").GetString()!;
            last = line;
        }
        throw new InvalidOperationException($"no sign-in: {last}");
    }

    private static string Switch(string path) => Control.GetStringAsync($"https://{server}:10443/{path}").Result;

    private static void WaitForPage(int seconds)
    {
        var clock = Stopwatch.StartNew();
        for (;;)
        {
            try
            {
                var page = Http.GetStringAsync(Page).Result;
                Expect(page.StartsWith("source=10.211."), page);
                return;
            }
            catch (AggregateException) when (clock.Elapsed.TotalSeconds < seconds) { Thread.Sleep(300); }
        }
    }

    private static void ExpectNothingLeft()
    {
        try { Http.GetStringAsync(Page).Wait(); }
        catch (AggregateException) { return; }
        throw new InvalidOperationException("the page still answers");
    }

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(SafeHandle handle, uint what, IntPtr descriptor);

    private static void SetAccess(string list)
    {
        const uint writeAccess = 0x40000, accessList = 4;
        Win32.Check(Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(list, 1, out var descriptor, IntPtr.Zero));
        try
        {
            using var handle = Win32.CreateFileW($@"\\.\Global\{tap.Id.ToString("B").ToUpperInvariant()}.tap", writeAccess, 0, IntPtr.Zero, 3, 0x40000004, IntPtr.Zero);
            Win32.Check(!handle.IsInvalid);
            Win32.Check(SetKernelObjectSecurity(handle, accessList, descriptor));
        }
        finally { Native.LocalFree(descriptor); }
    }

    /// The program with one tunnel, and what the service would do for it.
    private sealed class Tunnel : IDisposable
    {
        private readonly ChildProcess child;
        private readonly List<JsonElement> events = [];
        private readonly List<string> log = [];
        private readonly Stack<Change> changes = new();
        private readonly WindowsNetwork network = new();
        private readonly string secret;
        private bool hasEnded, isKilled;

        public Tunnel(string cookie, int port, string udp = "yes")
        {
            secret = cookie;
            child = new ChildProcess(program, ["tunnel"]);
            child.Input.Write(Encoding.UTF8.GetBytes(
                $"protocol=anyconnect\nhost={Host}\nport={port}\naddress={server}\npin={pin}\ncookie={cookie}\nadapter=PassTunnel TAP\nudp={udp}\n\n"));
            child.Input.Flush();
            new Thread(Read) { IsBackground = true }.Start();
        }

        public bool HasEnded { get { lock (events) return hasEnded; } }

        private void Read()
        {
            using var reader = new StreamReader(child.Output);
            try
            {
                while (reader.ReadLine() is { } line)
                    lock (events)
                    {
                        if (line.Contains(secret)) log.Add("THE COOKIE");
                        var parsed = JsonDocument.Parse(line).RootElement;
                        if (parsed.TryGetProperty("log", out var text)) log.Add(text.GetString()!);
                        else events.Add(parsed);
                        Monitor.PulseAll(events);
                    }
            }
            catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException) { lock (events) log.Add(e.Message); }
            lock (events)
            {
                hasEnded = true;
                Monitor.PulseAll(events);
            }
        }

        public JsonElement WaitFor(string what, int seconds, int count = 1)
        {
            var clock = Stopwatch.StartNew();
            lock (events)
                for (;;)
                {
                    var found = events.Where(e => e.GetProperty("event").GetString() == what).ToArray();
                    if (found.Length >= count) return found[count - 1];
                    var left = seconds * 1000 - (int)clock.ElapsedMilliseconds;
                    if (hasEnded || left <= 0)
                        throw new InvalidOperationException($"no {what}; events {string.Join(' ', events)}; log {string.Join(" | ", log.TakeLast(12))}");
                    Monitor.Wait(events, left);
                }
        }

        private void Apply(Change change)
        {
            Expect(network.Apply(change), $"{change} is there already");
            changes.Push(change);
        }

        /// The address, the routes and the names, from the report alone. `instead` is for a full tunnel, which would cut the runner off.
        public JsonElement SetUp(string? instead = null)
        {
            var up = WaitFor("up", 60);
            Apply(new AddressChange(tap.Luid, up.GetProperty("address").GetString()!, 32));
            IpHelper.SetMtu(tap.Luid, up.GetProperty("mtu").GetInt32());
            foreach (var route in instead is null ? up.GetProperty("include").EnumerateArray().Select(route => route.GetString()!) : [instead])
                Apply(new RouteChange(tap.Luid, route, "0.0.0.0"));
            var names = up.GetProperty("names").EnumerateArray().Select(name => "." + name.GetString()).ToArray();
            if (names.Length > 0) Apply(NameResolution.NewRule(names, up.GetProperty("dns")[0].GetString()!));
            WaitForPage(20);
            return up;
        }

        private void Undo()
        {
            while (changes.TryPop(out var change)) network.Undo(change);
        }

        /// The program ends by itself.
        public string End(string why, int seconds, string? field = null, string? value = null)
        {
            var ended = WaitFor("ended", seconds);
            Expect(ended.GetProperty("why").GetString() == why && (field is null || ended.GetProperty(field).GetString() == value), ended.GetRawText());
            return Leave(ended, why == "requested" ? 0u : 1u);
        }

        /// The end that the service asks for: the end of standard input.
        public string Stop()
        {
            var clock = Stopwatch.StartNew();
            child.Input.Dispose();
            Expect(child.Exited.WaitOne(6000), "the process stays");
            var time = clock.ElapsedMilliseconds;
            Expect(time < 1500, $"stopping took {time} ms");
            return $"stopped in {time} ms, {End("requested", 1)}";
        }

        public string Finish()
        {
            var text = Stop();
            Expect(WaitFor("ended", 1).GetProperty("logged_out").GetBoolean(), "not logged out");
            return text;
        }

        private string Leave(JsonElement ended, uint code)
        {
            Expect(child.Exited.WaitOne(5000), "the process stays");
            Expect(child.ExitCode == code, $"exit code {child.ExitCode}");
            Undo();
            ExpectNothingLeft();
            lock (events) Expect(!log.Contains("THE COOKIE"), "the cookie was printed");
            return ended.GetRawText();
        }

        public void Kill()
        {
            child.Dispose();
            isKilled = true;
            Undo();
            ExpectNothingLeft();
        }

        public void Dispose()
        {
            Undo();
            if (!isKilled) child.Dispose();
        }
    }
}
