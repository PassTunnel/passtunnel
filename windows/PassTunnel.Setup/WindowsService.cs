using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// The entry of the service in Windows' service manager, as docs/WINDOWS_PRIVILEGED_SERVICE.md wants it.
internal static class WindowsService
{
    /// For CreateService it is the account without a name.
    private const string Account = "LocalSystem";
    private const uint Connect = 0x1, Create = 0x2, QueryConfig = 0x1, ChangeConfig = 0x2, QueryStatus = 0x4, Start = 0x10, Stop = 0x20, UserDefinedControl = 0x100, Delete = 0x10000, WriteAccess = 0x40000;
    private const uint IsStopped = 1, IsRunning = 4;
    private const int DoesNotExist = 1060, AlreadyRunning = 1056, NotActive = 1062, CannotAccept = 1061, SpecificError = 1066;

    public static ServiceState State
    {
        get
        {
            using var service = Open(Setup.Name, QueryStatus);
            return service == null ? ServiceState.Missing : service.Status.State == IsStopped ? ServiceState.Stopped : ServiceState.Running;
        }
    }

    public static bool Starts(string program)
    {
        const int longest = 8192;
        using var service = Open(Setup.Name, QueryConfig);
        if (service == null) return false;
        var memory = Marshal.AllocHGlobal(longest);
        try
        {
            if (!Native.QueryServiceConfigW(service.Value, memory, longest, out _)) throw Native.Failed("the settings of the service");
            var settings = Marshal.PtrToStructure<Native.ServiceSettings>(memory);
            return $"\"{program}\"".Equals(Marshal.PtrToStringUni(settings.Program), StringComparison.OrdinalIgnoreCase)
                && Account.Equals(Marshal.PtrToStringUni(settings.Account), StringComparison.OrdinalIgnoreCase);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    public static void Correct(string program)
    {
        const uint ownProcess = 0x10, asBefore = uint.MaxValue;
        using var service = Open(Setup.Name, ChangeConfig) ?? throw new InvalidOperationException("the service is missing");
        if (!Native.ChangeServiceConfigW(service.Value, ownProcess, asBefore, asBefore, $"\"{program}\"", null, 0, null, Account, "", null)) throw Native.Failed("the settings of the service");
    }

    public static void Add(string program)
    {
        const uint ownProcess = 0x10, automatic = 2, normalError = 1, description = 1, failureActions = 2;
        const int restart = 1;
        using var manager = new Handle(Native.OpenSCManagerW(null, null, Connect | Create), "the service manager");
        using var service = new Handle(Native.CreateServiceW(manager.Value, Setup.Name, Setup.Name, ChangeConfig | Start | Delete, ownProcess, automatic, normalError,
            $"\"{program}\"", null, 0, null, null, null), "the service");
        var text = Marshal.StringToHGlobalUni("Connects and disconnects the VPN for the app. Without it PassTunnel cannot connect.");
        var action = Marshal.AllocHGlobal(Marshal.SizeOf<Native.FailureAction>());
        try
        {
            var words = new Native.ServiceDescription { Text = text };
            // After each crash, a second later.
            Marshal.StructureToPtr(new Native.FailureAction { Type = restart, Delay = 1000 }, action, false);
            var actions = new Native.FailureActions { ResetPeriod = 0, Count = 1, Actions = action };
            if (Native.ChangeServiceConfig2W(service.Value, description, ref words) && Native.ChangeServiceConfig2W(service.Value, failureActions, ref actions)) return;
            var error = Native.Failed("the settings of the service");
            Native.DeleteService(service.Value);
            throw error;
        }
        finally
        {
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(action);
        }
    }

    /// From now on only administrators can send it the codes of `ServiceControl`.
    public static void Close()
    {
        const uint accessList = 0x4;
        var list = new RawSecurityDescriptor(ServiceControl.Access);
        var bytes = new byte[list.BinaryLength];
        list.GetBinaryForm(bytes, 0);
        using var service = Open(Setup.Name, WriteAccess) ?? throw new InvalidOperationException("the service is missing");
        if (!Native.SetServiceObjectSecurity(service.Value, accessList, bytes)) throw Native.Failed("the access to the service");
    }

    /// It connects nobody before `Admit`. An older one does not know the word.
    public static void Run()
    {
        using var service = Open(Setup.Name, Start | QueryStatus) ?? throw new InvalidOperationException("the service is missing");
        if (!Native.StartServiceW(service.Value, 1, [ServiceControl.WaitForSetup]) && Marshal.GetLastPInvokeError() != AlreadyRunning) throw Native.Failed("the service");
        var clock = Stopwatch.StartNew();
        while (service.Status.State is not (IsRunning or IsStopped))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("the service does not start");
            Thread.Sleep(200);
        }
        // One that crashes would be started again by Windows, as another process.
        var process = service.Status.ProcessId;
        Thread.Sleep(2000);
        var status = service.Status;
        if (status.State == IsRunning && status.ProcessId == process) return;
        throw new InvalidOperationException("the service does not keep running, exit code " + (status.ExitCode == SpecificError ? $"{status.ExitCode}/{status.SpecificExitCode}" : status.ExitCode));
    }

    /// An older service does not know it, and needs it not.
    public static void Admit()
    {
        using var service = Open(Setup.Name, UserDefinedControl);
        if (service != null) Native.ControlService(service.Value, ServiceControl.Admit, new byte[28]);
    }

    /// It ends a connection first and takes back its routes and DNS.
    /// <param name="keepFromConnecting">Null: a connection may end. Otherwise the service itself says whether there is one, in the same step in which it stops. This is for
    /// an older one, which cannot: null when there is a connection, and until it is closed none begins.</param>
    /// <returns>False: there is a connection, and nothing has happened.</returns>
    public static bool Halt(Action<string> say, Func<IDisposable?>? keepFromConnecting = null)
    {
        const uint synchronize = 0x100000, timeout = 0x102;
        using var service = Open(Setup.Name, Stop | UserDefinedControl | QueryStatus);
        if (service == null) return true;
        var id = service.Status.ProcessId;
        var process = id == 0 ? 0 : Native.OpenProcess(synchronize, false, id);
        try
        {
            var clock = Stopwatch.StartNew();
            if (!Stops(() => service.Status.State == IsStopped, code => Native.ControlService(service.Value, code, new byte[28]) ? 0 : Marshal.GetLastPInvokeError(), keepFromConnecting, say,
                () => clock.Elapsed, () => Thread.Sleep(200))) return false;
            // Its files are in use until then.
            if (process != 0 && Native.WaitForSingleObject(process, 30_000) == timeout) throw new TimeoutException("the process of the service does not end");
            return true;
        }
        finally { if (process != 0) Native.CloseHandle(process); }
    }

    /// <param name="send">Returns Windows' error, or 0.</param>
    internal static bool Stops(Func<bool> isStopped, Func<uint, int> send, Func<IDisposable?>? keepFromConnecting, Action<string> say, Func<TimeSpan> clock, Action pause)
    {
        const uint stop = 1, asks = ServiceControl.StopIfIdle;
        var (code, isAccepted) = (keepFromConnecting == null ? stop : asks, false);
        IDisposable? kept = null;
        try
        {
            while (!isStopped())
            {
                // Once it has said yes, it stops by itself. The ordinary stop would end whatever there is.
                if (!isAccepted)
                {
                    var error = send(code);
                    if (code == asks && error is 0 or (int)ServiceControl.Busy or (int)ServiceControl.NotImplemented)
                        say($"The code {asks} to the service: {error switch { 0 => "accepted, it stops", (int)ServiceControl.Busy => $"{error}, somebody is connected", _ => $"{error}, it does not know it" }}");
                    if (error == 0) isAccepted = code == asks;
                    else if (error is not (NotActive or CannotAccept))
                    {
                        if (code != asks || error is not ((int)ServiceControl.Busy or (int)ServiceControl.NotImplemented)) throw Native.Failed("the service", error);
                        if (error == ServiceControl.Busy || (kept = keepFromConnecting!()) == null) return false;
                        code = stop;
                        continue;
                    }
                }
                if (clock() > TimeSpan.FromSeconds(60)) throw new TimeoutException("the service does not stop");
                pause();
            }
            return true;
        }
        finally { kept?.Dispose(); }
    }

    /// Windows only marks a service as deleted while anybody has it open.
    public static void Remove(string name)
    {
        const int markedForDelete = 1072;
        using (var service = Open(name, Delete))
        {
            if (service == null) return;
            if (!Native.DeleteService(service.Value) && Marshal.GetLastPInvokeError() != markedForDelete) throw Native.Failed("the service");
        }
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(15); Thread.Sleep(200))
        {
            using var left = Open(name, QueryStatus);
            if (left == null) return;
        }
        throw new TimeoutException("the entry of the service is still in use by another program");
    }

    private static Handle? Open(string name, uint access)
    {
        using var manager = new Handle(Native.OpenSCManagerW(null, null, Connect), "the service manager");
        var service = Native.OpenServiceW(manager.Value, name, access);
        return service == 0 && Marshal.GetLastPInvokeError() == DoesNotExist ? null : new Handle(service, "the service");
    }

    private sealed class Handle(nint value, string what) : IDisposable
    {
        public nint Value { get; } = value != 0 ? value : throw Native.Failed(what);

        public Native.ServiceStatus Status => Native.QueryServiceStatusEx(Value, 0, out var status, Marshal.SizeOf<Native.ServiceStatus>(), out _)
            ? status : throw Native.Failed("the state of the service");

        public void Dispose() => Native.CloseServiceHandle(Value);
    }
}
