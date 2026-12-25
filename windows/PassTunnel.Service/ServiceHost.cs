using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.Service;

/// The Windows service. When it refuses to start, its service-specific exit code says why.
internal static class ServiceHost
{
    public const string Name = "PassTunnel";

    private const string CoreName = "PassTunnelServiceCore.dll";

    private enum ExitCode : uint { Ok = 0, NotSystem = 1, UntrustedPath = 2, NoGroup = 3, PipeNameTaken = 4, Failed = 5, NoCore = 6 }

    private const uint StartPending = 2, StopPending = 3, Running = 4, Stopped = 1;

    // Static, so that the callbacks stay alive as long as Windows may call them.
    private static readonly Native.ServiceMain Main = ServiceMain;
    private static readonly Native.ServiceHandler Handler = Control;
    private static readonly CancellationTokenSource Stop = new();
    private static readonly TimeSpan OwnerCheck = TimeSpan.FromSeconds(5);
    private static readonly object OwnerCheckRuns = new();
    private static IntPtr handle;
    private static volatile SessionManager? sessions;

    public static int Run()
    {
        if (Native.StartServiceCtrlDispatcherW([new() { Name = Name, Main = Main }, default])) return 0;
        Console.Error.WriteLine("Only the Windows service manager can start this.");
        return 1;
    }

    private static void ServiceMain(uint count, IntPtr arguments)
    {
        handle = Native.RegisterServiceCtrlHandlerExW(Name, Handler, IntPtr.Zero);
        SetStatus(StartPending);
        ExitCode exit;
        try { exit = Serve(); }
        catch (Exception e)
        {
            Log.Write(e.ToString());
            exit = ExitCode.Failed;
        }
        Log.Write($"service stops: {exit}");
        SetStatus(Stopped, exit);
    }

    private static ExitCode Serve()
    {
        using (var self = WindowsIdentity.GetCurrent())
            if (!self.IsSystem) return ExitCode.NotSystem;

        StateDirectory state;
        try
        {
            TrustedPath.Check(new DirectoryInfo(AppContext.BaseDirectory));
            state = new StateDirectory();
        }
        catch (RefusedException) { return ExitCode.UntrustedPath; }
        Log.Write("service starts");

        SecurityIdentifier group;
        try
        {
            group = (SecurityIdentifier)new NTAccount(Environment.MachineName, Membership.Group).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException) { return ExitCode.NoGroup; }

        PassTunnelCore core;
        try { core = LoadCore(); }
        catch (Exception e)
        {
            Log.Write($"{CoreName}: {e.Message}");
            return ExitCode.NoCore;
        }

        // What a crashed service left. If it cannot be removed now, every connect tries again and is refused.
        state.Connections.UndoAll();

        var manager = new SessionManager(
            core, (owner, config, credentials, adapter, profile) => new Session(owner, config, credentials, state, state.Connections.Slots[adapter - 1], profile),
            TunnelAdapter.There, WindowsSession.UserOf, Membership.Read, () => UpdateDesk.IsBeingInstalled,
            (owner, target, profile) => new ConnectSession(owner, target, ConnectSurroundings.OfThisComputer(state), state.Connections.Slots[^1], profile), () => TapAdapter.Problem(TunnelAdapter.Recorded));
        if (UpdateDesk.IsBeingInstalled) Log.Write("an installer is at work, so nobody connects until it is done");
        sessions = manager;
        var updates = UpdateDesk.OfThisComputer(manager, state);
        updates.Clear();
        var forMembers = new PipeServer(manager, updates, PipeClient.PipeName, Pipe.SecurityForMembers(group.Value), group.Value, new(perUser: 8, total: 64));
        // A share of its own: whoever is no member can open this one, and must take nothing from those who are.
        var forNewMembers = new PipeServer(manager, updates, PipeClient.NewMembersPipeName, Pipe.SecurityForNewMembers, group.Value, new(perUser: 4, total: 16));
        try { forMembers.Start(); }
        catch (Win32Exception e)
        {
            Log.Write($"pipe: error {e.NativeErrorCode}");
            return ExitCode.PipeNameTaken;
        }
        // The service starts without the second one, too: members can do without it. `Run` goes on trying, and says why.
        try { forNewMembers.Start(); }
        catch (Win32Exception) { }
        using (forMembers)
        using (forNewMembers)
        using (new Timer(_ => CheckOwner(manager), null, OwnerCheck, OwnerCheck))
        {
            SetStatus(Running);
            try { Task.WhenAll(forMembers.Run(Stop.Token), forNewMembers.Run(Stop.Token)).GetAwaiter().GetResult(); }
            finally { manager.Shutdown(); }
        }
        return ExitCode.Ok;
    }

    private static void CheckOwner(SessionManager manager)
    {
        // Windows can take longer to answer than until the next time.
        if (!Monitor.TryEnter(OwnerCheckRuns)) return;
        // An exception on a timer's thread would end the service.
        try { manager.CheckOwner(); }
        catch (Exception e) { Log.Write($"owner of the sessions: {e.Message}"); }
        finally { Monitor.Exit(OwnerCheckRuns); }
    }

    /// Its folder is the service's own, which was checked. Windows looks for the Visual C++ runtime there and in System32 only.
    private static PassTunnelCore LoadCore()
    {
        var path = Path.Combine(AppContext.BaseDirectory, CoreName);
        TrustedPath.Check(new FileInfo(path));
        var core = new PassTunnelCore(path);
        return core.IsForService ? core : throw new InvalidOperationException("not the service's library");
    }

    private static uint Control(uint control, uint type, IntPtr data, IntPtr context)
    {
        const uint stop = 1, interrogate = 4, shutdown = 5, sessionChange = 14, notImplemented = 120;
        if (control == interrogate) return 0;
        if (control == sessionChange)
        {
            // Windows waits for this function and must not wait for a lock.
            if (WindowsSession.SignedOutOf(type, data) is { } place && sessions is { } manager)
                ThreadPool.QueueUserWorkItem(_ => manager.SignedOut(place));
            return 0;
        }
        if (control is not (stop or shutdown)) return notImplemented;
        SetStatus(StopPending);
        Stop.Cancel();
        return 0;
    }

    private static void SetStatus(uint state, ExitCode exit = ExitCode.Ok)
    {
        const uint ownProcess = 0x10, acceptStop = 0x1, acceptShutdown = 0x4, acceptSessionChange = 0x80, serviceSpecificError = 1066;
        var status = new Native.ServiceStatus
        {
            Type = ownProcess,
            State = state,
            Accepted = state == Running ? acceptStop | acceptShutdown | acceptSessionChange : 0,
            ExitCode = exit == ExitCode.Ok ? 0 : serviceSpecificError,
            SpecificExitCode = (uint)exit,
            WaitHint = state is StartPending or StopPending ? 30_000u : 0
        };
        Native.SetServiceStatus(handle, ref status);
    }
}
