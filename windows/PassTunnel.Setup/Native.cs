using System.ComponentModel;
using System.Runtime.InteropServices;

// Never from the folder of the program or the one it was started in.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace PassTunnel.Setup;

internal static class Native
{
    /// The reason in the words of Windows.
    public static Win32Exception Failed(string what, int? error = null)
    {
        var code = error ?? Marshal.GetLastPInvokeError();
        return new(code, $"{what}: {new Win32Exception(code).Message} ({code})");
    }

    // MARK: services

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatus
    {
        public uint Type, State, Accepted, ExitCode, SpecificExitCode, CheckPoint, WaitHint, ProcessId, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FailureAction { public int Type; public uint Delay; }

    [StructLayout(LayoutKind.Sequential)]
    public struct FailureActions { public uint ResetPeriod; public nint RebootMessage, Command; public uint Count; public nint Actions; }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceDescription { public nint Text; }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceSettings { public uint Type, Start, ErrorControl; public nint Program, Group; public uint Tag; public nint Dependencies, Account, DisplayName; }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryServiceConfigW(nint service, nint settings, int size, out int needed);

    /// `account` "LocalSystem" wants an empty password.
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool ChangeServiceConfigW(nint service, uint type, uint start, uint errorControl, string? path, string? group, nint tag, string? dependencies,
        string? account, string? password, string? displayName);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint OpenServiceW(nint manager, string name, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateServiceW(nint manager, string name, string displayName, uint access, uint type, uint start, uint errorControl,
        string path, string? group, nint tag, string? dependencies, string? account, string? password);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool ChangeServiceConfig2W(nint service, uint level, ref FailureActions actions);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool ChangeServiceConfig2W(nint service, uint level, ref ServiceDescription description);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool StartServiceW(nint service, uint count, nint arguments);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool ControlService(nint service, uint control, byte[] status);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool QueryServiceStatusEx(nint service, int level, out ServiceStatus status, int size, out int needed);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool DeleteService(nint service);

    [DllImport("advapi32")]
    public static extern bool CloseServiceHandle(nint handle);

    // MARK: the group

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct GroupInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
    }

    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupAdd(string? server, uint level, ref GroupInfo group, nint parameter);

    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupDel(string? server, string name);

    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupGetInfo(string? server, string name, uint level, out nint buffer);

    /// LOCALGROUP_MEMBERS_INFO_1
    [StructLayout(LayoutKind.Sequential)]
    public struct GroupMember { public nint Sid; public int Kind; public nint Name; }

    /// With level 0, `members` is an array of pointers to security identifiers.
    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupAddMembers(string? server, string name, uint level, ref nint members, uint count);

    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupDelMembers(string? server, string name, uint level, ref nint members, uint count);

    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    public static extern int NetLocalGroupGetMembers(string? server, string name, uint level, out nint members, int size, out uint count, out uint total, nint resume);

    [DllImport("netapi32")]
    public static extern int NetApiBufferFree(nint buffer);

    // MARK: processes and people

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool LookupAccountNameW(string? computer, string name, [Out] byte[] sid, ref int sidSize, [Out] char[] domain, ref int domainSize, out int kind);

    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short ShowWindow, ReservedLength;
        public nint ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInfo { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [DllImport("kernel32", SetLastError = true)]
    public static extern nint OpenProcess(uint access, bool inherit, uint process);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] name, ref int size);

    [DllImport("kernel32", SetLastError = true)]
    public static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool GetExitCodeProcess(nint process, out uint code);

    [DllImport("kernel32")]
    public static extern bool CloseHandle(nint handle);

    /// JOBOBJECT_EXTENDED_LIMIT_INFORMATION. Windows does not take every flag with the basic one.
    [StructLayout(LayoutKind.Sequential)]
    public struct JobLimits
    {
        public long TimeOfEach, TimeOfAll;
        public uint Flags;
        public nuint SmallestMemory, LargestMemory;
        public uint Processes;
        public nuint Processors;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Others, BytesRead, BytesWritten, OtherBytes;
        public nuint MemoryOfEach, MemoryOfAll, MostMemoryOfEach, MostMemoryOfAll;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateJobObjectW(nint security, string? name);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool SetInformationJobObject(nint job, int kind, in JobLimits limits, int size);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool IsProcessInJob(nint process, nint job, out bool isIn);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool ProcessIdToSessionId(uint process, out uint session);

