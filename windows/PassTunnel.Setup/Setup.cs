using PassTunnel.Shared;

namespace PassTunnel.Setup;

internal enum ExitCode
{
    Ok = 0, Failed = 1, Usage = 2,

    /// Installed, but nobody is in the group.
    NobodyMay = 11,
    Newer = 20, OldDriver = 21, OtherAdapter = 22, Damaged = 23, Unsupported = 24, InUse = 25, OtherService = 26, Connected = 27,

    /// A copy of the app or the command is open, which a silent update does not end.
    AppOpen = 28,

    /// It failed, and everything is as it was.
    Undone = 30,

    /// It failed, and not everything could be undone.
    NotUndone = 31
}

/// Said to the person as it is.
internal sealed class SetupFailed(ExitCode code, string message) : Exception(message)
{
    public ExitCode Code => code;
}

/// Installs, updates and removes. Every change has its undoing, which happens in the reverse order when a later one fails.
internal sealed class Setup(IMachine machine)
{
    public const string Name = "PassTunnel", Group = "PassTunnel Users";

    /// Said after an installation that nobody can use yet.
    public const string NobodyMay = $"Nobody can connect yet: the group \"{Group}\" has no member that Windows knows. An administrator has to add each person who is to connect. That person can then connect at once.";

    private readonly Stack<(string What, Action Action)> undo = [];

    /// The last step of going back. Null as long as the record has not changed.
    private Action? restore;

    /// Of an update. With the first no connection ends, with the second no app and no command either, and nobody is told anything.
    private bool keepsConnection, isSilent;

    /// Why there is no adapter for AnyConnect, for the record of the new version.
    private string? tapProblem;

    /// The files are in `Place.New` already.
    /// <param name="user">Who is to connect, or null when nobody is signed in.</param>
    /// <param name="isNamed">Whether the user was named when the installer was started.</param>
    /// <param name="isConfirmed">Whether the installer's window has shown that name, and the administrator went on. Then the user gets into the group on an update too.</param>
    /// <param name="isUpdate">The app has started it, and no window has asked anything: nobody gets into the group.</param>
    /// <param name="endsConnection">With `isUpdate`: whether the person has agreed that a connection ends.</param>
    /// <param name="isSilent">With `isUpdate`: nobody is there to be asked. Whoever has the app open keeps it.</param>
    /// <returns>`Ok` or `NobodyMay`.</returns>
    /// <exception cref="SetupFailed">Nothing has changed, or its code says otherwise.</exception>
    public ExitCode Install(ReleaseVersion version, User? user, bool isNamed = false, bool isConfirmed = false, bool isUpdate = false, bool endsConnection = false, bool isSilent = false)
    {
        (keepsConnection, this.isSilent) = (isUpdate && !endsConnection, isUpdate && isSilent);
        if (machine.Unsupported is { } reason) throw new SetupFailed(ExitCode.Unsupported, reason);
        NeedFree();
        if (keepsConnection) NeedNoConnection();
        Recover();
        var before = machine.Record;
        if (before.Version > version)
            throw new SetupFailed(ExitCode.Newer, $"PassTunnel {before.Version} is installed, which is newer than {version}. Uninstall it first if you want the older one. Your profiles stay.");
        if (machine.Damage(Place.New) is { } damage)
            throw new SetupFailed(ExitCode.Damaged, $"The files are not complete: {damage}. Download the installer again, and check whether a virus scanner has taken something away.");
        var driver = DriverChoice.Plan(machine, before);
        if (machine.Adapters.Any(adapter => adapter.Id != before.Adapter && adapter.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)))
            throw new SetupFailed(ExitCode.OtherAdapter, $"There is a network adapter named {Name} that this installer has not made. PassTunnel needs this name for its own. Nothing was changed.");

        if (before.Version == null && machine is { Service: not ServiceState.Missing, IsServiceOurs: false })
            throw new SetupFailed(ExitCode.OtherService, $"There is a Windows service named {Name} that this installer has not made. PassTunnel needs this name for its own. Nothing was changed.");

