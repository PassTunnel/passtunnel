using PassTunnel.Shared;

namespace PassTunnel.Setup.Checks;

/// The power went off, or somebody ended the installer: nothing works any more.
internal sealed class PowerCut : Exception;

/// A folder below Program Files.
internal sealed record Files(ReleaseVersion Version, bool HasState = false, bool IsProtected = true, bool IsWhole = true);

/// A computer in memory, as strict as Windows where it matters: a folder in use cannot be moved, and nothing starts that is not complete.
internal sealed class FakeMachine : IMachine
{
    public static readonly Guid SomeAdapter = new("0d0f2c5e-6f0b-4b4e-8a38-4d1f3f6b7a11");
    public static readonly Version Shipped = new(2, 8, 15, 0);

    public Dictionary<Place, Files> Folders { get; } = [];
    public List<Driver> DriverList { get; } = [];
    public List<Adapter> AdapterList { get; } = [];
    public HashSet<string>? Members { get; set; }

    /// In the group, but Windows has no account for them any more.
    public HashSet<string> Deleted { get; } = [];
    public List<string> Programs { get; } = [];
    public bool HasDesktop { get; set; } = true;
    public bool IsServiceOurs { get; set; } = true;
    public ServiceState State { get; set; }
    public bool AppRuns { get; set; }
    public bool HasStartEntry { get; set; }
    public bool HasProfiles { get; set; } = true;
    public bool HasNameRule { get; set; }
    public bool HasDriverRest { get; set; }
    public static readonly Version ShippedTap = new(9, 27, 0, 0);
    public List<Driver> TapDriverList { get; } = [];
    public bool HasOpenVpnTap { get; set; }
    public bool HasTapDriverRest { get; set; }
    public bool RefusesTapDriver { get; set; }

    /// Windows does not let an adapter of tap-windows6 be closed.
    public bool StaysOpen { get; set; }

    /// Adapters of tap-windows6 that every account can open, as the driver makes them.
    public HashSet<Guid> Open { get; } = [];
    public string CommandFolder => @"C:\Program Files\PassTunnel\bin";
    private SearchPath path = new(null, Microsoft.Win32.RegistryValueKind.ExpandString);
    public SearchPath MachinePath { get => path; set => Do(() => path = value); }

    /// The key in the registry. Each value that changes is a change of its own.
    private readonly Dictionary<string, object> values = [];
    public Record Kept => RecordValues.Read(values.GetValueOrDefault);
    public List<string> Said { get; } = [];
    public Action<string>? Writes { get; set; }

    /// Adapters with these names stay when they are deleted, and nothing else but their name and number is right.
    public HashSet<string> StuckAdapters { get; } = [];

    /// So many times Windows refuses to add or remove an adapter, because it is still busy with another one.
    public int BusyTimes { get; set; }

    private TimeSpan waited;

    private void NeedDevices()
    {
        if (BusyTimes > 0 && BusyTimes-- > 0) throw new InvalidOperationException("tapctl.exe failed with 1: The data is invalid");
    }

    private void Wait(Exception problem) => waited += TimeSpan.FromSeconds(1);

    /// The adapter with this name is there, but making it ends with an error.
    public string? HalfMade { get; set; }

    /// A version whose service does not start.
    public ReleaseVersion? Broken { get; set; }
    public string? DamageOfNew { get; set; }

    /// The change with this number fails, the first being 1.
    public int FailsAt { get; set; }

    /// Whether the change was still made when it failed.
    public bool FailsAfter { get; set; }

    /// Somebody else adds this driver at the same time.
    public Driver? AddedByOthers { get; set; }

    /// From the change with this number on, everything fails.
    public int CutAt { get; set; }

    /// Whether the change was still made when the power went off.
    public bool CutsAfter { get; set; }
    public int Changes { get; private set; }
    private bool isOff;
    private int nextNumber = 7;

    public string? Unsupported { get; set; }
    public bool HasOpenVpn { get; set; }
    public Version ShippedDriver { get; set; } = Shipped;

