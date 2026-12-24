using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.App.Start;

/// What a program of a user can say to the installed service, in words of its own: nothing here comes from the app or its library, so a mistake there does not hide itself.
/// `ask update STATEMENT INSTALLER [--background] [--restricted] [--bytes N] [--before TEXT] [--after TEXT] [--linger] [--half FILE]`
///     Prints the replies one after the other. `--bytes`: only so many. `--before`, `--after`: something around the installer. `--linger`: keeps the pipe open instead
///     of leaving when it has sent less than was signed. `--half`: stops in the middle until there is that file, and writes FILE.half then.
/// `ask connect-again PROFILE GO SECONDS`
///     As soon as there is the file GO: connects, again and again, until it is connected. Prints each kind of answer with its time in milliseconds after GO.
/// `ask code NUMBER`
///     Sends the service that code, as `sc.exe control` does, and prints Windows' error, or 0.
internal static class Ask
{
    private const string Members = @"ProtectedPrefix\Administrators\PassTunnel", NewMembers = @"ProtectedPrefix\Administrators\PassTunnelNewMembers";

    public static int Run(string[] args)
    {
        switch (args)
        {
            case ["update", var statement, var installer, .. var options]:
                Console.WriteLine(string.Join(", ", Update(statement, installer, [.. options])));
                return 0;
            case ["connect-again", var profile, var go, var seconds]:
                ConnectAgain(File.ReadAllBytes(profile), go, TimeSpan.FromSeconds(int.Parse(seconds)));
                return 0;
            case ["code", var number]:
                Console.WriteLine(Send(uint.Parse(number)));
                return 0;
            default:
                Console.Error.WriteLine("ask update|connect-again|code ...");
                return 2;
        }
    }

