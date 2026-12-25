using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.Service;

/// The Win32 calls .NET has no equivalent for.
internal static class Native
{
    // Pipes and tokens

    public const uint TokenQuery = 0x8;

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

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool DisconnectNamedPipe(SafePipeHandle pipe);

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

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);

    [DllImport("kernel32", SetLastError = true)]
    public static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint process);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool LogonUserW(
        string user, string domain, string? password, uint type, uint provider, out SafeAccessTokenHandle token);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool CreateRestrictedToken(
        SafeAccessTokenHandle existing, uint flags, uint disableCount, IntPtr disable, uint deleteCount, IntPtr delete,
        uint restrictCount, IntPtr restrict, out SafeAccessTokenHandle token);

    /// TOKEN_MANDATORY_LABEL
    [StructLayout(LayoutKind.Sequential)]
    public struct MandatoryLabel
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, ref MandatoryLabel label, int size);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, byte[] value, int size, out int needed);

    /// With level 0, `members` is an array of pointers to security identifiers, so no names are needed.
    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupGetMembers(
        string? server, string name, uint level, out nint members, int size, out int count, out int total, nint resume);

    [DllImport("netapi32")]
    public static extern int NetApiBufferFree(nint buffer);

    // Devices

    /// SP_DEVINFO_DATA
    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfo
    {
        public int Size;
        public Guid Class;
        public uint Device;
        public IntPtr Reserved;
    }

    /// SP_PROPCHANGE_PARAMS. The size is that of its first two fields.
    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyChange
    {
        public int HeaderSize;
        public uint Function, Change, Scope, HardwareProfile;
    }

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool DeviceIoControl(
        SafePipeHandle device, uint code, IntPtr input, int inputSize, [Out] int[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_Interface_ListW(ref Guid kind, string instance, [Out] char[] list, int size, uint flags);

    [DllImport("setupapi", SetLastError = true)]
    public static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr deviceClass, IntPtr window);

    [DllImport("setupapi", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiOpenDeviceInfoW(IntPtr devices, string instance, IntPtr window, uint flags, ref DeviceInfo device);

    [DllImport("setupapi", SetLastError = true)]
    public static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr devices, ref DeviceInfo device, uint property, byte[] value, int size);

    [DllImport("setupapi", SetLastError = true)]
    public static extern bool SetupDiSetClassInstallParamsW(IntPtr devices, ref DeviceInfo device, ref PropertyChange change, int size);

    [DllImport("setupapi", SetLastError = true)]
    public static extern bool SetupDiCallClassInstaller(uint function, IntPtr devices, ref DeviceInfo device);

    [DllImport("setupapi")]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);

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

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessAsUserW(
        SafeAccessTokenHandle token, string application, char[] commandLine, IntPtr processSecurity, IntPtr threadSecurity, bool inheritHandles,
        uint flags, char[] environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint exitCode);

    // Addresses, routes and connections. Layouts from netioapi.h and tcpmib.h.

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
        [FieldOffset(44)] public SockAddrInet NextHop;
        [FieldOffset(84)] public uint Metric;
        [FieldOffset(88)] public int Protocol;
    }

    /// MIB_IPINTERFACE_ROW
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    public struct InterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong InterfaceLuid;
        [FieldOffset(144)] public uint SitePrefixLength;
        [FieldOffset(148)] public uint Metric;
        [FieldOffset(152)] public uint Mtu;
        [FieldOffset(156)] public byte Connected;
    }

    /// MIB_TCPROW_OWNER_PID. Addresses and ports are in network order.
    [StructLayout(LayoutKind.Sequential)]
    public struct TcpRow
    {
        public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort;
        public int ProcessId;
    }

    [DllImport("iphlpapi")]
    public static extern uint GetIpInterfaceEntry(ref InterfaceRow row);

    [DllImport("iphlpapi")]
    public static extern uint SetIpInterfaceEntry(ref InterfaceRow row);

    [DllImport("iphlpapi")]
    public static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sorted, uint family, int kind, uint reserved);

    [DllImport("iphlpapi")]
    public static extern uint ConvertInterfaceGuidToLuid(ref Guid guid, out ulong luid);

    [DllImport("iphlpapi")]
    public static extern uint ConvertInterfaceLuidToGuid(ref ulong luid, out Guid guid);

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

    [DllImport("iphlpapi")]
    public static extern void InitializeIpForwardEntry(out ForwardRow row);

    [DllImport("iphlpapi")]
    public static extern uint CreateIpForwardEntry2(ref ForwardRow row);

    [DllImport("iphlpapi")]
    public static extern uint DeleteIpForwardEntry2(ref ForwardRow row);

    // DNS

    /// DNS_INTERFACE_SETTINGS
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DnsInterfaceSettings
    {
        public uint Version;
        public ulong Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Domain;
        [MarshalAs(UnmanagedType.LPWStr)] public string? NameServer;
        [MarshalAs(UnmanagedType.LPWStr)] public string? SearchList;
        public uint RegistrationEnabled, RegisterAdapterName, EnableLlmnr, QueryAdapterName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ProfileNameServer;
    }

    [DllImport("iphlpapi")]
    public static extern uint SetInterfaceDnsSettings(Guid adapter, ref DnsInterfaceSettings settings);

    [DllImport("advapi32")]
    public static extern int RegFlushKey(SafeRegistryHandle key);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32")]
    public static extern bool CloseServiceHandle(IntPtr handle);

    // Windows Filtering Platform. Layouts from fwpmtypes.h and fwptypes.h, for 64-bit Windows.

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    public struct FilterSession
    {
        [FieldOffset(16)] public IntPtr Name;
        [FieldOffset(32)] public uint Flags;
        [FieldOffset(36)] public uint TransactionWait;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    public struct FilterSublayer
    {
        [FieldOffset(0)] public Guid Key;
        [FieldOffset(16)] public IntPtr Name;
        [FieldOffset(64)] public ushort Weight;
    }

    /// FWP_VALUE0 and FWP_CONDITION_VALUE0
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct FilterValue
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ulong Value;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct FilterCondition
    {
        [FieldOffset(0)] public Guid Field;
        [FieldOffset(16)] public uint Match;
        [FieldOffset(24)] public FilterValue Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 200)]
    public struct Filter
    {
        [FieldOffset(16)] public IntPtr Name;
        [FieldOffset(64)] public Guid Layer;
        [FieldOffset(80)] public Guid Sublayer;
        [FieldOffset(96)] public FilterValue Weight;
        [FieldOffset(112)] public int ConditionCount;
        [FieldOffset(120)] public IntPtr Conditions;
        [FieldOffset(128)] public uint Action;
    }

    [DllImport("fwpuclnt")]
    public static extern uint FwpmEngineOpen0(IntPtr server, uint authentication, IntPtr identity, ref FilterSession session, out IntPtr engine);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmEngineClose0(IntPtr engine);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmTransactionBegin0(IntPtr engine, uint flags);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmTransactionCommit0(IntPtr engine);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmSubLayerAdd0(IntPtr engine, ref FilterSublayer sublayer, IntPtr security);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmFilterAdd0(IntPtr engine, ref Filter filter, IntPtr security, out ulong id);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmFilterDeleteById0(IntPtr engine, ulong id);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmTransactionAbort0(IntPtr engine);

    [DllImport("fwpuclnt")]
    public static extern uint FwpmSubLayerGetByKey0(IntPtr engine, ref Guid key, out IntPtr sublayer);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool SetKernelObjectSecurity(SafeHandle handle, uint what, IntPtr descriptor);

    [DllImport("fwpuclnt", CharSet = CharSet.Unicode)]
    public static extern uint FwpmGetAppIdFromFileName0(string file, out IntPtr id);

    [DllImport("fwpuclnt")]
    public static extern void FwpmFreeMemory0(ref IntPtr memory);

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

    [DllImport("wtsapi32", SetLastError = true)]
    public static extern bool WTSQuerySessionInformationW(IntPtr server, uint session, int what, out IntPtr text, out uint size);

    [DllImport("wtsapi32")]
    public static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool SetServiceStatus(IntPtr service, ref ServiceStatus status);
}