    /// Everything that can be compared before and after.
    public string All => string.Join("\n",
        Folders.OrderBy(folder => folder.Key).Select(folder => $"{folder.Key}: {folder.Value}")
            .Concat(DriverList.Select(driver => driver.ToString()).Order())
            .Concat(TapDriverList.Select(driver => $"tap {driver}").Order())
            .Concat(AdapterList.Select(adapter => $"{adapter} {(Open.Contains(adapter.Id) ? "open" : "")}").Order())
            .Append($"group {(Members == null ? "none" : string.Join(' ', Members.Order()))}, service {State} {IsServiceOurs}, start entry {HasStartEntry}, profiles {HasProfiles}, name rule {HasNameRule}, driver rest {HasDriverRest} {HasTapDriverRest}, update {HasUpdateFolder}")
            .Append($"path {path} {Kept.AddedPath} {Kept.PathWasMissing}")
            .Append($"record {Kept.Version} {Kept.IsUnfinished} {Kept.Adapter} more {string.Join(' ', Kept.MoreAdapters.Order())} tap {Kept.TapAdapter} {Kept.TapProblem} new {string.Join(' ', Kept.NewAdapters)} {Kept.AddsAdapter} {string.Join(' ', Kept.Drivers)} {Kept.AddsDriver} {string.Join(' ', Kept.DriversBefore)} {Kept.MadeGroup}"));

    /// As a version from when there was only one connection has left it.
    public void HaveOneAdapter()
    {
        HaveNoTap();
        AdapterList.RemoveAll(adapter => Kept.MoreAdapters.Contains(adapter.Id));
        values.Remove("MoreAdapters");
    }

    /// As a version without AnyConnect has left it.
    public void HaveNoTap()
    {
        AdapterList.RemoveAll(adapter => adapter.Id == Kept.TapAdapter);
        values["Drivers"] = Kept.Drivers.Except(TapDriverList).Select(driver => $"{driver.Name} {driver.Version}").ToArray();
        values.Remove("TapAdapter");
        TapDriverList.Clear();
        HasTapDriverRest = false;
    }

    public void PowerOn() => (isOff, CutAt, FailsAt) = (false, 0, 0);

    private void Do(Action change)
    {
        if (isOff) throw new PowerCut();
        Changes++;
        if (Changes == FailsAt)
        {
            if (FailsAfter) change();
            throw new InvalidOperationException("this fails");
        }
        isOff = Changes == CutAt;
        if (!isOff || CutsAfter) change();
        if (isOff) throw new PowerCut();
    }

    private static void Need(bool isTrue, string what)
    {
        if (!isTrue) throw new CheckFailed(what);
    }

    private void NeedFree(string what) => Need(!AppRuns && State != ServiceState.Running, $"{what} while its files are in use");

    public void Say(string text)
    {
        if (isOff) return;
        Said.Add(text);
        Writes?.Invoke(text);
    }

    /// The registry does not let itself be read.
    public bool RecordFails { get; set; }

    public Record Record
    {
        get => RecordFails ? throw new InvalidOperationException("this fails") : Kept;
        set => RecordValues.Write(value, (name, content) =>
        {
            static string? Text(object? value) => value is string[] lines ? string.Join('|', lines) : value?.ToString();
            if (Text(values.GetValueOrDefault(name)) == Text(content)) return;
            Do(() =>
            {
                if (content == null) values.Remove(name);
                else values[name] = content;
            });
        }, () => { });
    }
    public void DeleteRecord() => Do(values.Clear);

    public bool Exists(Place place) => Folders.ContainsKey(place);

    public void Move(Place from, Place to) => Do(() =>
    {
        NeedFree($"{from} is moved");
        Need(!Exists(to), $"{to} is there already");
        Folders.Add(to, Folders[from]);
        Folders.Remove(from);
    });

    public void Delete(Place place)
    {
        try
        {
            Do(() =>
            {
                if (place == Place.Installed) NeedFree("the files are deleted");
                Folders.Remove(place);
            });
        }
        // One file is in use, and the others are gone.
        catch (InvalidOperationException) when (Exists(place))
        {
            Folders[place] = Folders[place] with { IsWhole = false };
            throw;
        }
    }

    public void MoveState(Place from, Place to)
    {
        if (!Folders.TryGetValue(from, out var source) || !source.HasState || !Folders.TryGetValue(to, out var target) || target.HasState) return;
        Do(() =>
        {
            NeedFree("the logs are moved");
            (Folders[from], Folders[to]) = (source with { HasState = false }, target with { HasState = true });
        });
    }

    /// Left by one that was ended in the middle.
    public bool HasUpdateFolder { get; set; }
    public void DeleteUpdate() => Do(() => HasUpdateFolder = false);

    public string? Damage(Place place) => DamageOfNew;
    public void Protect(Place place) => Do(() => Folders[place] = Folders[place] with { IsProtected = true });

    public IReadOnlyList<string> Holders => Programs;

    public void CloseApp()
    {
        if (AppRuns) Do(() => AppRuns = false);
        HasConnection |= ConnectsMeanwhile;
    }

    /// The app and the command of a silent update do, another one may not.
    public bool EndsByItself { get; set; }

