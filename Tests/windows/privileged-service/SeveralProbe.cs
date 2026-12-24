using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// Whether the driver carries several tunnels at once, each with an adapter and an openvpn.exe of its own that is started as the service starts it. For SYSTEM.
internal static class SeveralProbe
{
    private sealed class Tunnel(string openvpn, string name, string profile, string page)
    {
        private readonly ManualResetEvent stop = new(false);
        private readonly ManualResetEvent up = new(false);
        private Thread? thread;
        private ChildProcess? process;
        public string Name => name;
        public Guid Id { get; } = Guid.Parse(NetworkInterface.GetAllNetworkInterfaces().First(found => found.Name == name).Id);
        public string? Problem { get; private set; }
        public bool IsRunning => thread is { IsAlive: true };

        public void Start()
        {
            stop.Reset();
            up.Reset();
            Problem = null;
            thread = new Thread(() =>
            {
                try { Run(); }
                catch (Exception e) { Problem = $"{e.GetType().Name} {e.Message}"; }
                Say($"'{name}' is over: {Problem}");
            }) { IsBackground = true };
            thread.Start();
            Say($"'{name}' up: {up.WaitOne(TimeSpan.FromSeconds(40))} {Problem}");
        }

        public void Stop()
        {
            stop.Set();
            thread!.Join();
        }

        public void Kill() => Process.GetProcessById(process!.Id).Kill();
        public void Join() => thread!.Join(TimeSpan.FromSeconds(20));

        private void Run()
        {
            var guid = Id;
            Win32.Check(Native.ConvertInterfaceGuidToLuid(ref guid, out var luid));
            using var listener = new ManagementListener();
            var config = new CheckedConfig(File.ReadAllBytes(profile), ["1.2"]);
            using var process = this.process = new ChildProcess(openvpn, OpenVpnArguments.For(config, name, listener.Port, signsIn: false));
            var output = new LineReader(process.Output, line => { if (line.Contains("dco", StringComparison.OrdinalIgnoreCase) || line.Contains("rror") || line.Contains("completed", StringComparison.OrdinalIgnoreCase) || line.Contains("tap", StringComparison.OrdinalIgnoreCase)) Say($"  [{name}] {line}"); });
            using (process.Input) process.Input.Write(config.Text);
            var port = listener.Port;
            using var stream = listener.Accept(peer => IpHelper.ProcessConnectedTo(port, peer) == process.Id, stop, process.Exited) ?? throw new IOException("OpenVPN does not come");
            var control = new OpenVpnControl(stream, null);
            var lines = new LineQueue();
            var reader = new LineReader(stream, lines.Add);
            TunnelAddress? address = null;
            try
            {
                while (true)
                {
                    var signal = WaitHandle.WaitAny([stop, process.Exited, lines.Ready], 100);
                    if (signal == 0) return;
                    if (signal == 1) throw new IOException($"openvpn.exe ended with 0x{process.ExitCode:X8}, {control.ExitReason}");
                    foreach (var line in lines.Take()) control.Handle(line);
                    if (control.LostReason != null) throw new IOException($"lost: {control.LostReason}");
                    if (address == null && control.Address != null)
                    {
                        address = control.Address;
                        IpHelper.SetMtu(luid, control.Mtu!.Value);
                        IpHelper.AddAddress(luid, address);
                        IpHelper.AddRoute(new Route(luid, new IPNetwork(IPAddress.Parse(page), 32), address.Peer));
                    }
                    if (address != null && control.IsCompleted && IpHelper.IsUsable(luid, address)) up.Set();
                }
            }
            finally
            {
                control.RequestExit();
                Say($"'{name}' ended by itself: {process.Exited.WaitOne(TimeSpan.FromSeconds(10))}");
                reader.Finish();
                output.Finish();
                if (address != null) IpHelper.RemoveAddress(luid, address.Address);
            }
        }

        /// The page behind this tunnel, some times.
        public void Ask(int times)
        {
            var (good, seen, problem) = (0, new HashSet<string>(), "");
            for (var i = 0; i < times; i++)
            {
                try
                {
                    // Linux takes its network down for seconds when an adapter of Windows changes.
                    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(8) };
                    var text = client.GetStringAsync($"http://{page}:18080/").Result.Trim();
                    seen.Add(text[(text.IndexOf(";source=") + 1)..]);
                    good++;
                }
                catch (Exception e) { problem = (e.InnerException ?? e).Message; }
            }
            Say($"'{name}' page: {good} of {times}, {string.Join(" ", seen)} {problem}");
        }
    }

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static void Say(string text) { lock (Clock) { Console.WriteLine($"{Clock.Elapsed.TotalSeconds,7:0.0} {text}"); Console.Out.Flush(); } }

    /// <param name="what">An adapter, a profile and the address of a page behind it, for each tunnel.</param>
    public static int Run(string openvpn, string[] what)
    {
        var tunnels = what.Chunk(3).Select(one => new Tunnel(openvpn, one[0], one[1], one[2])).ToArray();
        void Look(string when)
        {
            Say($"{when}: name={AdapterAccess.OpenName()} loaded={AdapterAccess.LoadedVersion()} " + string.Join(" ", tunnels.Select(tunnel =>
                $"'{tunnel.Name}' {(tunnel.IsRunning ? "runs" : "idle")} open={AdapterAccess.Open(tunnel.Id)} as LOCAL SERVICE={AdapterAccess.OpenAsOpenVpn(tunnel.Id)}")));
        }
        void AskAll(int times = 5) { foreach (var tunnel in tunnels.Where(tunnel => tunnel.IsRunning)) tunnel.Ask(times); }

        Look("nothing up");
        foreach (var tunnel in tunnels)
        {
            tunnel.Start();
            Look($"after '{tunnel.Name}'");
        }
        AskAll(20);
        // One ends and comes back, each in turn, while the others go on.
        foreach (var tunnel in tunnels)
        {
            tunnel.Stop();
            Look($"'{tunnel.Name}' stopped");
            AskAll();
            tunnel.Start();
            AskAll();
        }
        foreach (var tunnel in tunnels)
        {
            tunnel.Kill();
            tunnel.Join();
            Look($"'{tunnel.Name}' killed");
            AskAll();
            tunnel.Start();
            AskAll();
        }
        // An idle adapter starts again beside others that are in use, as `AdapterAccess.Ensure` does it.
        foreach (var tunnel in tunnels)
        {
            tunnel.Stop();
            AdapterAccess.Restart(tunnel.Id, null);
            Look($"'{tunnel.Name}' restarted");
            Thread.Sleep(3000);
            Look("3 s later");
            AskAll();
            tunnel.Start();
            AskAll();
        }
        Thread.Sleep(40_000);
        AskAll(10);
        foreach (var tunnel in tunnels) tunnel.Stop();
        Look("all stopped");
        return 0;
    }
}
