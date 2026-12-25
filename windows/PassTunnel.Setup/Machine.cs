using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// The three places of a version, side by side below Program Files, so that one takes the place of another by a new name.
internal enum Place
{
    /// Where the installed version is. The service and the entries of the users name this one.
    Installed,

    /// Where the installer has unpacked the new version.
    New,

    /// The version before, until the new one runs.
    Old,

    /// The new one, on the way back to the version before, until that one is in its place.
    Undone
}

internal enum ServiceState { Missing, Stopped, Running }

/// A driver package as Windows keeps it.
/// <param name="Name">Windows' own name for it: `oem12.inf`.</param>
internal sealed record Driver(string Name, Version Version)
{
    /// Only to tell which one Windows prefers. It is not in our record, so two are the same without it.
    public DateOnly Date { get; init; }

    public bool Equals(Driver? other) => other != null && Name == other.Name && Version == other.Version;
    public override int GetHashCode() => HashCode.Combine(Name, Version);
}

/// <param name="IsThere">False when only the name is left in the registry, even if its device number now belongs to another adapter.</param>
/// <param name="IsOpenVpn">Whether it belongs to the driver ovpn-dco.</param>
/// <param name="IsTap">Whether it belongs to the driver tap-windows6.</param>
/// <param name="Driver">The name of the package it uses. Null when it has none, or when Windows does not say.</param>
internal sealed record Adapter(Guid Id, string Name, bool IsThere, bool IsOpenVpn, string? Driver = null, bool IsTap = false);

internal sealed record User(string Name, string Sid);

/// What the installer has made on this computer and has to take away again. In the registry, where only administrators can change it.
internal sealed record Record
{
    /// Null: nothing is installed, or the first installation was cut off.
    public ReleaseVersion? Version { get; init; }

    /// From before the folders change until the new version runs. If it is found at the start, somebody pulled the plug.
    public bool IsUnfinished { get; init; }
    public Guid? Adapter { get; init; }

    /// Those for a second connection and more, as many as could be made.
    public IReadOnlyList<Guid> MoreAdapters { get; init; } = [];

    /// The one for AnyConnect, if it could be made.
    public Guid? TapAdapter { get; init; }

    /// Why it cannot be used, or null: one of the two words in `AdapterDevice`. While it is unfinished, still that of the version before.
    public string? TapProblem { get; init; }

    /// While it is unfinished: which of these are new, and the name of the one that is being made. The version before knows nothing of them.
    public IReadOnlyList<Guid> NewAdapters { get; init; } = [];
    public string? AddsAdapter { get; init; }

    public bool Owns(Guid adapter) => adapter == Adapter || adapter == TapAdapter || MoreAdapters.Contains(adapter);

    /// The packages of both drivers. Versions that know only ovpn-dco find none of the others and leave them.
    public IReadOnlyList<Driver> Drivers { get; init; } = [];

    /// The version of the one that is being added, and what was there before. Whatever else is there then is not ours.
    public Version? AddsDriver { get; init; }
    public IReadOnlyList<Driver> DriversBefore { get; init; } = [];

    /// The command's folder was added to the PATH, or is about to be. And whether there was no PATH at all.
    public bool AddedPath { get; init; }
    public bool PathWasMissing { get; init; }
    public bool MadeGroup { get; init; }
}

/// Everything the setup sees and changes, so that the checks can give it a computer that is not real. What fails throws.
internal interface IMachine
{
    /// One line for the person who installs, and for the log.
    void Say(string text);

    /// Why this Windows cannot run PassTunnel, or null.
    string? Unsupported { get; }

    /// Empty when there is none.
    Record Record { get; set; }
    void DeleteRecord();

    /// Where `passtunnel` is, and nothing else.
    string CommandFolder { get; }
    SearchPath MachinePath { get; set; }

    bool Exists(Place place);
    void Move(Place from, Place to);
    void Delete(Place place);

    /// The service's folder with its logs, and with the journal of the changes it still has to undo. Nothing happens if there is none.
    void MoveState(Place from, Place to);

    /// As long as it is held, no installer runs. Waits for one that is at work.
    /// <returns>Null when that one does not end.</returns>
    IDisposable? KeepOthersOut();

    /// What an update has left that was ended in the middle.
    void DeleteUpdate();

    /// Why the files are not those of the build, or null.
    string? Damage(Place place);

    /// From now on only administrators can change it.
    void Protect(Place place);

    /// The programs that have installed files open and are not ours, by name. Waits a moment for them to finish.
    IReadOnlyList<string> Holders { get; }

    /// For every user, who is asked or told first. Afterwards the app does not run. No other program is ended.
    void CloseApp();

    /// Waits a while for the app and the command to end by themselves, of every user. Ends none and says nothing to anybody.
    /// <returns>Whether none is left.</returns>
    bool AppEnds();

    /// Whether anybody on this computer has a VPN connection of ours, or is just making one.
    bool HasConnection { get; }

    ServiceState Service { get; }

    /// Whether the service with our name starts our program with the account it needs.
    bool IsServiceOurs { get; }
    void CorrectService();
    void CreateService();
    void DeleteService();

    /// Returns when it has kept running for a moment. While an installer runs and the record says "unfinished", it connects nobody.
    void StartService();

    /// Returns when its process is gone.
    void StopService();

    /// The same if nobody has a connection, in one step: nobody can connect in between.
    /// <returns>False when somebody has one. Then nothing has happened.</returns>
    bool StopIdleService();

    IReadOnlyList<Driver> Drivers { get; }

    /// The one that comes with a version, for this Windows.
    Version DriverOf(Place place);

    /// Adds it for new adapters, and with `updates` also for those that are there.
    void AddDriver(Place place, bool updates);
    void DeleteDriver(Driver driver);

    /// What Windows leaves of ovpn-dco when no package is left: the file and the entry of the kernel service.
    void DeleteDriverRest();

    /// Whether the official OpenVPN with this driver is installed.
    bool HasOpenVpn { get; }

    /// The same for tap-windows6, which only new adapters get.
    IReadOnlyList<Driver> TapDrivers { get; }
    Version TapDriverOf(Place place);
    void AddTapDriver(Place place);
    void DeleteTapDriverRest();
    bool HasOpenVpnTap { get; }

    IReadOnlyList<Adapter> Adapters { get; }
    Guid CreateAdapter(string name);
    Guid CreateTapAdapter(string name);

    /// By itself the driver lets every account open its adapters. From now on only SYSTEM and administrators, until somebody changes it. Nothing happens if it is so.
    void CloseTapAdapter(Guid id);

    /// Also one that has lost its driver.
    void DeleteAdapter(Guid id);

    bool HasGroup { get; }
    void CreateGroup();
    void DeleteGroup();

    /// Whether anybody is in it whom Windows still knows.
    bool HasMembers { get; }
    bool IsMember(User user);
    void AddMember(User user);
    void RemoveMember(User user);

    /// Rules for names a crashed service has left. The service removes its own when it stops.
    void DeleteNameRules();

    /// "Start with Windows" of every user whose registry is loaded.
    void DeleteStartEntries();

    /// Whether somebody is signed in at the desktop where this runs.
    bool HasDesktop { get; }

    /// The profiles of that person, with that person's rights.
    void DeleteProfiles();
}
