using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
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
            case ["silent", var count, .. var where] when where.Length <= 1:
                var clock = Stopwatch.StartNew();
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    var ends = Enumerable.Range(0, int.Parse(count)).Select(_ => End(PipeClient.Open(where is [var other] ? other : PipeClient.PipeName))).ToList();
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

            // Opens many connections and never closes its end, also when the service has hung up.
            case ["keep", var count, var name, var seconds]:
                var kept = Enumerable.Range(0, int.Parse(count)).Select(_ => PipeClient.Open(name)).ToList();
                var times = kept.Select(HungUp).ToList();
                Console.WriteLine("opened");
                var ended = (await Task.WhenAll(times)).Order().ToList();
                Console.WriteLine($"holding {kept.Count(pipe => !pipe.SafePipeHandle.IsClosed)}, hung up {ended[0]:yyyy-MM-ddTHH:mm:ss.fff} {ended[^1]:yyyy-MM-ddTHH:mm:ss.fff}");
                await Task.Delay(TimeSpan.FromSeconds(int.Parse(seconds)));
                GC.KeepAlive(kept);
                return new Reply("kept");

                static async Task<DateTime> HungUp(NamedPipeClientStream pipe)
                {
                    // Zero bytes or an error: this end stays open.
                    try { _ = await pipe.ReadAsync(new byte[1]); }
                    catch (IOException) { }
                    return DateTime.UtcNow;
                }

            // A server that does not disconnect its client: it closes its own end, or waits to be killed.
            case ["serve", var name, "close" or "kill"]:
                await using (var server = Pipe.CreateInstance(name, OpenToAll, 0, first: true))
                {
                    Console.WriteLine("waiting");
                    await server.WaitForConnectionAsync();
                    if (args[2] == "kill")
                    {
                        Console.WriteLine("connected");
                        await Task.Delay(TimeSpan.FromMinutes(2));
                    }
                }
                Console.WriteLine("closed");
                await Task.Delay(TimeSpan.FromMinutes(2));
                return new Reply("served");

            // Whether Windows still has a pipe of that name: only then does it refuse a first instance.
            case ["claim", var name]:
                try
                {
                    await using (Pipe.CreateInstance(name, OpenToAll, 0, first: true)) return new Reply("free");
                }
                catch (Win32Exception e) when (e.NativeErrorCode == 5) { return new Reply("taken"); }

            // Leaves a pipe as a killed service would: SYSTEM's, with one instance that is not free. Runs without anybody who reads what it prints.
            case ["stand-in", var name, var kind, var group, var file]:
                await using (var server = Pipe.CreateInstance(name, kind switch
                {
                    "members" => Pipe.SecurityForMembers(group),
                    "new-members" => Pipe.SecurityForNewMembers,
                    // As the first, and one more who may read.
                    _ => Pipe.SecurityForMembers(group) + "(A;;GR;;;IU)"
                }, Pipe.RejectRemoteClients, first: true))
                await using (PipeClient.Open(name))
                {
                    await server.WaitForConnectionAsync();
                    File.WriteAllText(file, $"ready {Environment.ProcessId}.");
                    await Task.Delay(TimeSpan.FromMinutes(5));
                }
                return new Reply("stood_in");

            // Opens a pipe again and again, as fast as it can.
            case ["flood", var name, var seconds]:
                return Flood(name, TimeSpan.FromSeconds(int.Parse(seconds)));

            // A program that has given up rights of its user, as one in a sandbox.
            case ["weak", var how, var name]:
                using (var token = Weaker(how))
                    return await WindowsIdentity.RunImpersonatedAsync(token, () => PipeClient.Send(
                        new Request("status"), TokenImpersonationLevel.Identification, name, new(WellKnownSidType.LocalSystemSid, null), TimeSpan.FromSeconds(10)));

            // Whether this process has a group since its user signed in.
            case ["has-group", var sid]:
                using (var self = WindowsIdentity.GetCurrent())
                    return new Reply(self.Groups!.Contains(new SecurityIdentifier(sid)) ? "in_token" : "not_in_token", self.Name);

            // The rights of a process, for an administrator: account, integrity level and privileges.
            case ["rights", var id]:
                return Rights(uint.Parse(id));

            default:
                return new Reply("usage");
        }
    }

    private static Reply Flood(string name, TimeSpan time)
    {
        var (opened, busy) = (0, 0);
        Console.WriteLine("flooding");
        var clock = Stopwatch.StartNew();
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            while (clock.Elapsed < time)
            {
                try
                {
                    PipeClient.Open(name).Dispose();
                    Interlocked.Increment(ref opened);
                }
                catch (Win32Exception) { Interlocked.Increment(ref busy); }
            }
        })).ToList();
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        return new Reply("flooded", $"{opened} opened, {busy} not");
    }

    /// This user's own token, with a low integrity level or with a list of the only groups that count.
    private static SafeAccessTokenHandle Weaker(string how)
    {
        const uint assignPrimary = 0x1, duplicate = 0x2, impersonate = 0x4, query = 0x8, adjustDefault = 0x80;
        const int integrityLevel = 25;
        using var self = Process.GetCurrentProcess();
        Win32.Check(Native.OpenProcessToken(self.SafeHandle, assignPrimary | duplicate | impersonate | query | adjustDefault, out var own));
        using (own)
        using (var user = WindowsIdentity.GetCurrent())
        {
            // Among them the one that may open the pipe, so that only the service itself can refuse.
            string[] sids = how == "low" ? ["S-1-16-4096"] : [user.User!.Value, "S-1-1-0", "S-1-5-4", "S-1-5-11", "S-1-5-32-545"];
            var bytes = sids.Select(sid =>
            {
                var identifier = new SecurityIdentifier(sid);
                var binary = GC.AllocateArray<byte>(identifier.BinaryLength, pinned: true);
                identifier.GetBinaryForm(binary, 0);
                return binary;
            }).ToArray();
            // SID_AND_ATTRIBUTES has the same layout as TOKEN_MANDATORY_LABEL.
            var entries = GC.AllocateArray<Native.MandatoryLabel>(bytes.Length, pinned: true);
            for (var i = 0; i < bytes.Length; i++) entries[i].Sid = Marshal.UnsafeAddrOfPinnedArrayElement(bytes[i], 0);
            var isLow = how == "low";
            Win32.Check(Native.CreateRestrictedToken(
                own, 0, 0, 0, 0, 0, isLow ? 0 : (uint)entries.Length, isLow ? 0 : Marshal.UnsafeAddrOfPinnedArrayElement(entries, 0), out var token));
            if (isLow)
            {
                const uint isIntegrity = 0x20;
                entries[0].Attributes = isIntegrity;
                Win32.Check(Native.SetTokenInformation(token, integrityLevel, ref entries[0], Marshal.SizeOf<Native.MandatoryLabel>() + bytes[0].Length));
            }
            GC.KeepAlive(entries);
            GC.KeepAlive(bytes);
            return token;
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