    private static List<string> Update(string statement, string installer, List<string> options)
    {
        var said = new List<string>();
        var (isBackground, isRestricted, lingers) = (options.Remove("--background"), options.Remove("--restricted"), options.Remove("--linger"));
        var (bytes, before, after, half) = (Take("--bytes"), Take("--before"), Take("--after"), Take("--half"));
        if (options.Count > 0) throw new ArgumentException(string.Join(' ', options));
        NamedPipeClientStream pipe;
        try { pipe = isRestricted ? OpenRestricted() : Open(); }
        catch (Exception e) when (e is UnauthorizedAccessException or TimeoutException) { return [e is TimeoutException ? "no service" : "access denied"]; }
        using (pipe)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                Write(pipe, new { op = "update", statement = File.ReadAllBytes(statement), background = isBackground });
                var first = Read(pipe);
                said.Add(first);
                if (first != "send_installer") return said;
                using var file = File.OpenRead(installer);
                var left = bytes == null ? file.Length : long.Parse(bytes);
                if (before != null) pipe.Write(System.Text.Encoding.UTF8.GetBytes(before));
                var (buffer, stop) = (new byte[64 * 1024], half == null ? -1 : file.Length / 2);
                while (left > 0)
                {
                    var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (read == 0) break;
                    pipe.Write(buffer, 0, read);
                    left -= read;
                    if (stop < 0 || file.Position < stop) continue;
                    stop = -1;
                    File.WriteAllText($"{half}.half", "");
                    // Less than the service waits for a byte.
                    for (var i = 0; i < 100 && !File.Exists(half); i++) Thread.Sleep(100);
                }
                if (after != null) pipe.Write(System.Text.Encoding.UTF8.GetBytes(after));
                clock.Restart();
                if (bytes != null && !lingers) return [.. said, "left"];
                said.Add(Read(pipe));
            }
            catch (IOException) { said.Add("gone"); }
            if (lingers) said.Add($"after {clock.Elapsed.TotalSeconds:0} s");
            return said;
        }

        string? Take(string option)
        {
            var at = options.IndexOf(option);
            if (at < 0) return null;
            var value = options[at + 1];
            options.RemoveRange(at, 2);
            return value;
        }
    }

    private static void ConnectAgain(byte[] profile, string go, TimeSpan patience)
    {
        Console.WriteLine("ready");
        Console.Out.Flush();
        var wait = Stopwatch.StartNew();
        while (!File.Exists(go))
        {
            if (wait.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException("nobody said go");
            Thread.Sleep(1);
        }
        var clock = Stopwatch.StartNew();
        for (var last = ""; clock.Elapsed < patience;)
        {
            var at = clock.ElapsedMilliseconds;
            string answer;
            try
            {
                using var pipe = Open(200);
                Write(pipe, new { op = "connect", config = profile });
                answer = Read(pipe);
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { answer = e is IOException ? "gone" : e is TimeoutException ? "no service" : "access denied"; }
            if (answer != last) Console.WriteLine($"{at}: {last = answer}");
            if (answer.StartsWith("connected")) return;
        }
        Console.WriteLine("never connected");
    }

    private static NamedPipeClientStream Open(int patience = 10_000)
    {
        // The first is only for those who were members at their sign-in.
        try { return Open(Members, patience); }
        catch (UnauthorizedAccessException) { return Open(NewMembers, patience); }
    }

    private static NamedPipeClientStream Open(string name, int patience)
    {
        // Not GENERIC_WRITE, which would be the right to make such a pipe too.
        var pipe = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            pipe.Connect(patience);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static void Write(Stream pipe, object request)
    {
        var text = JsonSerializer.SerializeToUtf8Bytes(request);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, text.Length);
        pipe.Write([.. length, .. text]);
    }

    /// The code, and the detail behind it.
    private static string Read(Stream pipe)
    {
        var length = new byte[4];
        pipe.ReadExactly(length);
        var text = new byte[BinaryPrimitives.ReadInt32LittleEndian(length)];
        pipe.ReadExactly(text);
        using var reply = JsonDocument.Parse(text);
        var detail = reply.RootElement.TryGetProperty("detail", out var more) ? more.GetString() : null;
        return $"{reply.RootElement.GetProperty("code").GetString()} {detail}".Trim();
    }

    /// With this user's token and a list of the only groups that count, as a browser gives it to its parts. The pipe is the one that lets it in.
    private static NamedPipeClientStream OpenRestricted()
    {
        const uint assignPrimary = 0x1, duplicate = 0x2, impersonate = 0x4, query = 0x8;
        using var self = Process.GetCurrentProcess();
        using var user = WindowsIdentity.GetCurrent();
        if (!OpenProcessToken(self.SafeHandle, assignPrimary | duplicate | impersonate | query, out var own)) throw new Win32Exception();
        string[] names = [user.User!.Value, "S-1-1-0", "S-1-5-4", "S-1-5-11", "S-1-5-32-545"];
        var groups = names.Select(name =>
        {
            var sid = new SecurityIdentifier(name);
            var bytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bytes, 0);
            var memory = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            return new Group { Sid = memory };
        }).ToArray();
        using (own)
        {
            if (!CreateRestrictedToken(own, 0, 0, null, 0, 0, (uint)groups.Length, groups, out var token)) throw new Win32Exception();
            using (token) return WindowsIdentity.RunImpersonated(token, () => Open(NewMembers, 10_000));
        }
    }

    private static int Send(uint code)
    {
        const uint connect = 0x1, userDefinedControl = 0x100;
        var windows = OpenSCManagerW(null, null, connect);
        if (windows == 0) return Marshal.GetLastPInvokeError();
        try
        {
            var service = OpenServiceW(windows, "PassTunnel", userDefinedControl);
            if (service == 0) return Marshal.GetLastPInvokeError();
            try { return ControlService(service, code, new byte[28]) ? 0 : Marshal.GetLastPInvokeError(); }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(windows); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Group
    {
        public nint Sid;
        public uint Attributes;
    }

    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, uint disabled, Group[]? disable, uint deleted, nint delete, uint restricted, Group[] restrict, out SafeAccessTokenHandle result);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint OpenSCManagerW(string? computer, string? database, uint access);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint OpenServiceW(nint windows, string name, uint access);
    [DllImport("advapi32", SetLastError = true)] private static extern bool ControlService(nint service, uint code, byte[] status);
    [DllImport("advapi32")] private static extern bool CloseServiceHandle(nint handle);
}
