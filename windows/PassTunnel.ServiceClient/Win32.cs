using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.ServiceClient;

internal static class Win32
{
    public static void Check(bool succeeded)
    {
        if (!succeeded) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public static void Check(uint error)
    {
        if (error != 0) throw new Win32Exception((int)error);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafePipeHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