    public bool AppEnds()
    {
        if (AppRuns && EndsByItself) Do(() => AppRuns = false);
        HasConnection |= ConnectsMeanwhile;
        return !AppRuns;
    }

    public bool HasConnection { get; set; }

    /// Somebody connects after the last look, just before the service stops.
    public bool ConnectsAtTheEnd { get; set; }

    /// The installer was ended and the setup goes on alone, so the service connects, and somebody does with this version.
    public ReleaseVersion? ConnectsWith { get; set; }

    /// Another installer is at work and does not end.
    public bool IsLocked { get; set; }

    /// This one keeps the others out.
    public bool IsAlone { get; private set; }
    public IDisposable? KeepOthersOut()
    {
        if (IsLocked) return null;
        IsAlone = true;
        return new Reservation(() => IsAlone = false);
    }

    /// The service of `ConnectsWith` neither stops nor says no.
    public bool Hangs { get; set; }

    /// Whether an update without a yes has ended one.
    public bool HasLostConnection { get; private set; }

    /// Whether the service connects anybody, also while an installer runs.
    public bool Connects => State == ServiceState.Running && !IsStopping && !Kept.IsUnfinished;

    /// Somebody connects while the app is closed.
    public bool ConnectsMeanwhile { get; set; }

    public ServiceState Service => State;

    public void CorrectService() => Do(() => IsServiceOurs = true);

    public void CreateService() => Do(() =>
    {
        Need(State == ServiceState.Missing, "a second service");
        State = ServiceState.Stopped;
    });

    public void DeleteService() => Do(() =>
    {
        Need(State != ServiceState.Running, "a service that runs is deleted");
        Need(IsServiceOurs, "the service of somebody else is deleted");
        State = ServiceState.Missing;
    });

    public void StartService()
    {
        if (State != ServiceState.Running || IsStopping) Start();
    }

    /// Windows does not say yet that it has stopped.
    public bool IsStopping { get; set; }

    private void Start() => Do(() =>
    {
        IsStopping = false;
        Need(State != ServiceState.Missing, "a missing service is started");
        var files = Folders.GetValueOrDefault(Place.Installed);
        Need(IsServiceOurs, "another program is started as our service");
        if (files == null || !files.IsProtected || Members == null || files.Version == Broken) throw new InvalidOperationException("the service does not keep running");
        Folders[Place.Installed] = files with { HasState = true };
        State = ServiceState.Running;
        HasConnection |= files.Version == ConnectsWith;
    });

    public bool StopIdleService()
    {
        if (Hangs && State == ServiceState.Running && Folders[Place.Installed].Version == ConnectsWith) throw new TimeoutException("the service does not stop");
        HasConnection |= ConnectsAtTheEnd;
        if (HasConnection) return false;
        StopService();
        return true;
    }

    public void StopService() => Do(() =>
    {
        (HasLostConnection, HasConnection) = (HasLostConnection || HasConnection, false);
        if (State == ServiceState.Running) State = ServiceState.Stopped;
    });

    public IReadOnlyList<Driver> Drivers => [.. DriverList];
    public Version DriverOf(Place place) => ShippedDriver;

    public void AddDriver(Place place, bool updates)
    {
        Need(Exists(place), "a driver from nowhere");
        if (AddedByOthers is { } other) DriverList.Add(other);
        if (DriverList.Any(driver => driver.Version == ShippedDriver)) return;
        var added = new Driver($"oem{nextNumber++}.inf", ShippedDriver);
        Do(() =>
        {
            DriverList.Add(added);
            HasDriverRest = true;
            foreach (var adapter in Adapters.Where(adapter => updates && adapter is { IsOpenVpn: true, IsThere: true })) UseDriver(adapter.Id, added);
        });
    }

    public IReadOnlyList<Driver> TapDrivers => [.. TapDriverList];
    public Version TapDriverOf(Place place) => ShippedTap;

    public void AddTapDriver(Place place)
    {
        Need(Exists(place), "a driver from nowhere");
        Need(TapDriverList.Count == 0, "a tap driver beside another");
        if (RefusesTapDriver) throw new InvalidOperationException("Windows does not take it");
        Do(() =>
        {
            TapDriverList.Add(new($"oem{nextNumber++}.inf", ShippedTap));
            HasTapDriverRest = true;
        });
    }

    public void DeleteTapDriverRest() => Do(() =>
    {
        Need(TapDriverList.Count == 0, "the file of a tap driver that is there is deleted");
        HasTapDriverRest = false;
    });

