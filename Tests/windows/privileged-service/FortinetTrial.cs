using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// The trial of Tests/windows/run-fortinet-trial.ps1: a FortiGate tunnel with the service's own parts. It runs as SYSTEM, as the service would, and starts
/// host.exe, the program around openconnect, as the service starts openvpn.exe.
internal static class FortinetTrial
{
    private const string Page = "http://10.99.0.1:18080/", Name = "vpn.example.com";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.Zero }) { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly List<string> Failures = [];
    private static string folder = "", server = "", password = "", pin = "", token = "", output = "";
    private static TunnelAdapter tap = null!;
    private static int code = 200000;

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

    /// <param name="args">The folder of host.exe, the server's address, a file with the password, the pin, the page's token and the two cookies, and the file for results.</param>
    public static int Run(string[] args)
    {
        (folder, server, output) = (args[0], args[1], args[3]);
        var given = File.ReadAllLines(args[2]);
        (password, pin, token) = (given[0], given[1], given[2]);
        Say($"runs as {WindowsIdentity.GetCurrent().Name}");
        Step("the tap adapter that tapctl made", () =>
        {
            var found = NetworkInterface.GetAllNetworkInterfaces().First(a => a.Name == "PassTunnel TAP");
            var id = Guid.Parse(found.Id);
            Win32.Check(Native.ConvertInterfaceGuidToLuid(ref id, out var luid));
            tap = new TunnelAdapter(luid, id);
            return $"{found.Description}, {found.OperationalStatus}";
        });
        if (tap is null) return 1;
        Step("who may open it, before and after the service gives it an access list", () =>
        {
            var before = (Everybody: OpenAsAnother(), Service: OpenAsLocalService());
            SetAccess("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;LS)");
            var after = (Everybody: OpenAsAnother(), Service: OpenAsLocalService());
            Expect(before.Service == 0 && after.Service == 0 && after.Everybody == 5, $"before {before}, after {after}");
            return $"error for another account, and for LOCAL SERVICE: before {before}, after {after}";
        });
        Step("password alone, signed in by a standard user", () => Session(given[3], [], dtls: false));
        Step("password and code, signed in by a standard user", () => Session(given[4], [], dtls: false));
        Step("DTLS", () => { Switch("on/dtls"); return Session(SignIn("alice"), [], dtls: true); });
        Step("the server offers DTLS, but we do not want it", () => Session(SignIn("alice"), ["no-dtls"], dtls: false));
        Step("DTLS goes silent in the middle", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), []);
            tunnel.SetUp();
            var clock = Stopwatch.StartNew();
            Switch("on/cut-dtls");
            try { return $"{WaitForPage(90)}, the page is back after {clock.Elapsed.TotalSeconds:0} s; {tunnel.Finish()}"; }
            finally { Switch("off/cut-dtls"); }
        });
        Switch("off/dtls");
        Step("the connection is cut, and comes back by itself", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), []);
            tunnel.SetUp();
            Switch("on/cut");
            tunnel.WaitFor("reconnected", 30);
            return $"{WaitForPage(20)}; {tunnel.Finish()}";
        });
        Step("after a cut the server gives another address", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), []);
            tunnel.SetUp();
            Switch("address/10.91.0.9");
            try
            {
                Switch("on/cut");
                return $"openconnect ends it: {tunnel.WaitFor("ended", 30).GetRawText()}, {tunnel.Log("different")}";
            }
            finally { Switch("address/10.91.0.2"); }
        });
        Step("after a cut the server gives other routes", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), []);
            tunnel.SetUp();
            Switch("on/full");
            try
            {
                Switch("on/cut");
                tunnel.WaitFor("settings_changed", 30);
                return $"host.exe notices; {tunnel.Finish()}";
            }
            finally { Switch("off/full"); }
        });
        Step("after a cut the server wants a new sign-in", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), []);
            tunnel.SetUp();
            Switch("on/no-reconnect");
            try
            {
                Switch("on/cut");
                return tunnel.WaitFor("ended", 60).GetRawText();
            }
            finally { Switch("off/no-reconnect"); }
        });
        Step("no split routes, so everything into the tunnel", () =>
        {
            Switch("on/full");
            try
            {
                using var tunnel = new Tunnel(SignIn("alice"), []);
                var up = tunnel.WaitFor("up", 30);
                Expect(up.GetProperty("include").GetArrayLength() == 0, up.GetRawText());
                return $"reported as {up.GetRawText()}; {tunnel.Finish()}";
            }
            finally { Switch("off/full"); }
        });
        Step("host.exe is killed", () =>
        {
            var cookie = SignIn("alice");
            using (var tunnel = new Tunnel(cookie, []))
            {
                tunnel.SetUp();
                tunnel.Kill();
            }
            ExpectNothingLeft();
            // The server did not hear of it, so the session lives on, and could be taken up again.
            using var again = new Tunnel(cookie, []);
            again.SetUp();
            return $"nothing left on Windows, the session could be taken up again; {again.Finish()}";
        });
        Step("a cookie that was logged out", () =>
        {
            var cookie = SignIn("alice");
            using (var tunnel = new Tunnel(cookie, []))
            {
                tunnel.SetUp();
                tunnel.Finish();
            }
            using var again = new Tunnel(cookie, []);
            return again.WaitFor("ended", 30).GetRawText();
        });
        Step("another key than the pinned one", () =>
        {
            using var tunnel = new Tunnel("SVPNCOOKIE=never-sent", [], "pin-sha256:" + Convert.ToBase64String(new byte[32]));
            return $"{tunnel.WaitFor("certificate_changed", 30).GetRawText()}, {tunnel.WaitFor("ended", 30).GetRawText()}";
        });
        Step("only the start of the pin", () =>
        {
            using var tunnel = new Tunnel("SVPNCOOKIE=never-sent", [], pin[..30]);
            return tunnel.WaitFor("certificate_changed", 30).GetRawText();
        });
        Step("Wintun as LOCAL SERVICE", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), [], adapter: "PassTunnel Wintun 2");
            return $"does not work, as expected: {tunnel.WaitFor("ended", 30).GetRawText()}; {tunnel.Log("intun")}";
        });
        Step("Wintun as SYSTEM", () =>
        {
            using var tunnel = new Tunnel(SignIn("alice"), [], adapter: "PassTunnel Wintun 3", asSystem: true);
            tunnel.WaitFor("up", 60);
            var found = NetworkInterface.GetAllNetworkInterfaces().First(a => a.Name == "PassTunnel Wintun 3");
            var id = Guid.Parse(found.Id);
            Win32.Check(Native.ConvertInterfaceGuidToLuid(ref id, out var luid));
            tunnel.SetUp(new TunnelAdapter(luid, id));
            var end = tunnel.Finish();
            Expect(NetworkInterface.GetAllNetworkInterfaces().All(a => a.Name != "PassTunnel Wintun 3"), "the adapter is still there");
            return $"{found.Description}, gone after the end; {end}";
        });
        Say(Failures.Count == 0 ? "all steps passed" : $"{Failures.Count} steps failed: {string.Join(", ", Failures)}");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static string Session(string cookie, string[] options, bool dtls)
    {
        using var tunnel = new Tunnel(cookie, options);
        var up = tunnel.SetUp();
        Expect(up.GetProperty("dtls").ValueKind == JsonValueKind.String == dtls, $"DTLS expected: {dtls}");
        var clock = Stopwatch.StartNew();
        using var large = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var size = large.GetByteArrayAsync(Page + "large").Result.Length;
        var speed = size * 8 / 1e6 / clock.Elapsed.TotalSeconds;
        var name = Dns.GetHostAddresses("intranet.corp.example").Single().ToString();
        Expect(name == "10.99.0.1", name);
        var beside = "";
        if (NetworkInterface.GetAllNetworkInterfaces().Any(a => a.GetIPProperties().UnicastAddresses.Any(u => u.Address.ToString().StartsWith("10.77.0."))))
        {
            using var ping = new Ping();
            beside = $", OpenVPN beside it: {ping.Send("10.77.0.1", 3000).Status}";
        }
        return $"{up.GetRawText()}, {size} bytes at {speed:0} Mbit/s, name {name}{beside}; {tunnel.Finish()}";
    }

    /// The sign-in as a program with few rights. The two that a standard user makes come from the script.
    private static string SignIn(string user)
    {
        using var child = new ChildProcess(Path.Combine(folder, "host.exe"), ["signin", $"https://{Name}:10443/", pin]);
        child.Input.Write(Encoding.UTF8.GetBytes($"{user}\n{password}\n{code++}\n"));
        child.Input.Flush();
        using var reader = new StreamReader(child.Output);
        while (reader.ReadLine() is { } line)
        {
            var parsed = JsonDocument.Parse(line).RootElement;
            if (parsed.TryGetProperty("event", out var what) && what.GetString() == "signed_in") return parsed.GetProperty("cookie").GetString()!;
        }
        throw new InvalidOperationException("no sign-in");
    }

    private static string Switch(string path) => Http.GetStringAsync($"http://{server}:10444/{path}").Result;

    private static string WaitForPage(int seconds)
    {
        var clock = Stopwatch.StartNew();
        for (;;)
        {
            try
            {
                var page = Http.GetStringAsync(Page).Result;
                Expect(page == $"token={token};source=10.91.0.2", page);
                return "the page answers through the tunnel";
            }
            catch (AggregateException) when (clock.Elapsed.TotalSeconds < seconds) { Thread.Sleep(300); }
        }
    }

    private static void ExpectNothingLeft()
    {
        Expect(IpHelper.Routes().All(route => route.Adapter != tap.Luid || route.Prefix.BaseAddress.ToString() is not ("10.99.0.0" or "198.51.100.7")), "a route is left");
        try { Http.GetStringAsync(Page).Wait(); }
        catch (AggregateException) { return; }
        throw new InvalidOperationException("the page still answers");
    }

    // The device of the tap adapter.

    private static string DevicePath => $@"\\.\Global\{tap.Id.ToString("B").ToUpperInvariant()}.tap";

    private static int Open()
    {
        using var handle = Win32.CreateFileW(DevicePath, 0xC0000000, 0, IntPtr.Zero, 3, 0x40000004, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    private static int OpenAsLocalService()
    {
        using var rights = LowRights.CreateToken();
        return WindowsIdentity.RunImpersonated(rights, Open);
    }

    /// As NETWORK SERVICE with few rights: it is in Users and Everyone, and in nothing that the access list names.
    private static int OpenAsAnother()
    {
        Win32.Check(Native.LogonUserW("NetworkService", "NT AUTHORITY", null, 5, 0, out var account));
        using (account) return WindowsIdentity.RunImpersonated(account, Open);
    }

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(SafeHandle handle, uint what, IntPtr descriptor);

    private static void SetAccess(string list)
    {
        const uint writeAccess = 0x40000, accessList = 4;
        Win32.Check(Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(list, 1, out var descriptor, IntPtr.Zero));
        try
        {
            using var handle = Win32.CreateFileW(DevicePath, writeAccess, 0, IntPtr.Zero, 3, 0x40000004, IntPtr.Zero);
            Win32.Check(!handle.IsInvalid);
            Win32.Check(SetKernelObjectSecurity(handle, accessList, descriptor));
        }
        finally { Native.LocalFree(descriptor); }
    }

    /// host.exe with one tunnel, and what the service would do for it.
    private sealed class Tunnel : IDisposable
    {
        private readonly ChildProcess? child;
        private readonly Process? process;
        private readonly Stream input;
        private readonly List<JsonElement> events = [];
        private readonly List<string> log = [];
        private readonly Stack<Change> changes = new();
        private readonly WindowsNetwork network = new();
        private readonly string secret;
        private bool hasEnded, isKilled;

        public Tunnel(string cookie, string[] options, string? expected = null, string adapter = "PassTunnel TAP", bool asSystem = false)
        {
            secret = cookie[(cookie.IndexOf('=') + 1)..];
            string[] arguments = ["tunnel", Name, "10443", server, expected ?? pin, adapter, .. options];
            var program = Path.Combine(folder, "host.exe");
            Stream result;
            if (asSystem)
            {
                process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
                (input, result) = (process.StandardInput.BaseStream, process.StandardOutput.BaseStream);
            }
            else
            {
                child = new ChildProcess(program, arguments);
                (input, result) = (child.Input, child.Output);
            }
            input.Write(Encoding.UTF8.GetBytes(cookie + "\n"));
            input.Flush();
            new Thread(() => Read(result)) { IsBackground = true }.Start();
        }

        private void Read(Stream result)
        {
            using var reader = new StreamReader(result);
            try
            {
                while (reader.ReadLine() is { } line)
                    lock (events)
                    {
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

        public JsonElement WaitFor(string what, int seconds)
        {
            var clock = Stopwatch.StartNew();
            lock (events)
                for (;;)
                {
                    if (events.Where(e => e.GetProperty("event").GetString() == what).Select(e => (JsonElement?)e).FirstOrDefault() is { } found) return found;
                    var left = seconds * 1000 - (int)clock.ElapsedMilliseconds;
                    if (hasEnded || left <= 0)
                        throw new InvalidOperationException($"no {what}; events {string.Join(' ', events)}; log {string.Join(" | ", log.TakeLast(12))}");
                    Monitor.Wait(events, left);
                }
        }

        public string Log(string part)
        {
            lock (events) return string.Join(" | ", log.Where(line => line.Contains(part)));
        }

        private void Apply(Change change)
        {
            Expect(network.Apply(change), $"{change} is there already");
            changes.Push(change);
        }

        /// The address, the routes and the names, from the report alone.
        public JsonElement SetUp(TunnelAdapter? other = null)
        {
            var adapter = other ?? tap;
            var up = WaitFor("up", 60);
            Expect(up.GetProperty("address").GetString() == "10.91.0.2", up.GetRawText());
            Apply(new AddressChange(adapter.Luid, up.GetProperty("address").GetString()!, 32));
            IpHelper.SetMtu(adapter.Luid, up.GetProperty("mtu").GetInt32());
            foreach (var route in up.GetProperty("include").EnumerateArray())
            {
                var parts = route.GetString()!.Split('/');
                var length = System.Numerics.BitOperations.PopCount(Ipv4.Bits(Ipv4.Parse(parts[1])!));
                Apply(new RouteChange(adapter.Luid, $"{Ipv4.Parse(parts[0])}/{length}", "0.0.0.0"));
            }
            Apply(NameResolution.NewRule(["." + up.GetProperty("search").GetString()], up.GetProperty("dns")[0].GetString()!));
            WaitForPage(20);
            return up;
        }

        private void Undo()
        {
            while (changes.TryPop(out var change)) network.Undo(change);
        }

        /// The end that the service asks for: the end of standard input.
        public string Finish()
        {
            input.Dispose();
            var ended = WaitFor("ended", 20).GetProperty("why").GetString();
            Expect(ended == "requested", $"ended: {ended}");
            var exit = child?.Exited ?? new ManualResetEvent(false) { SafeWaitHandle = new(process!.Handle, false) };
            Expect(exit.WaitOne(10000), "the process stays");
            var result = child?.ExitCode ?? (uint)process!.ExitCode;
            Undo();
            ExpectNothingLeft();
            lock (events) Expect(!log.Any(line => line.Contains(secret)), "the cookie is in the log");
            var last = Switch("log").TrimEnd().Split('\n').TakeLast(4).Any(line => line.Contains("/remote/logout session yes"));
            return $"ended with {result}, session closed at the server: {last}";
        }

        public void Kill()
        {
            child!.Dispose();
            isKilled = true;
            Undo();
        }

        public void Dispose()
        {
            Undo();
            if (!isKilled) child?.Dispose();
            if (process is { HasExited: false }) process.Kill();
            process?.Dispose();
        }
    }
}
