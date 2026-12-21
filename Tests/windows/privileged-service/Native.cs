using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.WindowsPrototype;

/// The Win32 calls .NET has no equivalent for.
internal static class Native
{
    public static void Check(bool succeeded)
    {
        if (!succeeded) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public static void Check(uint error)
    {
        if (error != 0) throw new Win32Exception((int)error);
    }

    // Pipes and tokens

    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, int revision, out IntPtr descriptor, IntPtr size);

    [DllImport("kernel32")]
    public static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafePipeHandle CreateNamedPipeW(
        string name, uint openMode, uint pipeMode, uint maxInstances, uint outBuffer, uint inBuffer,
        uint defaultTimeout, ref SecurityAttributes security);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafePipeHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool ImpersonateAnonymousToken(IntPtr thread);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool RevertToSelf();

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool OpenThreadToken(IntPtr thread, uint access, bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("kernel32")]
    public static extern IntPtr GetCurrentThread();

    // Processes and jobs

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JobExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobExtendedLimits limits, int size);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nint size);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool UpdateProcThreadAttribute(
        IntPtr list, uint flags, nint attribute, IntPtr value, nint size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32")]
    public static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessW(
        string application, char[] commandLine, IntPtr processSecurity, IntPtr threadSecurity, bool inheritHandles,
        uint flags, char[] environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    // Addresses and routes. Layouts from netioapi.h.

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public struct SockAddrInet
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint Address;
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    public struct UnicastAddressRow
    {
        [FieldOffset(0)] public SockAddrInet Address;
        [FieldOffset(32)] public ulong InterfaceLuid;
        [FieldOffset(60)] public byte OnLinkPrefixLength;
        [FieldOffset(64)] public int DadState;
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)]
    public struct ForwardRow
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(12)] public SockAddrInet Prefix;
        [FieldOffset(40)] public byte PrefixLength;
    }

    [DllImport("iphlpapi")]
    public static extern uint ConvertInterfaceGuidToLuid(ref Guid guid, out ulong luid);

    [DllImport("iphlpapi")]
    public static extern void InitializeUnicastIpAddressEntry(out UnicastAddressRow row);

    [DllImport("iphlpapi")]
    public static extern uint CreateUnicastIpAddressEntry(ref UnicastAddressRow row);

    [DllImport("iphlpapi")]
    public static extern uint GetUnicastIpAddressEntry(ref UnicastAddressRow row);

    [DllImport("iphlpapi")]
    public static extern uint DeleteUnicastIpAddressEntry(ref UnicastAddressRow row);

    [DllImport("iphlpapi")]
    public static extern uint GetBestRoute2(
        IntPtr luid, uint index, IntPtr source, ref SockAddrInet destination, uint options,
        out ForwardRow route, out SockAddrInet bestSource);

    [DllImport("iphlpapi")]
    public static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi")]
    public static extern void FreeMibTable(IntPtr table);

    // Services

    public delegate void ServiceMain(uint count, IntPtr arguments);
    public delegate uint ServiceHandler(uint control, uint type, IntPtr data, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ServiceTableEntry
    {
        public string? Name;
        public ServiceMain? Main;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatus
    {
        public uint Type, State, Accepted, ExitCode, SpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] table);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr RegisterServiceCtrlHandlerExW(string name, ServiceHandler handler, IntPtr context);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool SetServiceStatus(IntPtr service, ref ServiceStatus status);
}
