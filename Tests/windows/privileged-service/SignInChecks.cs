using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// Signs in to a real OpenVPN server on 127.0.0.1 with the service's own code, on a Mac or on Linux. Both ends run without
/// rights and without a tunnel adapter (`dev null`), so nothing of the machine's network changes.
internal static class SignInChecks
{
    private const string Code = "492817", Password = "pass word \"\\' é";
    private static string openvpn = "", folder = "";
    private static PassTunnelCore core = null!;
    private static int failures;
    private static StringBuilder serverLog = new();

    public static int Run(string openvpnPath, string library)
    {
        openvpn = openvpnPath;
        core = new PassTunnelCore(Path.GetFullPath(library));
        folder = Directory.CreateTempSubdirectory("passtunnel-sign-in").FullName;
        try
        {
            WriteServerFiles();
            var challenge = $"SCRV1:{Base64(Password)}:{Base64(Code)}";
            Expect("a code after the password", Connect(Password + Code), "connected", attempts: 1);
            Expect("a code before the password", Connect(Code + Password), "connected", attempts: 1);
            Expect("a code for a static challenge", Connect(challenge), "connected", attempts: 1);
            Expect("a long secret", Connect(new string('x', 1500)), "connected", attempts: 1);
            Expect("a smaller MTU", Connect(Password + Code, "tun-mtu 1400"), "connected", attempts: 1, mtu: 1400);
            Expect("a refused secret", Connect("wrong", accept: false), "sign_in_refused", attempts: 1);
            Expect("a new code wanted later", Connect(Password + Code, "reneg-sec 5", seconds: 9), "sign_in_expired", attempts: 1);
            Expect("a password wanted later", Connect(Password, "reneg-sec 5", oneTime: false, seconds: 9), "connected", attempts: 2);
            Expect("a code, and later the server's token",
                Connect(Password + Code, "reneg-sec 5\nauth-gen-token 3600 120", profileOptions: "verb 4", seconds: 9), "connected", attempts: 1);
            Expect("a token that is no longer valid", Connect(Password + Code, "reneg-sec 5\nauth-gen-token 3 120", seconds: 12), "sign_in_expired", attempts: 1);
            Expect("a server that is not there", Connect(Password + Code, server: false), "openvpn_exited", attempts: 0);
            Expect("a server that is not there, and nobody waits", Connect(Password + Code, server: false, stop: Stop.AfterASecond), "stopped", attempts: 0);
            Expect("a profile that logs nothing", Connect(Password + Code, profileOptions: "verb 0"), "connected", attempts: 1);
            Expect("a server that takes its time, and nobody waits", Connect(Password + Code, behavior: "slow", stop: Stop.OnceSignedIn), "stopped", attempts: 1);
            Expect("a server that cannot check the code now", Connect(Password + Code, behavior: "busy"), "sign_in_unavailable", attempts: 1);
            // Several servers in one profile
            Expect("the first server is not there", Connect(Password + Code, servers: 2, behavior: "none"), "connected", attempts: 1);
            Expect("the first server takes the code and is gone", Connect(Password + Code, servers: 2, behavior: "dies"), "server_lost", attempts: 1);
            Expect("the first server takes the password and is gone",
                Connect(Password, oneTime: false, servers: 2, behavior: "dies"), "connected", attempts: 2);
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine(failures == 0 ? "every sign-in check passed" : $"{failures} sign-in checks failed");
        return failures == 0 ? 0 : 1;
    }

    /// When the user gives up.
    private enum Stop { Never, AfterASecond, OnceSignedIn }

    private sealed record Result(string Code, bool Sent, string[] Attempts, string Secret, int? Mtu, string Traces);

    private static void Expect(string name, Result result, string code, int attempts, int mtu = 1500)
    {
        var problems = new List<string>();
        if (result.Code != code) problems.Add($"{result.Code} instead of {code}");
        if (result.Attempts.Length != attempts) problems.Add($"{result.Attempts.Length} sign-ins instead of {attempts}");
        if (result.Attempts.Any(attempt => attempt != $"alice\t{result.Secret}")) problems.Add($"the server got {string.Join(", ", result.Attempts.Select(attempt => $"{attempt.Length} characters"))}");
        if (code == "connected" && result.Mtu != mtu) problems.Add($"MTU {result.Mtu}");
        if (result.Sent != attempts > 0) problems.Add($"SignInSent is {result.Sent}");
        if (new[] { result.Secret, Base64(result.Secret), "alice" }.Any(result.Traces.Contains)
            || Regex.IsMatch(result.Traces, @"SESS_ID_\w")) problems.Add("the log or command line has a secret");
        if (problems.Count > 0) failures++;
        Console.WriteLine($"{(problems.Count == 0 ? "ok" : "FAILED")} {name}: {(problems.Count == 0 ? result.Code : string.Join("; ", problems))}");
        if (problems.Count > 0) Console.WriteLine($"{result.Traces}\nserver:\n{serverLog}");
    }

    private static Result Connect(
        string secret, string serverOptions = "", bool accept = true, bool oneTime = true, int seconds = 0, bool server = true,
        string profileOptions = "", string behavior = "", int servers = 1, Stop stop = Stop.Never)
    {
        // `behavior` is what the first server does with a sign-in (verify.sh). "none": it is not there.
        File.WriteAllText($"{folder}/behavior", behavior);
        File.WriteAllText($"{folder}/attempts", "");
        File.WriteAllText($"{folder}/accepted", accept ? secret : "something else");
        var port = FreePort();
        var secondPort = FreePort();
        using var second = servers == 2 ? StartServer(secondPort, serverOptions) : null;
        using var serverProcess = server && behavior != "none" ? StartServer(port, $"{serverOptions}\nsetenv first 1") : null;
        try
        {
            var profile = $"""
                client
                dev null
                proto udp4
                remote 127.0.0.1 {port}
                {(second == null ? "" : $"remote 127.0.0.1 {secondPort}")}
                nobind
                remote-cert-tls server
                server-poll-timeout 3
                reneg-sec 0
                # How long a server may take, and from when on OpenVPN 2.7.10 lets it ask again.
                hand-window 4
                {profileOptions}
                auth-user-pass
                setenv opt block-outside-dns
                <ca>
                {File.ReadAllText($"{folder}/ca.crt")}
                </ca>

                """;
            var config = ConfigPolicy.Check(core, Encoding.UTF8.GetBytes(profile));
            var credentials = Credentials.From(new Request("connect", null, Encoding.UTF8.GetBytes("alice"), Encoding.UTF8.GetBytes(secret), oneTime));
            using var listener = new ManagementListener();
            var arguments = OpenVpnArguments.For(config, adapter: null, listener.Port, signsIn: true);
            using var client = Start(arguments);
            var logPath = $"{folder}/client.log";
            var log = new OpenVpnLog(logPath);
            var output = new LineReader(client.StandardOutput.BaseStream, log.Write);
            using (var input = client.StandardInput.BaseStream) input.Write(config.Text);
            var (code, mtu, control) = Follow(listener, credentials, client, seconds, stop);
            client.WaitForExit(5000);
            if (!client.HasExited) client.Kill();
            output.Finish();
            log.Close();
            return new Result(code, control?.MayHaveSentSignIn ?? false, File.ReadAllLines($"{folder}/attempts"), secret, mtu,
                File.ReadAllText(logPath) + string.Join(' ', arguments));
        }
        finally
        {
            foreach (var process in new[] { serverProcess, second })
            {
                process?.Kill();
                process?.WaitForExit();
            }
        }
    }

    /// The part of `Session` that needs no Windows. After the connection it goes on for `seconds`.
    private static (string Code, int? Mtu, OpenVpnControl? Control) Follow(
        ManagementListener listener, Credentials? credentials, Process client, int seconds, Stop stop)
    {
        using var never = new ManualResetEvent(false);
        using var stream = listener.Accept(_ => true, never);
        if (stream == null) return ("no management connection", null, null);
        var control = new OpenVpnControl(stream, credentials);
        var lines = new LineQueue();
        var reader = new LineReader(stream, line => { control.Observe(line); lines.Add(line); });
        var clock = Stopwatch.StartNew();
        TimeSpan? connected = null;
        try
        {
            while (clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                lines.Ready.WaitOne(50);
                var hasExited = client.HasExited;
                if (hasExited) reader.Finish();
                foreach (var line in lines.Take()) control.Handle(line);
                if (hasExited) return ("openvpn_exited", null, control);
                if (control.LostReason != null) return ("server_lost", null, control);
                if (stop == Stop.AfterASecond && clock.Elapsed > TimeSpan.FromSeconds(1)
                    || stop == Stop.OnceSignedIn && new FileInfo($"{folder}/attempts").Length > 0) return ("stopped", null, control);
                if (control.IsCompleted && control.Address != null) connected ??= clock.Elapsed;
                if (clock.Elapsed - connected >= TimeSpan.FromSeconds(seconds)) return ("connected", control.Mtu, control);
            }
            return ("timeout", null, control);
        }
        catch (RefusedException e) { return (e.Reply.Code, null, control); }
        finally
        {
            control.RequestExit();
            client.WaitForExit(5000);
            reader.Finish();
        }
    }

    private static Process StartServer(int port, string options)
    {
        File.WriteAllText($"{folder}/server.conf", $"""
            dev null
            mode server
            tls-server
            topology subnet
            ifconfig 10.78.0.1 255.255.255.0
            ifconfig-pool 10.78.0.2 10.78.0.100 255.255.255.0
            push "topology subnet"
            push "route 10.99.0.0 255.255.0.0"
            push "dhcp-option DNS 10.78.0.1"
            local 127.0.0.1
            port {port}
            proto udp4
            ca ca.crt
            cert server.crt
            key server.key
            dh none
            verify-client-cert none
            username-as-common-name
            script-security 3
            auth-user-pass-verify "/bin/sh verify.sh" via-env
            tmp-dir .
            {options}
            """);
        var server = Start(["--cd", folder, "--config", "server.conf"]);
        var ready = new ManualResetEvent(false);
        var text = serverLog = new StringBuilder();
        _ = new LineReader(server.StandardOutput.BaseStream, line =>
        {
            lock (text) text.AppendLine(line);
            if (line.Contains("Initialization Sequence Completed")) ready.Set();
        });
        if (ready.WaitOne(TimeSpan.FromSeconds(10))) return server;
        server.Kill();
        throw new InvalidOperationException($"The server did not start: {text}");
    }

    private static Process Start(string[] arguments)
    {
        var info = new ProcessStartInfo(openvpn) { RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }

    private static void WriteServerFiles()
    {
        var from = DateTimeOffset.UtcNow.AddHours(-1);
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Acme check CA", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(from, from.AddDays(1));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=vpn.example.com", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.Create(ca, from, from.AddHours(23), [1]);
        File.WriteAllText($"{folder}/ca.crt", ca.ExportCertificatePem());
        File.WriteAllText($"{folder}/server.crt", certificate.ExportCertificatePem());
        File.WriteAllText($"{folder}/server.key", key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText($"{folder}/verify.sh", """
            printf '%s\t%s\n' "$username" "$password" >> attempts
            if [ -n "$first" ]; then
                case "$(cat behavior)" in
                    slow) sleep 3 ;;
                    dies) kill -9 $PPID; exit 1 ;;
                    busy) printf 'TEMP[backoff 1]:try later' > "$auth_failed_reason_file"; exit 1 ;;
                esac
            fi
            [ "$password" = "$(cat accepted)" ]
            """);
    }

    private static int FreePort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}
