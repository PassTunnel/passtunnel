using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// What a standard user could try against the pipe. Win32 errors are printed as numbers by Program.
internal static class HostileClient
{
    /// Lets everybody in, also anonymous, remote and untrusted-integrity clients: a refusal elsewhere is then
    /// not the client's or the network's fault.
    private const string OpenToAll = "D:P(A;;GA;;;WD)(A;;GA;;;AN)(A;;GA;;;NU)S:(ML;;NW;;;S-1-16-0)";

    public static async Task<Reply> Run(string[] args)
    {
        switch (args)
        {
            // Creates a folder, or reads a file, that the service relies on.
            case ["mkdir", var path]:
                Directory.CreateDirectory(path);
                return new Reply("created");
            case ["read", var path]:
                return new Reply("read", $"{File.ReadAllBytes(path).Length} bytes");

            // Opens a pipe and says nothing.
            case ["open", var server, var name]:
                await using (PipeClient.Open(name, server)) return new Reply("opened");

            // First as the user, then as nobody.
            case ["open-anonymous", var name]:
                await using (PipeClient.Open(name)) { }
                return OpenAnonymously(name);

            // Holds a pipe name, as a server that waits for a victim.
            case ["listen", var name, var seconds]:
                var instances = new List<NamedPipeServerStream>();
                for (var i = 0; i < 8; i++) instances.Add(Pipe.CreateInstance(name, OpenToAll, 0, first: i == 0));
                Console.WriteLine("listening");
                await Task.Delay(TimeSpan.FromSeconds(int.Parse(seconds)));
                foreach (var instance in instances) await instance.DisposeAsync();
                return new Reply("listened");

            // Connects so that the service cannot tell who it is.
            case ["unidentified"]:
                return await PipeClient.Send(new Request("status"), TokenImpersonationLevel.Anonymous);

            // Announces a message of 2 GB.
            case ["oversize"]:
                await using (var pipe = PipeClient.Open(PipeClient.PipeName))
                {
                    await pipe.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F });
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    return await Frame.Read<Reply>(pipe, deadline.Token);
                }

            // Opens many connections and says nothing on any, until the service hangs up.
            case ["silent", var count]:
                var clock = Stopwatch.StartNew();
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    var ends = Enumerable.Range(0, int.Parse(count)).Select(_ => End(PipeClient.Open(PipeClient.PipeName))).ToList();
                    Console.WriteLine("holding");
                    var seconds = await Task.WhenAll(ends);
                    return new Reply("hung_up", $"{seconds.Count(s => s < 3)} at once, {seconds.Count(s => s >= 3)} after {seconds.Max():0.0} s");

                    async Task<double> End(NamedPipeClientStream pipe)
                    {
                        await using var _ = pipe;
                        try
                        {
                            if (await pipe.ReadAsync(new byte[1], deadline.Token) != 0) throw new RefusedException("got_data");
                        }
                        catch (IOException) { }
                        return clock.Elapsed.TotalSeconds;
                    }
                }

            // The rights of a process, for an administrator: account, integrity level and privileges.
            case ["rights", var id]:
                return Rights(uint.Parse(id));

            default:
                return new Reply("usage");
        }
    }

    private static Reply OpenAnonymously(string name)
    {
        Win32.Check(Native.ImpersonateAnonymousToken(Native.GetCurrentThread()));
        try
        {
            using var pipe = PipeClient.Open(name);
            return new Reply("opened");
        }
        finally
        {
            if (!Native.RevertToSelf()) Environment.FailFast("Cannot stop impersonating.");
        }
    }

    private static Reply Rights(uint id)
    {
        const uint queryLimitedInformation = 0x1000;
        const int privileges = 3, integrityLevel = 25;
        Process.EnterDebugMode();
        using var process = Native.OpenProcess(queryLimitedInformation, false, id);
        Win32.Check(!process.IsInvalid);
        Win32.Check(Native.OpenProcessToken(process, Native.TokenQuery, out var token));
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var value = new byte[4096];
            Win32.Check(Native.GetTokenInformation(token, privileges, value, value.Length, out _));
            var count = BitConverter.ToInt32(value);
            // A label is a pointer to a SID behind it in the same buffer; the level is the last number of the SID.
            Win32.Check(Native.GetTokenInformation(token, integrityLevel, value, value.Length, out var size));
            var level = BitConverter.ToInt32(value, size - 4);
            return new Reply("rights", $"{identity.User}, integrity 0x{level:X}, {count} privileges");
        }
    }
}
