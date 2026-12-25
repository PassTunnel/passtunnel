using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// This computer. The places are fixed: nothing here comes from a user who is not an administrator.
internal sealed partial class WindowsMachine(Action<string> say) : IMachine
{
    private const string RecordKey = InstalledVersion.Key;
    private const string State = "state";
    private static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string System32 = Environment.SystemDirectory;

    /// Windows Server 2022, and Windows 11: which of the two drivers fits, decided as OpenVPN's own installer does.
    private const int NewerNetworkFramework = 20348;

    /// A folder that only administrators can even read. The installer makes it, runs this program in it and takes it away.
    public static readonly string Result = Path.Combine(Programs, Setup.Name + ".setup", "result.txt");

    /// That program while an installer runs, which goes on when only the installer is ended.
    public static List<Process> SetupsOfInstallers => ProcessesOf(Path.Combine(Path.GetDirectoryName(Result)!, "PassTunnel.Setup.exe"));

    /// The lock of `OPEN_TOOLS` in PassTunnel.nsi.
    public IDisposable? KeepOthersOut()
    {
        var folder = Path.GetDirectoryName(Result)!;
        var clock = Stopwatch.StartNew();
        return Alone(Take, () =>
        {
            var setups = SetupsOfInstallers;
            foreach (var setup in setups) setup.Dispose();
            return setups.Count > 0;
        }, () => clock.Elapsed, () => Thread.Sleep(1000));

        IDisposable? Take()
        {
            try
            {
                if (!Directory.Exists(folder)) new DirectoryInfo(folder).Create(ForAdministrators);
                return new Lock(new(Path.Combine(folder, InstalledVersion.Lock), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose), folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <param name="take">Null while an installer has the lock.</param>
    /// <param name="hasSetup">Whether the setup of an installer runs. It goes on when only the installer is ended, and that one's lock is gone then.</param>
    internal static IDisposable? Alone(Func<IDisposable?> take, Func<bool> hasSetup, Func<TimeSpan> clock, Action pause)
    {
        IDisposable? taken = null;
        for (; (taken ??= take()) == null || hasSetup(); pause())
        {
            if (clock() < TimeSpan.FromMinutes(30)) continue;
            taken?.Dispose();
            return null;
        }
        return taken;
    }

    private sealed class Lock(FileStream file, string folder) : IDisposable
    {
        public void Dispose()
        {
            file.Dispose();
            // What an installer that was ended has left there, the next one deletes.
            try { Directory.Delete(folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// Nobody else can even read what is in a folder with it.
    public static DirectorySecurity ForAdministrators
    {
        get
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
            return security;
        }
    }

    public static string App => Path.Combine(FolderOf(Place.Installed), "PassTunnel.exe");
    /// Where the service puts an update that it has taken from a user. Administrators alone can open it.
    public static string Staged => Path.Combine(FolderOf(Place.Installed), State, "update");
    public static string InstalledSetup => Path.Combine(FolderOf(Place.Installed), "PassTunnel.Setup.exe");
    private static string Command => Path.Combine(FolderOf(Place.Installed), "bin", "passtunnel.exe");

    private static string OpenVpn => Path.Combine(FolderOf(Place.Installed), "openvpn", "openvpn.exe");
    private static string Connect => Path.Combine(FolderOf(Place.Installed), "connect", "passtunnel-connect.exe");

    private static string FolderOf(Place place) => Path.Combine(Programs, Setup.Name + place switch { Place.New => ".new", Place.Old => ".old", Place.Undone => ".undone", _ => "" });

    public void Say(string text) => say(text);

    public string? Unsupported
    {
        get
        {
            const int oldest = 17763;
            if (RuntimeInformation.OSArchitecture != Architecture.X64) return "This version of PassTunnel is for PCs with an x64 processor.";
            return Environment.OSVersion.Version.Build < oldest ? "PassTunnel needs Windows 10 version 1809 or later." : null;
        }
    }

    // MARK: the record

    public Record Record
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(RecordKey);
            return key == null ? new() : RecordValues.Read(name => key.GetValue(name));
        }
        set
        {
            using var key = Registry.LocalMachine.CreateSubKey(RecordKey);
            RecordValues.Write(value, (name, content) =>
            {
                if (content == null) key.DeleteValue(name, throwOnMissingValue: false);
                else key.SetValue(name, content);
            }, key.Flush);
        }
    }

    public void DeleteRecord() => Registry.LocalMachine.DeleteSubKeyTree(RecordKey, throwOnMissingSubKey: false);

    // MARK: the files

    public bool Exists(Place place) => Directory.Exists(FolderOf(place));

    public void Move(Place from, Place to)
    {
        try { Patiently(() => Directory.Move(FolderOf(from), FolderOf(to))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Opened since `Holders` was asked.
            var programs = ProgramsWith(FolderOf(from));
            throw new IOException(e.Message + (programs.Count == 0 ? " Perhaps a program has one of its folders open, such as a command line." : $" In use by {string.Join(", ", programs)}."), e);
        }
    }

    public void Delete(Place place) => Patiently(() => { if (Exists(place)) Directory.Delete(FolderOf(place), recursive: true); });
    public string? Damage(Place place) => Exists(place) ? FileList.Damage(FolderOf(place)) : "the folder is missing";

    public void MoveState(Place from, Place to)
    {
        var (source, target) = (Path.Combine(FolderOf(from), State), Path.Combine(FolderOf(to), State));
        if (Directory.Exists(source) && Exists(to) && !Directory.Exists(target)) Patiently(() => Directory.Move(source, target));
    }

    /// A virus scanner can have a file open that was just written or run.
    public static void Patiently(Action action)
    {
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(500))
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed < TimeSpan.FromSeconds(15)) { }
        }
    }

    public void Protect(Place place)
    {
        var root = new DirectoryInfo(FolderOf(place));
        var security = new DirectorySecurity();
        // SYSTEM and administrators everything, users read and run; nothing from Program Files, where installers of others change rights.
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)");
        root.SetAccessControl(security);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        foreach (var entry in root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if (entry is DirectoryInfo directory)
            {
                var owner = new DirectorySecurity();
                owner.SetOwner(administrators);
                directory.SetAccessControl(owner);
            }
            else
            {
                var owner = new FileSecurity();
                owner.SetOwner(administrators);
                ((FileInfo)entry).SetAccessControl(owner);
            }
        }
    }

    // MARK: other programs

    public IReadOnlyList<string> Holders
    {
        get
        {
            var clock = Stopwatch.StartNew();
            return Settled(() => ProgramsWith(FolderOf(Place.Installed)), () => clock.Elapsed, () => Thread.Sleep(500));
        }
    }

    /// A virus scanner that looks at a file is gone in a moment. Windows can take a minute for its answer, and whoever it names may have ended by then
    /// (issue #440). So one look is never enough, however long it took.
    internal static IReadOnlyList<string> Settled(Func<IReadOnlyList<string>> look, Func<TimeSpan> clock, Action pause)
    {
        for (var isFirst = true; ; isFirst = false)
        {
            var programs = look();
            if (programs.Count == 0 || !isFirst && clock() > TimeSpan.FromSeconds(10)) return programs;
            pause();
        }
    }

    /// Whoever has a file below this folder open and does not come from the installed one. Windows tells nothing about folders that are open.
    private static List<string> ProgramsWith(string folder)
    {
        const int moreData = 234;
        if (!Directory.Exists(folder)) return [];
        string[] files = [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)];
        if (files.Length == 0) return [];
        Check(Native.RmStartSession(out var session, 0, new char[33]));
        try
        {
            Check(Native.RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null));
            var programs = new Native.AffectedProgram[16];
            var count = (uint)programs.Length;
            int error;
            while ((error = Native.RmGetList(session, out var needed, ref count, programs, out _)) == moreData)
            {
                programs = new Native.AffectedProgram[needed + 8];
                count = (uint)programs.Length;
            }
            Check(error);
            var installed = FolderOf(Place.Installed) + Path.DirectorySeparatorChar;
            return [.. programs.Take((int)count).Where(program => Runs(program.Process)).Where(program => PathOf(program.Process.Id)?.StartsWith(installed, StringComparison.OrdinalIgnoreCase) != true).Select(NameOf).Distinct()];
        }
        finally { _ = Native.RmEndSession(session); }

        static void Check(int error)
        {
            if (error != 0) throw Native.Failed("the search for programs that use the files", error);
        }
    }