    public Guid CreateTapAdapter(string name)
    {
        Need(Exists(Place.Installed), "no program to make an adapter with");
        Need(TapDriverList.Count > 0, "an adapter without a driver");
        Need(AdapterList.All(adapter => adapter.Name != name), "the name of the adapter is taken");
        var (id, driver) = (Guid.NewGuid(), DriverChoice.Best(TapDriverList)!);
        Need(!AdapterList.Any(adapter => TapDriverList.Any(used => used.Name == adapter.Driver && used.Version != driver.Version)), "the tap driver of somebody else's adapter is replaced");
        waited = default;
        WindowsMachine.Added(() =>
        {
            NeedDevices();
            return id;
        }, () => { }, () => waited, Wait);
        Do(() =>
        {
            AdapterList.Add(new(id, name, true, false, driver.Name, IsTap: true));
            Open.Add(id);
        });
        if (name == HalfMade) throw new InvalidOperationException("no answer from the driver");
        return id;
    }

    public void CloseTapAdapter(Guid id)
    {
        Need(AdapterList.Any(adapter => adapter.Id == id && adapter.IsTap && adapter.IsThere), "another adapter is closed");
        if (StaysOpen) throw new InvalidOperationException("Windows does not let it");
        if (Open.Contains(id)) Do(() => Open.Remove(id));
    }

    /// As another program's installer does it, too.
    public void UseDriver(Guid adapter, Driver? driver)
    {
        var at = AdapterList.FindIndex(found => found.Id == adapter);
        AdapterList[at] = AdapterList[at] with { Driver = driver?.Name };
    }

    public void DeleteDriver(Driver driver) => Do(() =>
    {
        Need(!DriverList.Contains(driver) || !AdapterList.Any(adapter => adapter is { IsOpenVpn: true, IsThere: true } && (adapter.Driver ?? driver.Name) == driver.Name), "a driver in use is deleted");
        Need(!AdapterList.Any(adapter => adapter is { IsTap: true, IsThere: true } && adapter.Driver == driver.Name), "a tap driver in use is deleted");
        Need(driver != AddedByOthers, "the driver of somebody else is deleted");
        Need(DriverList.Remove(driver) || TapDriverList.Remove(driver), "a driver that is not there is deleted");
    });

    public void DeleteDriverRest() => Do(() =>
    {
        Need(DriverList.Count == 0, "the file of a driver that is there is deleted");
        HasDriverRest = false;
    });

    public IReadOnlyList<Adapter> Adapters => [.. AdapterList];

    public Guid CreateAdapter(string name)
    {
        Need(Exists(Place.Installed), "no program to make an adapter with");
        Need(DriverList.Count > 0, "an adapter without a driver");
        Need(AdapterList.All(adapter => adapter.Name != name), "the name of the adapter is taken");
        var (id, driver) = (Guid.NewGuid(), DriverChoice.Best(DriverList)!);
        // Windows has one file for all: with another version it would change under the adapters of others.
        Need(!AdapterList.Any(adapter => DriverList.Any(used => used.Name == adapter.Driver && used.Version != driver.Version)), "the driver of somebody else's adapter is replaced");
        waited = default;
        WindowsMachine.Added(() =>
        {
            NeedDevices();
            return id;
        }, () => { }, () => waited, Wait);
        Do(() => AdapterList.Add(new(id, name, true, true, driver.Name)));
        if (name == HalfMade) throw new InvalidOperationException("no answer from the driver");
        return id;
    }

    public void DeleteAdapter(Guid id)
    {
        waited = default;
        WindowsMachine.Removed(NeedDevices, () => AdapterList.Any(adapter => adapter.Id == id), () => waited, Wait);
        Do(() =>
        {
            Need(Exists(Place.Installed), "no program to delete an adapter with");
            if (AdapterList.Any(adapter => adapter.Id == id && StuckAdapters.Contains(adapter.Name))) throw new InvalidOperationException("the device does not go");
            AdapterList.RemoveAll(adapter => adapter.Id == id);
            Open.Remove(id);
        });
    }

    public bool HasGroup => Members != null;
    public void CreateGroup() => Do(() => Members = []);
    public void DeleteGroup() => Do(() => Members = null);
    public bool HasMembers => Members!.Except(Deleted).Any();
    public bool IsMember(User user) => Members!.Contains(user.Name);
    public void AddMember(User user) => Do(() => Members!.Add(user.Name));
    public void RemoveMember(User user) => Do(() => Members!.Remove(user.Name));

    public void DeleteNameRules() => Do(() => HasNameRule = false);
    public void DeleteStartEntries() => Do(() => HasStartEntry = false);

    public void DeleteProfiles() => Do(() =>
    {
        Need(!AppRuns && Exists(Place.Installed), "the profiles cannot be deleted now");
        HasProfiles = false;
    });
}
