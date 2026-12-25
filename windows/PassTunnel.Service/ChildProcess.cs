using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// A program that carries a tunnel, so that the checks can use something else.
internal interface IProgramProcess : IDisposable
{
    int Id { get; }
    WaitHandle Exited { get; }

    /// Only once the process has ended.
    uint ExitCode { get; }
    Stream Input { get; }

    /// What the process prints, errors included.
    Stream Output { get; }
}

/// A process that is in a kill-on-close job from its first instruction. Only the service holds the job, so the
/// process cannot outlive the service, however the service ends, and no process id is ever used to stop it.
/// It has few rights (`LowRights`), can start no other process, and gets nothing of the service but two pipes.
internal sealed class ChildProcess : IProgramProcess
{
    private readonly SafeFileHandle job;
    private readonly AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);

    public int Id { get; }
    public WaitHandle Exited { get; }
    public Stream Input => input;
    public Stream Output => output;

    public uint ExitCode
    {
        get
        {
            Win32.Check(Native.GetExitCodeProcess(Exited.SafeWaitHandle, out var code));
            return code;
        }
    }

    public ChildProcess(string program, string[] arguments)
    {
        const int extendedLimitInformation = 9, useStdHandles = 0x100;
        const uint killOnJobClose = 0x2000, activeProcess = 0x8;
        // Without a console, Windows starts no conhost.exe for the process either.
        const uint detachedProcess = 0x8, unicodeEnvironment = 0x400, extendedStartupInfo = 0x80000;
        const nint handleList = 0x20002, jobList = 0x2000D;

        job = Native.CreateJobObjectW(IntPtr.Zero, null);
        var pins = new List<GCHandle>();
        var attributes = IntPtr.Zero;
        var hasList = false;
        IntPtr Pin(object value)
        {
            // Windows keeps the pointer to a value, so the value stays where it is until the process exists.
            pins.Add(GCHandle.Alloc(value, GCHandleType.Pinned));
            return pins[^1].AddrOfPinnedObject();
        }
        try
        {
            Win32.Check(!job.IsInvalid);
            var limits = new Native.JobExtendedLimits { LimitFlags = killOnJobClose | activeProcess, ActiveProcessLimit = 1 };
            Win32.Check(Native.SetInformationJobObject(job, extendedLimitInformation, ref limits, Marshal.SizeOf(limits)));

            nint size = 0;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            Win32.Check(Native.InitializeProcThreadAttributeList(attributes, 2, 0, ref size));
            hasList = true;
            var stdin = input.ClientSafePipeHandle.DangerousGetHandle();
            var stdout = output.ClientSafePipeHandle.DangerousGetHandle();
            Win32.Check(Native.UpdateProcThreadAttribute(
                attributes, 0, jobList, Pin(new[] { job.DangerousGetHandle() }), IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
            Win32.Check(Native.UpdateProcThreadAttribute(
                attributes, 0, handleList, Pin(new[] { stdin, stdout }), 2 * IntPtr.Size, IntPtr.Zero, IntPtr.Zero));

            var startup = new Native.StartupInfoEx
            {
                AttributeList = attributes, Flags = useStdHandles, StdInput = stdin, StdOutput = stdout, StdError = stdout,
                // Empty, not null: a desktop of the account's own instead of the service's, which it may not use.
                Desktop = Pin(new[] { '\0' })
            };
            startup.Size = Marshal.SizeOf(startup);
            // No argument contains a quote or ends with a backslash.
            var commandLine = string.Join(' ', arguments.Prepend(program).Select(argument => $"\"{argument}\"")) + '\0';
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var environment = string.Concat(Variables(program, windows).Select(variable => variable + '\0')) + '\0';
            using var token = LowRights.CreateToken();
            Win32.Check(Native.CreateProcessAsUserW(
                token, program, commandLine.ToCharArray(), IntPtr.Zero, IntPtr.Zero, true,
                detachedProcess | unicodeEnvironment | extendedStartupInfo, environment.ToCharArray(), Environment.SystemDirectory,
                ref startup, out var process));
            Native.CloseHandle(process.Thread);
            Id = process.ProcessId;
            Exited = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process.Process, true) };
        }
        catch
        {
            job.Dispose();
            input.Dispose();
            output.Dispose();
            throw;
        }
        finally
        {
            // Otherwise the pipes would stay open after the process has ended.
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            if (hasList) Native.DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            foreach (var pin in pins) pin.Free();
        }
    }

    public void Dispose()
    {
        Native.TerminateJobObject(job, 1);
        Exited.WaitOne(TimeSpan.FromSeconds(5));
        Exited.Dispose();
        job.Dispose();
        input.Dispose();
        output.Dispose();
    }

    /// Nothing of the service's own environment, sorted as Windows wants it. OpenVPN does not start without a folder for
    /// temporary files that it can write to, though it writes none here.
    ///
    /// Without the three for OpenSSL, openvpn.exe takes them from `HKLM\SOFTWARE\OpenVPN`, the folder of somebody else's OpenVPN, where a
    /// configuration could load a library. In our own folder there is nothing at these places, which is no error. An empty value would not do: the
    /// C library may drop it, and OpenSSL then uses the folder it was built for.
    internal static string[] Variables(string program, string windows)
    {
        var openssl = $@"{program[..program.LastIndexOf('\\')]}\ssl";
        var temporary = $@"{windows}\ServiceProfiles\LocalService\AppData\Local\Temp";
        return
        [
            $@"OPENSSL_CONF={openssl}\openssl.cnf", $@"OPENSSL_ENGINES={openssl}\engines", $@"OPENSSL_MODULES={openssl}\modules",
            $@"PATH={windows}\System32", $"SystemDrive={windows[..2]}", $"SystemRoot={windows}", $"TEMP={temporary}", $"TMP={temporary}", $"windir={windows}"
        ];
    }
}

/// The account that openvpn.exe and passtunnel-connect.exe run as, so that a flaw in one of them is not a way to SYSTEM.
internal static class LowRights
{
    /// LOCAL SERVICE, which may do little more than a user, without its privileges (it could impersonate others who
    /// connect to it), and with the integrity level of a user's program, so that it cannot change the processes of other
    /// services with the same account. It can still open the adapter: `AdapterAccess` sees to that.
    public static SafeAccessTokenHandle CreateToken()
    {
        const uint logonService = 5, disableMaxPrivilege = 1, integrityAttribute = 0x20;
        const int integrityLevel = 25;
        // The account has no password (LogonUserW's documentation has this very call).
        Win32.Check(Native.LogonUserW("LocalService", "NT AUTHORITY", null, logonService, 0, out var account));
        using (account)
        {
            Win32.Check(Native.CreateRestrictedToken(
                account, disableMaxPrivilege, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, out var token));
            var medium = new byte[] { 1, 1, 0, 0, 0, 0, 0, 16, 0, 0x20, 0, 0 }; // S-1-16-8192
            var sid = GCHandle.Alloc(medium, GCHandleType.Pinned);
            try
            {
                var label = new Native.MandatoryLabel { Sid = sid.AddrOfPinnedObject(), Attributes = integrityAttribute };
                Win32.Check(Native.SetTokenInformation(token, integrityLevel, ref label, Marshal.SizeOf(label) + medium.Length));
                return token;
            }
            catch
            {
                token.Dispose();
                throw;
            }
            finally
            {
                sid.Free();
            }
        }
    }
}
