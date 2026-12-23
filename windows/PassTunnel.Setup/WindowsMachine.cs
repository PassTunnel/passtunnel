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
    private const string RecordKey = @"SOFTWARE\PassTunnel";
    private const string State = "state";
    private static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string System32 = Environment.SystemDirectory;

    /// Windows Server 2022, and Windows 11: which of the two drivers fits, decided as OpenVPN's own installer does.
    private const int NewerNetworkFramework = 20348;

    /// A folder that only administrators can even read. The installer makes it, runs this program in it and takes it away.
    public static readonly string Result = Path.Combine(Programs, Setup.Name + ".setup", "result.txt");

    public static string App => Path.Combine(FolderOf(Place.Installed), "PassTunnel.exe");
    public static string InstalledSetup => Path.Combine(FolderOf(Place.Installed), "PassTunnel.Setup.exe");
    private static string Command => Path.Combine(FolderOf(Place.Installed), "bin", "passtunnel.exe");

    private static string FolderOf(Place place) => Path.Combine(Programs, Setup.Name + place switch { Place.New => ".new", Place.Old => ".old", _ => "" });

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
            if (key == null) return new();
            return new()
            {
                Version = ReleaseVersion.Parse(key.GetValue("Version") as string ?? ""),
                IsUnfinished = key.GetValue("Unfinished") is not null and not 0,
                Adapter = Guid.TryParse(key.GetValue("Adapter") as string, out var adapter) ? adapter : null,
                Drivers = ReadDrivers("Drivers"),
                AddsDriver = Version.TryParse(key.GetValue("AddsDriver") as string, out var adds) ? adds : null,
                DriversBefore = ReadDrivers("DriversBefore"),
                AddedPath = key.GetValue("AddedPath") is 1,
                PathWasMissing = key.GetValue("PathWasMissing") is 1,
                MadeGroup = key.GetValue("MadeGroup") is not null and not 0
            };

            IReadOnlyList<Driver> ReadDrivers(string name) => [.. (key.GetValue(name) as string[] ?? []).Select(ReadDriver).OfType<Driver>()];
        }
        set
        {
            using var key = Registry.LocalMachine.CreateSubKey(RecordKey);
            // Before the others when it is set, and after them when it is not.
            if (value.IsUnfinished) key.SetValue("Unfinished", 1);
            Put("Version", value.Version?.ToString());
            Put("Adapter", value.Adapter?.ToString("B"));
            Put("Drivers", Write(value.Drivers));
            // The second is useless without the first, not the other way round.
            Put("DriversBefore", Write(value.DriversBefore));
            key.Flush();
            Put("AddsDriver", value.AddsDriver?.ToString());
            Put("PathWasMissing", value.PathWasMissing ? 1 : null);
            Put("AddedPath", value.AddedPath ? 1 : null);
            Put("MadeGroup", value.MadeGroup ? 1 : null);
            key.Flush();
            if (!value.IsUnfinished) key.DeleteValue("Unfinished", throwOnMissingValue: false);
            key.Flush();

            static string[]? Write(IReadOnlyList<Driver> drivers) => drivers.Count == 0 ? null : [.. drivers.Select(driver => $"{driver.Name} {driver.Version}")];

            void Put(string name, object? content)
            {
                if (content == null) key.DeleteValue(name, throwOnMissingValue: false);
                else key.SetValue(name, content);
            }
        }
    }

    private static Driver? ReadDriver(string text) =>
        text.Split(' ') is [var name, var number] && Version.TryParse(number, out var version) ? new(name, version) : null;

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
            // A virus scanner that looks at a file is gone in a moment.
            for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(500))
            {
                var programs = ProgramsWith(FolderOf(Place.Installed));
                if (programs.Count == 0 || clock.Elapsed > TimeSpan.FromSeconds(10)) return programs;
            }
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
            return [.. programs.Take((int)count).Where(program => PathOf(program.Process.Id)?.StartsWith(installed, StringComparison.OrdinalIgnoreCase) != true).Select(NameOf).Distinct()];
        }
        finally { _ = Native.RmEndSession(session); }

        static void Check(int error)
        {
            if (error != 0) throw Native.Failed("the search for programs that use the files", error);
        }
    }

    private static unsafe string NameOf(Native.AffectedProgram program) =>
        $"{Path.GetFileName(PathOf(program.Process.Id)) ?? new string(program.Name)} (process {program.Process.Id})";

    // MARK: the app

    public void CloseApp()
    {
        var running = ProcessesOf(App);
        // The command has nothing to lose. It is over in a moment, unless something holds it up.
        var commands = ProcessesOf(Command);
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

    /// Where this runs, not in the session of somebody else.
    public static bool IsAppRunning
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return ProcessesOf(App).Any(process => process.SessionId == self.SessionId);
        }
    }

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

    private static Native.UniqueProcess? NumberOf(Process process)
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

    /// The service runs one for each connection, from its first step to its last.
    public bool HasConnection
    {
        get
        {
            Person.ReachOthers();
            return ProcessesOf(Path.Combine(FolderOf(Place.Installed), "openvpn", "openvpn.exe")).Count > 0;
        }
    }

    private static string ServiceProgram => Path.Combine(FolderOf(Place.Installed), "PassTunnel.Service.exe");
    public ServiceState Service => WindowsService.State;
    public bool IsServiceOurs => WindowsService.Starts(ServiceProgram);
    public void CorrectService() => WindowsService.Correct(ServiceProgram);
    public void CreateService() => WindowsService.Add(ServiceProgram);
    public void DeleteService() => WindowsService.Remove(Setup.Name);
    public void StartService() => WindowsService.Run();
    public void StopService() => WindowsService.Halt();

    // MARK: the driver

    /// Windows keeps a copy of the .inf of each driver package that was added.
    public IReadOnlyList<Driver> Drivers
    {
        get
        {
            var drivers = new List<Driver>();
            foreach (var path in Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF"), "oem*.inf"))
            {
                if (DriverFile.Read(Path.GetFileName(path).ToLowerInvariant(), File.ReadAllText(path)) is { } driver) drivers.Add(driver);
            }
            return drivers;
        }
    }

    private static string DriverPath(Place place) =>
        Path.Combine(FolderOf(place), "driver", Environment.OSVersion.Version.Build >= NewerNetworkFramework ? "win11" : "win10", "ovpn-dco.inf");

    public Version DriverOf(Place place) => DriverFile.Read("", File.ReadAllText(DriverPath(place)))?.Version ?? throw new InvalidDataException("the driver has no version");

    public void AddDriver(Place place, bool updates)
    {
        const int nothingToDo = 259;
        Run(Path.Combine(System32, "pnputil.exe"), ["/add-driver", DriverPath(place), .. updates ? ["/install"] : Array.Empty<string>()], RestartNeeded, nothingToDo);
        var version = DriverOf(place);
        if (!Drivers.Any(driver => driver.Version == version)) throw new InvalidOperationException("Windows did not take the driver");
    }

    public void DeleteDriver(Driver driver) => Run(Path.Combine(System32, "pnputil.exe"), ["/delete-driver", driver.Name], RestartNeeded);

    public void DeleteDriverRest()
    {
        WindowsService.Remove(AdapterDevice.HardwareId);
        File.Delete(Path.Combine(System32, "drivers", "ovpn-dco.sys"));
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
                adapters.Add(new(id, title, device != null, device is { IsOpenVpn: true }, device?.Inf));
            }
            return adapters;
        }
    }

    private static string AdapterTool => Path.Combine(FolderOf(Place.Installed), "openvpn", "tapctl.exe");

    public Guid CreateAdapter()
    {
        var output = Run(AdapterTool, ["create", "--name", Setup.Name, "--hwid", AdapterDevice.HardwareId]);
        return Guid.TryParse(FirstGuid().Match(output).Value, out var id) ? id : throw new InvalidOperationException($"tapctl names no adapter: {output.Trim()}");
    }

    public void DeleteAdapter(Guid id)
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

    private static void RemoveDevice(Guid id)
    {
        if (AdapterDevice.Of(id)?.Instance is not { } instance) return;
        var devices = Native.SetupDiCreateDeviceInfoList(0, 0);
        if (devices == -1) throw Native.Failed("the list of devices");
        try
        {
            var device = new Native.DeviceInfo { Size = Marshal.SizeOf<Native.DeviceInfo>() };
            if (!Native.SetupDiOpenDeviceInfoW(devices, instance, 0, 0, ref device)) throw Native.Failed($"the device {instance}");
            // At the last moment, because the next step cannot be taken back.
            if (AdapterDevice.Of(id) is not { IsOpenVpn: true } now || now.Instance != instance) throw new InvalidOperationException($"the device {instance} is not the adapter's any more");
            if (!Native.DiUninstallDevice(0, devices, ref device, 0, 0)) throw Native.Failed($"the device {instance}");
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