    [DllImport("user32")]
    public static extern nint GetShellWindow();

    [DllImport("user32")]
    public static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32", SetLastError = true)]
    public static extern bool DuplicateTokenEx(nint token, uint access, nint attributes, int level, int type, out nint copy);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessWithTokenW(nint token, uint logonFlags, string? application, [In, Out] char[] commandLine, uint flags,
        nint environment, string? directory, ref StartupInfo startup, out ProcessInfo process);

    /// Only for SYSTEM. The usual rights of the user, also when that is an administrator.
    [DllImport("wtsapi32", SetLastError = true)]
    public static extern bool WTSQueryUserToken(uint session, out nint token);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessAsUserW(nint token, string application, [In, Out] char[] commandLine, nint processSecurity, nint threadSecurity, bool inherits, uint flags,
        nint environment, string? directory, ref StartupInfo startup, out ProcessInfo process);

    /// The path is to be freed, also after an error.
    [DllImport("shell32")]
    public static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    [DllImport("userenv", SetLastError = true)]
    public static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);

    [DllImport("userenv")]
    public static extern bool DestroyEnvironmentBlock(nint environment);

    [DllImport("wtsapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WTSQuerySessionInformationW(nint server, uint session, int what, out nint text, out uint bytes);

    [DllImport("wtsapi32")]
    public static extern void WTSFreeMemory(nint memory);

    /// The sizes are in bytes.
    [DllImport("wtsapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool WTSSendMessageW(nint server, uint session, string title, int titleSize, string text, int textSize, uint style, uint seconds, out int answer, bool waits);

    /// The times are FILETIME.
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool GetProcessTimes(nint process, out long created, out long ended, out long kernel, out long user);

    // MARK: devices

    /// SP_DEVINFO_DATA
    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfo { public int Size; public Guid Class; public uint Device; public nint Reserved; }

    /// SP_PROPCHANGE_PARAMS
    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyChange { public int HeaderSize; public uint Function, Change, Scope, HardwareProfile; }

    [DllImport("setupapi", SetLastError = true)]
    public static extern bool SetupDiSetClassInstallParamsW(nint devices, ref DeviceInfo device, ref PropertyChange change, int size);

    [DllImport("setupapi", SetLastError = true)]
    public static extern bool SetupDiCallClassInstaller(uint function, nint devices, ref DeviceInfo device);

    [DllImport("setupapi", SetLastError = true)]
    public static extern nint SetupDiCreateDeviceInfoList(nint deviceClass, nint window);

    [DllImport("setupapi", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiOpenDeviceInfoW(nint devices, string instance, nint window, uint flags, ref DeviceInfo device);

    [DllImport("setupapi")]
    public static extern bool SetupDiDestroyDeviceInfoList(nint devices);

    [DllImport("newdev", SetLastError = true)]
    public static extern bool DiUninstallDevice(nint window, nint devices, ref DeviceInfo device, uint flags, nint needsRestart);

    // MARK: Restart Manager

    /// Its number and the time it was started, in two halves because nothing is aligned to 8 bytes here.
    [StructLayout(LayoutKind.Sequential)]
    public struct UniqueProcess { public uint Id, StartLow, StartHigh; }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct AffectedProgram
    {
        public UniqueProcess Process;
        public fixed char Name[256];
        public fixed char Service[64];
        public int Kind;
        public uint Status, Session;
        public int CanRestart;
    }

    [DllImport("rstrtmgr", CharSet = CharSet.Unicode)]
    public static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] AffectedProgram[]? programs, out uint reasons);

    [DllImport("rstrtmgr", CharSet = CharSet.Unicode)]
    public static extern int RmStartSession(out uint session, uint flags, [Out] char[] key);

    [DllImport("rstrtmgr", CharSet = CharSet.Unicode)]
    public static extern int RmRegisterResources(uint session, uint files, string[]? names, uint applications, [In] UniqueProcess[]? processes, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr")]
    public static extern int RmShutdown(uint session, uint flags, nint progress);

    [DllImport("rstrtmgr")]
    public static extern int RmEndSession(uint session);
}