    private static unsafe string NameOf(Native.AffectedProgram program)
    {
        var name = Path.GetFileName(PathOf(program.Process.Id)) ?? new string(program.Name);
        return $"{(string.IsNullOrWhiteSpace(name) ? "a program without a name" : name)} (process {program.Process.Id})";
    }

    /// Whether it is still that process, and not one that has ended or a later one with its number. One that Windows does not let us ask counts as running.
    internal static bool Runs(Native.UniqueProcess process)
    {
        const uint queryLimited = 0x1000;
        const int noSuchProcess = 87;
        const uint stillActive = 259;
        var handle = Native.OpenProcess(queryLimited, false, process.Id);
        if (handle == 0) return Marshal.GetLastPInvokeError() != noSuchProcess;
        try
        {
            if (Native.GetProcessTimes(handle, out var created, out _, out _, out _)
                && ((uint)created != process.StartLow || (uint)(created >> 32) != process.StartHigh)) return false;
            return !Native.GetExitCodeProcess(handle, out var code) || code == stillActive;
        }
        finally { Native.CloseHandle(handle); }
    }

    // MARK: the app

    public void CloseApp()
    {
        var running = ProcessesOf(App);
        // The command has nothing to lose. It is over in a moment, unless something holds it up.
        var commands = Commands;
        if (running.Count + commands.Count == 0) return;
        using var self = Process.GetCurrentProcess();
        if (running.Any(process => process.SessionId == self.SessionId)) Update.NoteApp();
        AskToClose(running.Where(process => process.SessionId == self.SessionId));
        foreach (var session in running.Select(process => process.SessionId).Where(session => session != self.SessionId && session != 0).Distinct()) Tell((uint)session);
        // Whoever did not listen. The windows and files of other people belong to other users.
        Person.ReachOthers();
        foreach (var process in running.Concat(commands))
        {
            using (process)
            {
                if (process.WaitForExit(TimeSpan.FromSeconds(1))) continue;
                process.Kill();
                if (!process.WaitForExit(TimeSpan.FromSeconds(15))) throw new TimeoutException("the app does not end");
            }
        }
    }

