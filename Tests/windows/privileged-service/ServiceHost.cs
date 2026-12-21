using System.ComponentModel;
using System.Security.Principal;

namespace PassTunnel.WindowsPrototype;

/// The Windows service. When it refuses to start, its service-specific exit code says why.
internal static class ServiceHost
{
    public const string Name = "PassTunnelPrototype";

    private enum ExitCode : uint { Ok = 0, NotSystem = 1, UntrustedPath = 2, NoGroup = 3, PipeNameTaken = 4, Failed = 5 }

    private const uint StartPending = 2, StopPending = 3, Running = 4, Stopped = 1;

    // Static, so that the callbacks stay alive as long as Windows may call them.
    private static readonly Native.ServiceMain Main = ServiceMain;
    private static readonly Native.ServiceHandler Handler = Control;
    private static readonly CancellationTokenSource Stop = new();
    private static IntPtr handle;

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
            group = (SecurityIdentifier)new NTAccount(Environment.MachineName, Pipe.Group).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException) { return ExitCode.NoGroup; }

        // What a crashed service left. If it cannot be removed now, every connect tries again and is refused.
        try { state.RemoveLeftovers(); }
        catch (Exception e) { Log.Write(e.Message); }

        var sessions = new SessionManager(state);
        PipeServer server;
        try { server = new PipeServer(sessions, Pipe.SecurityFor(group)); }
        catch (Win32Exception e)
        {
            Log.Write($"pipe: error {e.NativeErrorCode}");
            return ExitCode.PipeNameTaken;
        }
        using (server)
        {
            SetStatus(Running);
            try { server.Run(Stop.Token).GetAwaiter().GetResult(); }
            finally { sessions.Shutdown(); }
        }
        return ExitCode.Ok;
    }

    private static uint Control(uint control, uint type, IntPtr data, IntPtr context)
    {
        const uint stop = 1, interrogate = 4, shutdown = 5, notImplemented = 120;
        if (control == interrogate) return 0;
        if (control is not (stop or shutdown)) return notImplemented;
        SetStatus(StopPending);
        Stop.Cancel();
        return 0;
    }

    private static void SetStatus(uint state, ExitCode exit = ExitCode.Ok)
    {
        const uint ownProcess = 0x10, acceptStop = 0x1, acceptShutdown = 0x4, serviceSpecificError = 1066;
        var status = new Native.ServiceStatus
        {
            Type = ownProcess,
            State = state,
            Accepted = state == Running ? acceptStop | acceptShutdown : 0,
            ExitCode = exit == ExitCode.Ok ? 0 : serviceSpecificError,
            SpecificExitCode = (uint)exit,
            WaitHint = state is StartPending or StopPending ? 30_000u : 0
        };
        Native.SetServiceStatus(handle, ref status);
    }
}
