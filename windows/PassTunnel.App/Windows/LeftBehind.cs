using System.Runtime.InteropServices;

namespace PassTunnel.App.Windows;

/// Starts one of our own programs that goes on after this one. It gets none of the open files and pipes: whoever reads our output would otherwise wait
/// until the other one ends too.
internal static class LeftBehind
{
    /// <returns>Whether it was started.</returns>
    public static unsafe bool Start(string program, string argument)
    {
        const uint withoutConsole = 0x8, leavesJob = 0x0100_0000;
        // A terminal or another program can end all that it has started together with itself. If it does not let anything leave, then so be it.
        foreach (var flags in new[] { withoutConsole | leavesJob, withoutConsole })
        {
            var startup = new Startup { Size = (uint)sizeof(Startup) };
            // From its own folder, or the folder of the terminal could not be deleted for as long.
            if (!CreateProcessW(program, $"\"{program}\" {argument}\0".ToCharArray(), 0, 0, false, flags, 0, Path.GetDirectoryName(program)!, ref startup, out var started)) continue;
            CloseHandle(started.Thread);
            CloseHandle(started.Process);
            return true;
        }
        return false;
    }

    /// STARTUPINFOW
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error;
    }

    /// PROCESS_INFORMATION
    [StructLayout(LayoutKind.Sequential)]
    private struct Started
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string program, [In, Out] char[] command, nint processSecurity, nint threadSecurity, bool inherits, uint flags, nint environment, string folder,
        ref Startup startup, out Started started);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