    /// And the sign-in for AnyConnect, which the app starts. The service starts the same program for a connection, in session 0.
    private static List<Process> Commands => [.. ProcessesOf(Command), .. ProcessesOf(Connect).Where(process => process.SessionId != 0)];
    private static List<Process> Connections => [.. ProcessesOf(OpenVpn), .. ProcessesOf(Connect).Where(process => process.SessionId == 0)];

    /// Those of the silent update itself have a minute: the app ends when the installer has started, and `passtunnel update` too.
    public bool AppEnds()
    {
        Person.ReachOthers();
        for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(500))
        {
            if (ProcessesOf(App).Count + Commands.Count == 0) return true;
            if (clock.Elapsed > TimeSpan.FromMinutes(1)) return false;
        }
    }

    /// In the Windows session where this runs, not in that of somebody else.
    public static bool IsAppRunning
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return RunsAppIn(self.SessionId);
        }
    }

    public static bool RunsAppIn(int session) => ProcessesOf(App).Any(process => process.SessionId == session);
    public static bool RunsAppBeside(int session) => ProcessesOf(App).Any(process => process.SessionId != session);

    private static List<Process> ProcessesOf(string program) =>
        [.. Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program)).Where(process => program.Equals(PathOf((uint)process.Id), StringComparison.OrdinalIgnoreCase))];

    /// As Windows does before an update, so that the app can still clear a copied code from the clipboard. By their numbers: with the name of the
    /// file, Windows would also close Explorer, a backup or a virus scanner that has it open. Waits for up to 30 seconds.
    private static void AskToClose(IEnumerable<Process> processes)
    {
        var numbers = processes.Select(NumberOf).OfType<Native.UniqueProcess>().ToArray();
        if (numbers.Length == 0 || Native.RmStartSession(out var session, 0, new char[33]) != 0) return;
        try
        {
            if (Native.RmRegisterResources(session, 0, null, (uint)numbers.Length, numbers, 0, null) == 0) _ = Native.RmShutdown(session, 0, 0);
        }
        finally { _ = Native.RmEndSession(session); }
    }

    /// Windows cannot ask a program in another session. So the person there gets a message, and half a minute.
    private static void Tell(uint session)
    {
        const uint isInformation = 0x40;
        const string text = "An administrator installs or removes PassTunnel on this PC. PassTunnel closes now, and a connection ends.";
        _ = Native.WTSSendMessageW(0, session, Setup.Name, Setup.Name.Length * sizeof(char), text, text.Length * sizeof(char), isInformation, 30, out _, true);
    }

    internal static Native.UniqueProcess? NumberOf(Process process)
    {
        const uint queryLimited = 0x1000;
        var handle = Native.OpenProcess(queryLimited, false, (uint)process.Id);
        if (handle == 0) return null;
        try
        {
            return Native.GetProcessTimes(handle, out var created, out _, out _, out _)
                ? new Native.UniqueProcess { Id = (uint)process.Id, StartLow = (uint)created, StartHigh = (uint)(created >> 32) } : null;
        }
        finally { Native.CloseHandle(handle); }
    }

    private static string? PathOf(uint process)
    {
        const uint queryLimited = 0x1000;
        var handle = Native.OpenProcess(queryLimited, false, process);
        if (handle == 0) return null;
        try
        {
            var name = new char[1024];
            var size = name.Length;
            return Native.QueryFullProcessImageNameW(handle, 0, name, ref size) ? new string(name, 0, size) : null;
        }
        finally { Native.CloseHandle(handle); }
    }

    // MARK: the service

    /// The service runs one program for each. Before that it can prepare the adapter for some seconds, and has the log open already: one file for all connections, also those with a log of their own.
    public bool HasConnection
    {
        get
        {
            Person.ReachOthers();
            return Connections.Count > 0 || IsWritten(Path.Combine(FolderOf(Place.Installed), State, "openvpn.log"));
        }
    }

    private const int SharingViolation = unchecked((int)0x80070020);

    /// Whether a program has it open to write. Whoever reads it does not count.
    private static bool IsWritten(string path)
    {
        try
        {
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose();
            return false;
        }
        catch (IOException e) { return e.HResult == SharingViolation; }
    }

    /// As long as this is open, the service cannot begin a connection, on no adapter: it opens this log to write before anything else.
    /// <returns>Null when there is one.</returns>
    private FileStream? KeepFromConnecting()
    {
        FileStream log;
        try { log = new FileStream(Path.Combine(FolderOf(Place.Installed), State, "openvpn.log"), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read); }
        catch (IOException e) when (e.HResult == SharingViolation) { return null; }
        if (Connections.Count == 0) return log;
        log.Dispose();
        return null;
    }

    private static string ServiceProgram => Path.Combine(FolderOf(Place.Installed), "PassTunnel.Service.exe");
    public ServiceState Service => WindowsService.State;
    public bool IsServiceOurs => WindowsService.Starts(ServiceProgram);
    public void CorrectService() => WindowsService.Correct(ServiceProgram);
    public void CreateService() => WindowsService.Add(ServiceProgram);
    public void DeleteService() => WindowsService.Remove(Setup.Name);
    public void StartService() => WindowsService.Run();
    public void StopService() => WindowsService.Halt(say);
    public bool StopIdleService() => WindowsService.Halt(say, KeepFromConnecting);

    // MARK: the driver

    /// Windows keeps a copy of the .inf of each driver package that was added.
    public IReadOnlyList<Driver> Drivers => DriversBy(DriverFile.Read);
    public IReadOnlyList<Driver> TapDrivers => DriversBy(DriverFile.ReadTap);

    private static List<Driver> DriversBy(Func<string, string, Driver?> read)
    {
        var drivers = new List<Driver>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF"), "oem*.inf"))
        {
            if (read(Path.GetFileName(path).ToLowerInvariant(), File.ReadAllText(path)) is { } driver) drivers.Add(driver);
        }
        return drivers;
    }

    private static string DriverPath(Place place) =>
        Path.Combine(FolderOf(place), "driver", Environment.OSVersion.Version.Build >= NewerNetworkFramework ? "win11" : "win10", "ovpn-dco.inf");

    public Version DriverOf(Place place) => DriverFile.Read("", File.ReadAllText(DriverPath(place)))?.Version ?? throw new InvalidDataException("the driver has no version");

    private static string TapDriverPath(Place place) => Path.Combine(FolderOf(place), "driver", "tap", "OemVista.inf");
    public Version TapDriverOf(Place place) => DriverFile.ReadTap("", File.ReadAllText(TapDriverPath(place)))?.Version ?? throw new InvalidDataException("the driver has no version");

    public void AddDriver(Place place, bool updates)
    {
        AddDriver(DriverPath(place), updates);
        var version = DriverOf(place);
        if (!Drivers.Any(driver => driver.Version == version)) throw new InvalidOperationException("Windows did not take the driver");
    }

    public void AddTapDriver(Place place)
    {
        AddDriver(TapDriverPath(place), updates: false);
        var version = TapDriverOf(place);
        if (!TapDrivers.Any(driver => driver.Version == version)) throw new InvalidOperationException("Windows did not take the driver");
    }

    private void AddDriver(string path, bool updates)
    {
        const int nothingToDo = 259;
        Run(Path.Combine(System32, "pnputil.exe"), ["/add-driver", path, .. updates ? ["/install"] : Array.Empty<string>()], RestartNeeded, nothingToDo);
    }

    public void DeleteDriver(Driver driver) => Run(Path.Combine(System32, "pnputil.exe"), ["/delete-driver", driver.Name], RestartNeeded);

    public void DeleteDriverRest()
    {
        WindowsService.Remove(AdapterDevice.HardwareId);
        File.Delete(Path.Combine(System32, "drivers", "ovpn-dco.sys"));
    }

    public void DeleteTapDriverRest()
    {
        WindowsService.Remove("tap0901");
        File.Delete(Path.Combine(System32, "drivers", "tap0901.sys"));
    }

    /// What the part of OpenVPN's installer that brings this driver leaves in the registry, until it takes the driver away again.
    public bool HasOpenVpnTap
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\tap0901");
            return key != null;
        }
    }

    public bool HasOpenVpn
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OpenVPN");
            return key?.GetValue("ovpn-dco") != null;
        }
    }

    // MARK: the adapter

    public IReadOnlyList<Adapter> Adapters
    {
        get
        {
            using var networks = Registry.LocalMachine.OpenSubKey(AdapterDevice.Networks);
            var adapters = new List<Adapter>();
            foreach (var name in networks?.GetSubKeyNames() ?? [])
            {
                if (!Guid.TryParseExact(name, "B", out var id)) continue;
                using var connection = networks!.OpenSubKey($@"{name}\Connection");
                if (connection?.GetValue("Name") is not string title) continue;
                var device = AdapterDevice.Of(id);
                adapters.Add(new(id, title, device != null, device is { IsOpenVpn: true }, device?.Inf, device is { IsTap: true }));
            }
            return adapters;
        }
    }

    private static string AdapterTool => Path.Combine(FolderOf(Place.Installed), "openvpn", "tapctl.exe");

    public Guid CreateAdapter(string name) => CreateAdapter(name, AdapterDevice.HardwareId);
    public Guid CreateTapAdapter(string name) => CreateAdapter(name, AdapterDevice.TapHardwareId);

    private Guid CreateAdapter(string name, string hardware)
    {
        var clock = Stopwatch.StartNew();
        return Added(() => MakeAdapter(name, hardware), () =>
        {
            foreach (var half in Adapters.Where(adapter => (adapter.IsOpenVpn || adapter.IsTap) && adapter.IsThere && adapter.Name == name)) DeleteAdapter(half.Id);
        }, () => clock.Elapsed, Wait);
    }

    public void DeleteAdapter(Guid id)
    {
        var clock = Stopwatch.StartNew();
        Removed(() => RemoveAdapter(id), () => Adapters.Any(adapter => adapter.Id == id), () => clock.Elapsed, Wait);
    }

    /// Windows can say no while it is still busy with the device before this one: "The data is invalid", less than a second after another adapter was
    /// removed (run 51724436751).
    private static readonly TimeSpan DevicePatience = TimeSpan.FromSeconds(10);

    private void Wait(Exception problem)
    {
        say($"Windows did not do it yet, so once more: {problem.Message}");
        Thread.Sleep(1000);
    }

    /// <param name="isThere">Whether anything is left of it. If not, it does not matter what the last try said.</param>
    /// <param name="pause">Called with what went wrong, before the next try.</param>
    internal static void Removed(Action remove, Func<bool> isThere, Func<TimeSpan> clock, Action<Exception> pause)
    {
        while (true)
        {
            try
            {
                remove();
                return;
            }
            // One that hangs has had its time.
            catch (Exception e) when (e is not TimeoutException)
            {
                if (!isThere()) return;
                if (clock() >= DevicePatience) throw;
                pause(e);
            }
        }
    }

    /// <param name="clear">Takes away what a try has left, so that the next one finds the name free.</param>
    internal static Guid Added(Func<Guid> add, Action clear, Func<TimeSpan> clock, Action<Exception> pause)
    {
        while (true)
        {
            try { return add(); }
            catch (Exception e) when (e is not TimeoutException && clock() < DevicePatience)
            {
                clear();
                pause(e);
            }
        }
    }

    private Guid MakeAdapter(string name, string hardware)
    {
        var output = Run(AdapterTool, ["create", "--name", name, "--hwid", hardware]);
        return Guid.TryParse(FirstGuid().Match(output).Value, out var id) ? id : throw new InvalidOperationException($"tapctl names no adapter: {output.Trim()}");
    }

    private void RemoveAdapter(Guid id)
    {
        if (Adapters.FirstOrDefault(adapter => adapter.Id == id && adapter.IsThere) is { } there)
        {
            // Without a driver Windows does not count it as a network adapter, and tapctl does not find it.
            if (there.Driver != null) Run(AdapterTool, ["delete", id.ToString("B")]);
            else RemoveDevice(id);
        }
        // Windows can keep the name, and then gives it to no other adapter.
        if (Adapters.Any(adapter => adapter.Id == id && !adapter.IsThere))
            Registry.LocalMachine.DeleteSubKeyTree($@"{AdapterDevice.Networks}\{id:B}", throwOnMissingSubKey: false);
    }

    /// The driver looks for this setting when the device starts. If it is a number, and whatever that number is, everybody may open the adapter (`tapReadConfiguration`
    /// in adapter.c), otherwise only SYSTEM and administrators. It has to be there all the same, as something else: when the driver is updated, Windows adds what is
    /// missing with the driver's own "1", and leaves what is there (runs 51747760364 and 51748475668).
    public void CloseTapAdapter(Guid id)
    {
        const string setting = "AllowNonAdmin";
        var instance = AdapterDevice.Of(id)?.Instance ?? throw new InvalidOperationException("the adapter is not there");
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}");
        using var settings = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{device?.GetValue("Driver")}", writable: true);
        if (settings == null) throw new InvalidOperationException("the adapter has no settings");
        if (settings.GetValue(setting) is byte[]) return;
        settings.DeleteValue(setting, throwOnMissingValue: false);
        settings.SetValue(setting, new byte[] { 0 }, RegistryValueKind.Binary);
        Change(id, (nint devices, ref Native.DeviceInfo device) =>
        {
            const uint changeSettings = 0x12;
            var restart = new Native.PropertyChange { HeaderSize = 8, Function = changeSettings, Change = 3, Scope = 2 };
            return Native.SetupDiSetClassInstallParamsW(devices, ref device, ref restart, Marshal.SizeOf(restart)) && Native.SetupDiCallClassInstaller(changeSettings, devices, ref device);
        });
    }

    private static void RemoveDevice(Guid id) => Change(id, (nint devices, ref Native.DeviceInfo device) => Native.DiUninstallDevice(0, devices, ref device, 0, 0));

    private delegate bool DeviceChange(nint devices, ref Native.DeviceInfo device);

    private static void Change(Guid id, DeviceChange change)
    {
        if (AdapterDevice.Of(id)?.Instance is not { } instance) return;
        var devices = Native.SetupDiCreateDeviceInfoList(0, 0);
        if (devices == -1) throw Native.Failed("the list of devices");
        try
        {
            var device = new Native.DeviceInfo { Size = Marshal.SizeOf<Native.DeviceInfo>() };
            if (!Native.SetupDiOpenDeviceInfoW(devices, instance, 0, 0, ref device)) throw Native.Failed($"the device {instance}");
            // At the last moment, because the next step cannot be taken back.
            if (AdapterDevice.Of(id) is not { } now || !now.IsOpenVpn && !now.IsTap || now.Instance != instance) throw new InvalidOperationException($"the device {instance} is not the adapter's any more");
            if (!change(devices, ref device)) throw Native.Failed($"the device {instance}");
        }
        finally { Native.SetupDiDestroyDeviceInfoList(devices); }
    }

    [GeneratedRegex(@"\{[0-9A-Fa-f-]{36}\}")]
    private static partial Regex FirstGuid();

    // MARK: the group

    public bool HasGroup => LocalGroup.Exists;
    public void CreateGroup() => LocalGroup.Add();
    public void DeleteGroup() => LocalGroup.Remove();
    public bool HasMembers => LocalGroup.HasKnownMembers;
    public bool IsMember(User user) => LocalGroup.Contains(user.Sid);
    public void AddMember(User user) => LocalGroup.AddMember(user.Sid);
    public void RemoveMember(User user) => LocalGroup.RemoveMember(user.Sid);

    // MARK: what else can be left

    public void DeleteNameRules()
    {
        var found = false;
        foreach (var place in new[] { @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig", @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig" })
        {
            using var rules = Registry.LocalMachine.OpenSubKey(place, writable: true);
            foreach (var name in rules?.GetSubKeyNames() ?? [])
            {
                if (!name.StartsWith("PassTunnel-", StringComparison.Ordinal)) continue;
                rules!.DeleteSubKeyTree(name);
                found = true;
            }
        }
        if (found) Run(Path.Combine(System32, "sc.exe"), ["control", "Dnscache", "paramchange"]);
    }

    public void DeleteStartEntries()
    {
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run", approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        foreach (var user in Registry.Users.GetSubKeyNames())
        {
            if (user.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase)) continue;
            using var entries = Registry.Users.OpenSubKey($@"{user}\{run}", writable: true);
            // Not one of another program with the same name.
            if (entries?.GetValue(Setup.Name) is not string command || !command.Contains(App, StringComparison.OrdinalIgnoreCase)) continue;
            entries.DeleteValue(Setup.Name);
            using var states = Registry.Users.OpenSubKey($@"{user}\{approved}", writable: true);
            states?.DeleteValue(Setup.Name, throwOnMissingValue: false);
        }
    }

    public void DeleteUpdate() => Update.Delete();

    public bool HasDesktop => Person.HasDesktop;

    public void DeleteProfiles()
    {
        // Not the program that runs now: only administrators can read that one.
        var code = Person.Run(InstalledSetup, "forget-mine");
        if (code != 0) throw new InvalidOperationException($"exit code {code}");
    }

    /// Runs as the person whose profiles they are. If the folder is a link, only the link goes.
    public static void DeleteMyProfiles()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Setup.Name);
        Patiently(() => { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); });
    }

    // MARK: programs

    private const int RestartNeeded = 3010;

    private string Run(string program, string[] arguments, params int[] isFineToo)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = System32 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var (output, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        var name = Path.GetFileName(program);
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{name} does not end");
        }
        var text = output.Result + errors.Result;
        if (process.ExitCode == RestartNeeded) say("Windows wants to be restarted before the driver is complete");
        if (process.ExitCode != 0 && !isFineToo.Contains(process.ExitCode)) throw new InvalidOperationException($"{name} failed with {process.ExitCode}: {text.Trim().ReplaceLineEndings(" ")}");
        return text;
    }
}
