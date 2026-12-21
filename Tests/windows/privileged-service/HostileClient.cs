using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;

namespace PassTunnel.WindowsPrototype;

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
                await using (Pipe.Open(name, server)) return new Reply("opened");

            // First as the user, then as nobody.
            case ["open-anonymous", var name]:
                await using (Pipe.Open(name)) { }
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
                await using (var pipe = Pipe.Open(Pipe.Name))
                {
                    await pipe.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F });
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    return await Frame.Read<Reply>(pipe, deadline.Token);
                }

            // Opens many connections and says nothing on any, until the service hangs up.
            case ["silent", var count]:
                var pipes = Enumerable.Range(0, int.Parse(count)).Select(_ => Pipe.Open(Pipe.Name)).ToList();
                Console.WriteLine("holding");
                var clock = Stopwatch.StartNew();
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    foreach (var pipe in pipes)
                    {
                        try
                        {
                            if (await pipe.ReadAsync(new byte[1], deadline.Token) != 0) return new Reply("got_data");
                        }
                        catch (IOException) { }
                        await pipe.DisposeAsync();
                    }
                return new Reply("hung_up", $"after {clock.Elapsed.TotalSeconds:0.0} s");

            default:
                return new Reply("usage");
        }
    }

    private static Reply OpenAnonymously(string name)
    {
        Native.Check(Native.ImpersonateAnonymousToken(Native.GetCurrentThread()));
        try
        {
            using var pipe = Pipe.Open(name);
            return new Reply("opened");
        }
        finally
        {
            if (!Native.RevertToSelf()) Environment.FailFast("Cannot stop impersonating.");
        }
    }
}