        try
        {
            machine.Protect(Place.New);
            CloseApp();
            return Change(version, isUpdate ? null : user, isNamed, isConfirmed, before, driver);
        }
        catch (Exception e) when (e is not SetupFailed || undo.Count > 0)
        {
            machine.Say($"Failed: {e.Message}");
            var isUndone = Undo();
            var stays = before.Version == null ? "Nothing was installed." : $"PassTunnel {before.Version} is still there.";
            throw new SetupFailed(isUndone ? ExitCode.Undone : ExitCode.NotUndone,
                $"PassTunnel {version} could not be installed: {e.Message} " + (isUndone ? stays : "Not everything could be undone. Restart the computer and run the installer again."));
        }
    }

    /// Each undoing is noted before its change, because a change that fails can have happened in part.
    private ExitCode Change(ReleaseVersion version, User? user, bool isNamed, bool isConfirmed, Record before, DriverPlan driver)
    {
        var service = machine.Service;
        if (service == ServiceState.Running)
        {
            machine.Say("Stopping the service");
            undo.Push(("start the service", machine.StartService));
            StopService();
        }

        machine.Say("Putting the files in place");
        // Left by an installation that could not delete it. As soon as the record says "unfinished", what is there is the version before.
        if (machine.Exists(Place.Old)) machine.Delete(Place.Old);
        var record = before with { IsUnfinished = true };
        // A newer driver stays, and is ours.
        Func<IEnumerable<Driver>> kept = () => [];
        restore = () => RestoreRecord(before with { Drivers = [.. before.Drivers, .. kept()] });
        machine.Record = record;
        if (machine.Exists(Place.Installed)) Move(Place.Installed, Place.Old);
        Move(Place.New, Place.Installed);
        undo.Push(("move the logs back", () => machine.MoveState(Place.Installed, Place.Old)));
        machine.MoveState(Place.Old, Place.Installed);

        if (driver != DriverPlan.Keep)
        {
            machine.Say("Adding the OpenVPN driver");
            machine.Record = record with { AddsDriver = machine.DriverOf(Place.Installed), DriversBefore = machine.Drivers };
            var adding = machine.Record;
            // The old version works with a newer driver, and Windows would not take it away from the adapter.
            if (driver == DriverPlan.Update) kept = () => Added(adding);
            else undo.Push(("remove the driver", () => DeleteDrivers([.. Added(adding)])));
            machine.AddDriver(Place.Installed, updates: driver == DriverPlan.Update);
            machine.Record = record = record with { Drivers = [.. record.Drivers, .. Added(adding)] };
        }
        if (DriverChoice.Working(machine, record) == null)
        {
            machine.Say("Adding the network adapter");
            // Windows keeps the name of an adapter that is gone, and would not give it to a new one.
            if (record.Adapter is { } gone) machine.DeleteAdapter(gone);
            undo.Push(("remove the network adapter", () => { if (OwnAdapter is { } made) machine.DeleteAdapter(made.Id); }));
            machine.Record = record = record with { Adapter = machine.CreateAdapter(Name) };
        }
        AddMoreAdapters(ref record);
        AddTapAdapter(ref record);
        var result = JoinGroup(user, isNamed, isConfirmed, ref record);

        if (service == ServiceState.Missing)
        {
            machine.Say("Adding the service");
            undo.Push(("remove the service", () => { if (machine.Service != ServiceState.Missing) machine.DeleteService(); }));
            machine.CreateService();
        }
        else if (!machine.IsServiceOurs)
        {
            // Not undone: with this the old version works too.
            machine.Say("The service starts another program or as another account. Correcting it");
            machine.CorrectService();
        }
        machine.Say("Starting the service");
        undo.Push(("stop the service", StopAgain));
        machine.StartService();

        AddPath(ref record);
        machine.Record = record with { Version = version, IsUnfinished = false, NewAdapters = [], TapProblem = tapProblem };
        undo.Clear();
        // The next installer deletes it if this one cannot.
        DeleteOld();
        machine.Say(before.Version == null ? $"PassTunnel {version} is installed" : $"PassTunnel {version} is installed. Before, it was {before.Version}");
        if (result == ExitCode.NobodyMay) machine.Say(NobodyMay);
        return result;
    }

    /// One for each connection that can be up beside the first. PassTunnel works without them, only not with as many at once, so none is a reason to fail. The
    /// next installer tries again.
    private void AddMoreAdapters(ref Record record)
    {
        foreach (var name in AdapterDevice.Names.Skip(1))
        {
            if (DriverChoice.Working(machine, record, name) != null) continue;
            // Lost its driver, for example.
            foreach (var gone in machine.Adapters.Where(adapter => DriverChoice.IsNamed(adapter, name)).Select(adapter => adapter.Id).Where(record.MoreAdapters.Contains).ToArray())
            {
                // Then it stays ours, and the next installer tries again.
                if (Try($"remove the network adapter {name}, which does not work", () => machine.DeleteAdapter(gone)))
                    machine.Record = record = record with { MoreAdapters = [.. record.MoreAdapters.Where(id => id != gone)] };
            }
            if (machine.Adapters.FirstOrDefault(adapter => DriverChoice.IsNamed(adapter, name)) is { } there)
            {
                machine.Say($"There is a network adapter named {name} that {(record.Owns(there.Id) ? "does not work" : "this installer has not made")}. PassTunnel works without it, with one connection less at the same time");
                continue;
            }
            if (DriverChoice.Replaced(machine) is { } other)
            {
                machine.Say($"No more network adapters, so there are fewer connections at the same time: they would change the OpenVPN driver ovpn-dco {other.Version} of another program");
                return;
            }
            machine.Say($"Adding the network adapter {name}");
            machine.Record = record = record with { AddsAdapter = name };
            void Delete() { if (Named(name) is { } made) machine.DeleteAdapter(made.Id); }
            undo.Push(($"remove the network adapter {name}", Delete));
            Guid? id = null, left = null;
            try { id = machine.CreateAdapter(name); }
            catch (Exception e)
            {
                machine.Say($"The network adapter {name} could not be added, so there are fewer connections at the same time: {e.Message}");
                // Nobody else would remove it.
                if (!Try($"remove the network adapter {name}", Delete)) left = Named(name)?.Id;
            }
            machine.Record = record = (id ?? left) is { } own ? record with { MoreAdapters = [.. record.MoreAdapters, own], NewAdapters = [.. record.NewAdapters, own], AddsAdapter = null } : record with { AddsAdapter = null };
            // The next one would not work either.
            if (id == null) return;
        }
    }

    /// The one for AnyConnect, and its driver if nobody has brought one. No reason to fail either: without it OpenVPN works, and the next installer tries again.
    private void AddTapAdapter(ref Record record)
    {
        const string name = AdapterDevice.TapName;
        if (DriverChoice.WorkingTap(machine, record) is { } works)
        {
            // Another driver can have opened it again. If this fails, the service still closes it before each session, or refuses that.
            Try($"close the network adapter {name} to other accounts", () => machine.CloseTapAdapter(works.Id));
            return;
        }
        if (record.TapAdapter is { } gone)
        {
            if (machine.Adapters.Any(adapter => adapter.Id == gone) && !Try($"remove the network adapter {name}, which does not work", () => machine.DeleteAdapter(gone)))
            {
                SayNoTap("the one that is there does not work");
                return;
            }
            machine.Record = record = record with { TapAdapter = null };
        }
        if (machine.Adapters.Any(adapter => DriverChoice.IsNamed(adapter, name)))
        {
            SayNoTap("there is one with this name that this installer has not made");
            return;
        }
        if (machine.TapDrivers.Count == 0 && !AddTapDriver(ref record)) return;
        if (DriverChoice.RefusesTap(machine) is { } reason)
        {
            SayNoTap(reason, AdapterDevice.OtherTapDriver);
            return;
        }
        machine.Say($"Adding the network adapter {name}");
        machine.Record = record = record with { AddsAdapter = name };
        void Delete() { if (Named(name) is { } made) machine.DeleteAdapter(made.Id); }
        undo.Push(($"remove the network adapter {name}", Delete));
        Guid? own = null;
        try
        {
            var made = machine.CreateTapAdapter(name);
            machine.CloseTapAdapter(made);
            own = made;
        }
        catch (Exception e)
        {
            SayNoTap(e.Message);
            // Nobody else would remove it.
            if (!Try($"remove the network adapter {name}", Delete)) own = Named(name)?.Id;
        }
        machine.Record = record = record with { TapAdapter = own, NewAdapters = own is { } id ? [.. record.NewAdapters, id] : record.NewAdapters, AddsAdapter = null };
    }

    private bool AddTapDriver(ref Record record)
    {
        machine.Say("Adding the driver tap-windows6");
        var adding = machine.Record = record with { AddsDriver = machine.TapDriverOf(Place.Installed), DriversBefore = [.. machine.Drivers, .. machine.TapDrivers] };
        void Delete() => DeleteDrivers([.. Added(adding)]);
        undo.Push(("remove the driver tap-windows6", Delete));
        var isAdded = true;
        try { machine.AddTapDriver(Place.Installed); }
        catch (Exception e)
        {
            SayNoTap(e.Message);
            isAdded = false;
            Try("remove the driver tap-windows6", Delete);
        }
        machine.Record = record = record with { Drivers = [.. record.Drivers.Union(Added(adding))] };
        return isAdded;
    }

    private void SayNoTap(string reason, string problem = AdapterDevice.TapNotAdded)
    {
        tapProblem = problem;
        machine.Say($"The network adapter {AdapterDevice.TapName} could not be added, so AnyConnect does not work: {reason}");
    }

    /// Before anything is changed. The app and the service are not meant: they are closed.
    private void NeedFree()
    {
        if (machine.Holders is not { Count: > 0 } holders) return;
        throw new SetupFailed(ExitCode.InUse, $"Another program has files of PassTunnel open: {string.Join(", ", holders)}. Nothing was changed. Try again when it is done with them, or after a restart of the computer.");
    }

    /// Of anybody on this computer. The service ends it when it stops.
    private void NeedNoConnection()
    {
        if (machine.HasConnection) throw Connected;
    }

    private static SetupFailed Connected =>
        new(ExitCode.Connected, "There is a VPN connection on this PC now, which the update would end. Nothing was changed. Start the update again: PassTunnel asks about it first.");

    /// Nothing is changed yet.
    private void CloseApp()
    {
        machine.Say(isSilent ? "Waiting until PassTunnel is closed" : "Closing PassTunnel");
        if (!isSilent) machine.CloseApp();
        else if (!machine.AppEnds()) throw new SetupFailed(ExitCode.AppOpen, "PassTunnel is open on this PC. It is updated when it is closed.");
    }

    /// The first change of all, so nothing has to be undone when somebody has connected in the last moment.
    private void StopService()
    {
        if (!keepsConnection) machine.StopService();
        else if (!machine.StopIdleService())
        {
            undo.Clear();
            throw Connected;
        }
    }

    /// The new version, to go back. It connects nobody as long as the installer runs, but that one can have been ended. Then it stays, with all that
    /// is under it, and the record goes on saying that this is not finished: the next installer goes on from there. So it is when nobody knows whether it has stopped.
    private void StopAgain()
    {
        var rest = undo.Reverse().ToList();
        undo.Clear();
        if (!machine.StopIdleService()) throw new InvalidOperationException("somebody is connected with it, so the new version stays for now");
        rest.ForEach(undo.Push);
    }

    private void RestoreRecord(Record before)
    {
        if (before.Version == null) machine.DeleteRecord();
        else machine.Record = before;
    }

    private ExitCode JoinGroup(User? user, bool isNamed, bool isConfirmed, ref Record record)
    {
        // Then the members were chosen before, and whoever is missing may have been left out on purpose.
        var isChosen = machine.HasGroup && record.Version != null;
        if (!machine.HasGroup)
        {
            machine.Say($"Adding the group {Group}");
            // The record first: if the power goes off in between, nobody has to guess whose group it is.
            machine.Record = record = record with { MadeGroup = true };
            undo.Push(("remove the group", () => { if (machine.HasGroup) machine.DeleteGroup(); }));
            machine.CreateGroup();
        }
        if (user == null)
        {
            if (!isChosen) machine.Say($"Nobody is signed in, or this is an update, so nobody was added to the group {Group}. Add each person who is to connect");
        }
        else if (!machine.IsMember(user))
        {
            if (!isChosen || isNamed && isConfirmed)
            {
                machine.Say($"Adding {user.Name} to the group {Group}");
                undo.Push(("remove the member", () => machine.RemoveMember(user)));
                machine.AddMember(user);
                return ExitCode.Ok;
            }
            machine.Say($"{user.Name} is not in the group {Group} and was not added, because an administrator may have left this user out on purpose. " +
                $"To add the user: net localgroup \"{Group}\" \"{user.Name}\" /add");
        }
        return machine.HasMembers ? ExitCode.Ok : ExitCode.NobodyMay;
    }

    /// The one with our name. An installation only begins when no adapter of somebody else has it.
    private Adapter? OwnAdapter => Named(Name);

    private Adapter? Named(string name) => machine.Adapters.FirstOrDefault(adapter => (name == AdapterDevice.TapName ? adapter.IsTap : adapter.IsOpenVpn) && adapter.Name == name);

    /// What was added since the record was written: not what somebody else has added meanwhile, unless it is the very same.
    private IEnumerable<Driver> Added(Record adding) => machine.Drivers.Concat(machine.TapDrivers).Except(adding.DriversBefore).Where(driver => driver.Version == adding.AddsDriver);

    private void Move(Place from, Place to)
    {
        undo.Push(("move the files back", () => { if (machine.Exists(to) && !machine.Exists(from)) machine.Move(to, from); }));
        machine.Move(from, to);
    }

    /// The same without another installer, for one that was ended while an update waited for it. Ends no connection and no app.
    /// <exception cref="SetupFailed">Not now. The next installer does it.</exception>
    public void GoBack()
    {
        keepsConnection = isSilent = true;
        Recover();
    }

    /// After a computer that lost power, or an installer that was ended: back to the version before.
    private void Recover()
    {
        var record = machine.Record;
        if (!record.IsUnfinished)
        {
            DeleteOld();
            return;
        }
        record = Complete(record);
        if (record.Version == null)
        {
            machine.Say("The last installation did not finish. Removing what it has made");
            if (!RemoveAll(record))
                throw new SetupFailed(ExitCode.Failed, "An earlier installation did not finish, and something of it could not be removed. Restart the computer and try again.");
            return;
        }
        machine.Say("The last installation did not finish. Going back to the version before");
        CloseApp();
        if (machine.Service == ServiceState.Running) StopService();
        if (machine.Exists(Place.Old))
        {
            // Only by new names, which works as a whole or not at all: deleting can stop at a file in use, with half of them gone.
            if (machine.Exists(Place.Installed))
            {
                if (machine.Exists(Place.Undone)) machine.Delete(Place.Undone);
                machine.Move(Place.Installed, Place.Undone);
            }
            try
            {
                machine.MoveState(Place.Undone, Place.Old);
                machine.Move(Place.Old, Place.Installed);
            }
            catch
            {
                if (machine.Exists(Place.Undone)) Try("put the new version back", () =>
                {
                    machine.MoveState(Place.Old, Place.Undone);
                    machine.Move(Place.Undone, Place.Installed);
                });
                throw;
            }
        }
        // The version before would not remove them with the rest.
        var stays = record.NewAdapters.Where(id => machine.Adapters.Any(adapter => adapter.Id == id) && !Try("remove a network adapter", () => machine.DeleteAdapter(id))).ToArray();
        bool Stays(Guid id) => !record.NewAdapters.Contains(id) || stays.Contains(id);
        var tap = record.TapAdapter is { } own && Stays(own) ? record.TapAdapter : null;
        // Nor the driver of the one for AnyConnect.
        if (tap == null) RemoveDriver(record with { TapAdapter = null }, isTap: true);
        machine.Record = record with
        {
            IsUnfinished = false, MoreAdapters = [.. record.MoreAdapters.Where(Stays)], TapAdapter = tap, NewAdapters = [],
            Drivers = [.. record.Drivers.Intersect(machine.Drivers.Concat(machine.TapDrivers))]
        };
        DeleteOld();
        if (machine.Service == ServiceState.Stopped) Try("start the service", machine.StartService);
    }

    /// What was made in the moment before the power went off, and is not in the record yet.
    private Record Complete(Record record)
    {
        if (!record.IsUnfinished) return record;
        if (OwnAdapter is { } made) record = record with { Adapter = made.Id };
        if (record.AddsAdapter is { } name)
        {
            // There was none with this name before.
            if (Named(name) is not { } more || record.Owns(more.Id)) { }
            else if (name == AdapterDevice.TapName) record = record with { TapAdapter = more.Id, NewAdapters = [.. record.NewAdapters.Union([more.Id])] };
            else record = record with { MoreAdapters = [.. record.MoreAdapters, more.Id], NewAdapters = [.. record.NewAdapters.Union([more.Id])] };
            record = record with { AddsAdapter = null };
        }
        return record.AddsDriver == null ? record : record with { Drivers = [.. record.Drivers.Union(Added(record))], AddsDriver = null, DriversBefore = [] };
    }

    /// Goes on after a problem, so that as much as possible is removed.
    /// <exception cref="SetupFailed">Something is left. Then the files stay too, and it can be tried again.</exception>
    public void Uninstall(bool forgets)
    {
        NeedFree();
        // With the rights of the installer it would be the folder of another person.
        if (forgets && !machine.HasDesktop)
            throw new SetupFailed(ExitCode.Failed, "The profiles can only be deleted with the rights of the person they belong to, who is not signed in at this desktop or cannot be reached. Nothing was removed. Uninstall without deleting the profiles.");
        // An app that runs would write them again.
        var isClean = Try("close PassTunnel", machine.CloseApp);
        if (forgets) isClean &= Try("delete the profiles", machine.DeleteProfiles);
        isClean &= Try("delete the files of an update", machine.DeleteUpdate);
        isClean &= RemoveAll(Complete(machine.Record), keepsFiles: !isClean);
        if (!isClean) throw new SetupFailed(ExitCode.Failed, "Something could not be removed. Restart the computer and uninstall PassTunnel again.");
        // Of an installer that was ended while it unpacked.
        if (machine.Exists(Place.New)) Try("delete the files of an installer", () => machine.Delete(Place.New));
        machine.Say("PassTunnel is removed");
    }

    /// With something left, the files stay, because the uninstaller is needed again.
    private bool RemoveAll(Record record, bool keepsFiles = false)
    {
        var isClean = Try("close PassTunnel", machine.CloseApp);
        if (machine.Service != ServiceState.Missing)
        {
            machine.Say("Removing the service");
            if (machine.Service == ServiceState.Running) isClean &= Try("stop the service", machine.StopService);
            isClean &= Try("remove the service", machine.DeleteService);
        }
        isClean &= Try("remove the rules for names", machine.DeleteNameRules);
        foreach (var adapter in machine.Adapters.Where(adapter => record.Owns(adapter.Id)).ToArray())
        {
            machine.Say($"Removing the network adapter {adapter.Name}");
            isClean &= Try($"remove the network adapter {adapter.Name}", () => machine.DeleteAdapter(adapter.Id));
        }
        isClean &= RemoveDriver(record, isTap: false) & RemoveDriver(record, isTap: true);
        if (machine.HasGroup)
        {
            if (record.MadeGroup) isClean &= Try("remove the group", machine.DeleteGroup);
            else machine.Say($"The group {Group} stays: it was there before PassTunnel");
        }
        isClean &= Try("remove \"Start with Windows\"", machine.DeleteStartEntries);
        if (record.AddedPath) isClean &= Try("take the command from the PATH", () => RemovePath(record));
        if (!isClean || keepsFiles || !Try("delete the record", machine.DeleteRecord)) return false;
        machine.Say("Deleting the files");
        DeleteOld();
        // All or nothing: a folder with a file in use cannot be moved. Then the uninstaller is still there.
        if (machine.Exists(Place.Installed) && !Try("delete the files", () => machine.Move(Place.Installed, Place.Old))) return false;
        DeleteOld();
        return true;
    }

    /// PassTunnel works without it, so it is no reason to fail that there is no room.
    private void AddPath(ref Record record)
    {
        var path = machine.MachinePath;
        if (path.Contains(machine.CommandFolder)) return;
        if (!path.HasRoomFor(machine.CommandFolder))
        {
            machine.Say($"The PATH of this computer is full or not readable, so the command passtunnel was not added to it. It is in {machine.CommandFolder}");
            return;
        }
        // The record first, as with the group.
        var adding = record = machine.Record = record with { AddedPath = true, PathWasMissing = path.Text == null };
        undo.Push(("take the command from the PATH", () => RemovePath(adding)));
        machine.MachinePath = path.Add(machine.CommandFolder);
    }

    private void RemovePath(Record record)
    {
        var path = machine.MachinePath;
        var changed = path.Remove(machine.CommandFolder, record.PathWasMissing);
        if (changed != path) machine.MachinePath = changed;
    }

    /// If it cannot be deleted now, the next installer does it.
    private void DeleteOld()
    {
        if (machine.Exists(Place.Old)) Try("delete the old files", () => machine.Delete(Place.Old));
        if (machine.Exists(Place.Undone)) Try("delete the files of a version that was undone", () => machine.Delete(Place.Undone));
    }

    private bool RemoveDriver(Record record, bool isTap)
    {
        var name = isTap ? "driver tap-windows6" : "OpenVPN driver";
        var ours = (isTap ? machine.TapDrivers : machine.Drivers).Intersect(record.Drivers).ToList();
        if (ours.Count == 0) return true;
        if (DriverChoice.IsNeeded(machine, record, ours, isTap))
        {
            machine.Say($"The {name} stays: another program uses it");
            return true;
        }
        machine.Say($"Removing the {name}");
        return Try($"remove the {name}", () => DeleteDrivers(ours));
    }

    /// <param name="drivers">All of the same.</param>
    private void DeleteDrivers(IReadOnlyList<Driver> drivers)
    {
        if (drivers.Count == 0) return;
        var isTap = machine.TapDrivers.Any(drivers.Contains);
        foreach (var driver in drivers) machine.DeleteDriver(driver);
        // Harmless if it stays.
        if ((isTap ? machine.TapDrivers : machine.Drivers).Count == 0) Try("remove the rest of the driver", isTap ? machine.DeleteTapDriverRest : machine.DeleteDriverRest);
    }

    /// If something of it fails, the record goes on saying that the installation is not finished. So the next installer goes back to the version
    /// before, and does not take its files in `Place.Old` for a rest.
    private bool Undo()
    {
        var isUndone = true;
        while (undo.TryPop(out var step)) isUndone &= Try(step.What, step.Action);
        return isUndone && (restore == null || Try("restore the record", restore));
    }

    private bool Try(string what, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            machine.Say($"Could not {what}: {e.Message}");
            return false;
        }
    }
}
