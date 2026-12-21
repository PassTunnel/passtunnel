using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.WindowsPrototype;

/// A process that is in a kill-on-close job from its first instruction. Only the service holds the job, so the
/// process cannot outlive the service, however the service ends, and no process id is ever used to stop it.
internal sealed class ChildProcess : IDisposable
{
    private readonly SafeFileHandle job;

    public int Id { get; }
    public WaitHandle Exited { get; }

    public ChildProcess(string program, string[] arguments, string directory)
    {
        const int extendedLimitInformation = 9;
        const uint killOnJobClose = 0x2000;
        const uint createNoWindow = 0x08000000, unicodeEnvironment = 0x400, extendedStartupInfo = 0x80000;
        const nint jobList = 0x2000D;

        job = Native.CreateJobObjectW(IntPtr.Zero, null);
        Native.Check(!job.IsInvalid);
        var limits = new Native.JobExtendedLimits { LimitFlags = killOnJobClose };
        Native.Check(Native.SetInformationJobObject(job, extendedLimitInformation, ref limits, Marshal.SizeOf(limits)));

        nint size = 0;
        Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            Native.Check(Native.InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
            var jobHandle = job.DangerousGetHandle();
            // Windows keeps the pointer to the value, so the value stays where it is until the process exists.
            var pinned = GCHandle.Alloc(new[] { jobHandle }, GCHandleType.Pinned);
            try
            {
                Native.Check(Native.UpdateProcThreadAttribute(
                    attributes, 0, jobList, pinned.AddrOfPinnedObject(), IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
                var startup = new Native.StartupInfoEx { AttributeList = attributes };
                startup.Size = Marshal.SizeOf(startup);
                // No argument contains a quote or ends with a backslash.
                var commandLine = string.Join(' ', arguments.Prepend(program).Select(argument => $"\"{argument}\"")) + '\0';
                Native.Check(Native.CreateProcessW(
                    program, commandLine.ToCharArray(), IntPtr.Zero, IntPtr.Zero, false,
                    createNoWindow | unicodeEnvironment | extendedStartupInfo, Environment(directory), directory,
                    ref startup, out var process));
                Native.CloseHandle(process.Thread);
                Id = process.ProcessId;
                Exited = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process.Process, true) };
            }
            finally
            {
                pinned.Free();
            }
            Native.DeleteProcThreadAttributeList(attributes);
        }
        catch
        {
            job.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
        }
    }

    public void Dispose()
    {
        Native.TerminateJobObject(job, 1);
        Exited.WaitOne(TimeSpan.FromSeconds(5));
        Exited.Dispose();
        job.Dispose();
    }

    /// Nothing of the service's own environment, sorted as Windows wants it.
    private static char[] Environment(string directory)
    {
        var windows = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        return $"PATH={System.Environment.SystemDirectory}\0SystemDrive={Path.GetPathRoot(windows)!.TrimEnd('\\')}\0SystemRoot={windows}\0TEMP={directory}\0TMP={directory}\0windir={windows}\0\0"
            .ToCharArray();
    }
}
