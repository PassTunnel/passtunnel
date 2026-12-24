using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PassTunnel.Setup;

/// Whatever this program starts from now on, also through others: Windows notes it in a job, which limits nothing. A path would not say whose a program is.
/// All programs in a job have to be in one Windows session, so the app is started outside it (`Person.StartIn`).
internal sealed class Offspring : IDisposable
{
    private readonly nint job = Native.CreateJobObjectW(0, null) is not 0 and var made ? made : throw Native.Failed("a job");

    public Offspring()
    {
        const int extendedLimits = 9;
        const uint mayLeave = 0x800;
        using var self = Process.GetCurrentProcess();
        if (Native.SetInformationJobObject(job, extendedLimits, new() { Flags = mayLeave }, Marshal.SizeOf<Native.JobLimits>()) && Native.AssignProcessToJobObject(job, self.Handle)) return;
        var error = Native.Failed("a job");
        Dispose();
        throw error;
    }

    public bool Has(Process process) => Native.IsProcessInJob(process.Handle, job, out var isIn) ? isIn : throw Native.Failed("a job");

    public void Dispose() => Native.CloseHandle(job);
}
