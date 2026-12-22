namespace PassTunnel.Setup;

internal enum ExitCode
{
    Ok = 0, Failed = 1, Usage = 2,

    /// Installed, and the person is a member of the group only from the next sign-in.
    SignInAgain = 10,
    Newer = 20, OldDriver = 21, OtherAdapter = 22, Damaged = 23, Unsupported = 24,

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

    /// The service runs OpenVPN without rights, which needs a driver that lets everybody open it. Read in the source of 2.8.8 to 2.8.15.
    private static readonly Version OldestDriver = new(2, 8, 8);

    private readonly Stack<(string What, Action Action)> undo = [];

    /// The files are in `Place.New` already.
    /// <param name="user">Who is to connect, or null when nobody is signed in.</param>
    /// <param name="isNamed">Whether the administrator has asked for this user, who then also gets into the group on an update.</param>
    /// <returns>Whether that person has to sign in again first.</returns>
    /// <exception cref="SetupFailed">Nothing has changed, or its code says otherwise.</exception>
    public bool Install(Version version, User? user, bool isNamed = false)
    {
        if (machine.Unsupported is { } reason) throw new SetupFailed(ExitCode.Unsupported, reason);
        Recover();
        var before = machine.Record;
        if (before.Version > version)
            throw new SetupFailed(ExitCode.Newer, $"PassTunnel {before.Version} is installed, which is newer than {version}. Uninstall it first if you want the older one. Your profiles stay.");
        if (machine.Damage(Place.New) is { } damage)
            throw new SetupFailed(ExitCode.Damaged, $"The files are not complete: {damage}. Download the installer again, and check whether a virus scanner has taken something away.");
        var driver = PlanDriver(before);
        if (machine.Adapters.Any(adapter => adapter.Id != before.Adapter && adapter.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)))
            throw new SetupFailed(ExitCode.OtherAdapter, $"There is a network adapter named {Name} that this installer has not made. Give it another name or remove it, then try again.");

        try { return Change(version, user, isNamed, before, driver); }
        catch (Exception e)
        {
            machine.Say($"Failed: {e.Message}");
            var isUndone = Undo();
            var stays = before.Version == null ? "Nothing was installed." : $"PassTunnel {before.Version} is still there.";
            throw new SetupFailed(isUndone ? ExitCode.Undone : ExitCode.NotUndone,
                $"PassTunnel {version} could not be installed: {e.Message} " + (isUndone ? stays : "Not everything could be undone. Restart the computer and run the installer again."));
        }
    }

    private bool Change(Version version, User? user, bool isNamed, Record before, DriverPlan driver)
    {
        machine.Protect(Place.New);
        machine.Say("Closing PassTunnel");
        machine.CloseApp();
        var service = machine.Service;
        if (service == ServiceState.Running)
        {
            machine.Say("Stopping the service");
            // First, because it can also have stopped when this fails.
            undo.Push(("start the service", machine.StartService));
            machine.StopService();
        }

        machine.Say("Putting the files in place");
        var record = before with { IsUnfinished = true };
        // `before` can have a driver more by then.
        undo.Push(("restore the record", () => RestoreRecord(before)));
        machine.Record = record;
        if (machine.Exists(Place.Installed)) Move(Place.Installed, Place.Old);
        Move(Place.New, Place.Installed);
        undo.Push(("move the logs back", () => machine.MoveState(Place.Installed, Place.Old)));
        machine.MoveState(Place.Old, Place.Installed);

        if (driver != DriverPlan.Keep)
        {
            machine.Say("Adding the OpenVPN driver");
            machine.Record = record with { AddsDriver = true };
            if (machine.AddDriver(Place.Installed, updates: driver == DriverPlan.Update) is { } added)
            {
                // The old version works with a newer driver, and Windows would not take it away from the adapter.
                if (driver == DriverPlan.Add) undo.Push(("remove the driver", () => DeleteDrivers([added])));
                else before = before with { Drivers = [.. before.Drivers, added] };
                record = record with { Drivers = [.. record.Drivers, added] };
            }
            machine.Record = record;
        }
        if (machine.Adapters.FirstOrDefault(adapter => adapter.Id == record.Adapter) is not { IsThere: true })
        {
            machine.Say("Adding the network adapter");
            // Windows keeps the name of an adapter that is gone, and would not give it to a new one.
            if (record.Adapter is { } gone) machine.DeleteAdapter(gone);
            var adapter = machine.CreateAdapter();
            undo.Push(("remove the network adapter", () => machine.DeleteAdapter(adapter)));
            machine.Record = record = record with { Adapter = adapter };
        }
        var isNewMember = JoinGroup(user, isNamed, ref record);

        if (service == ServiceState.Missing)
        {
            machine.Say("Adding the service");
            machine.CreateService();
            undo.Push(("remove the service", machine.DeleteService));
        }
        machine.Say("Starting the service");
        undo.Push(("stop the service", machine.StopService));
        machine.StartService();

        machine.Record = record with { Version = version, IsUnfinished = false };
        undo.Clear();
        // The next installer deletes it if this one cannot.
        DeleteOld();
        machine.Say(before.Version == null ? $"PassTunnel {version} is installed" : $"PassTunnel {version} is installed. Before, it was {before.Version}");
        if (isNewMember) machine.Say($"{user!.Name} has to sign out of Windows and in again before the first connection");
        return isNewMember;
    }

    private void RestoreRecord(Record before)
    {
        if (before.Version == null) machine.DeleteRecord();
        else machine.Record = before;
    }

    private bool JoinGroup(User? user, bool isNamed, ref Record record)
    {
        // On an update the members are there, and whoever updates may have been left out on purpose.
        var hasMembers = machine.HasGroup && record.Version != null;
        if (!machine.HasGroup)
        {
            machine.Say($"Adding the group {Group}");
            // The record first: if the power goes off in between, nobody has to guess whose group it is.
            machine.Record = record = record with { MadeGroup = true };
            machine.CreateGroup();
            undo.Push(("remove the group", machine.DeleteGroup));
        }
        if (user == null)
        {
            if (!hasMembers) machine.Say($"Nobody is signed in, so nobody was added to the group {Group}. Add each person who is to connect");
            return false;
        }
        if (hasMembers && !isNamed || machine.IsMember(user)) return false;
        machine.Say($"Adding {user.Name} to the group {Group}");
        machine.AddMember(user);
        undo.Push(("remove the member", () => machine.RemoveMember(user)));
        return true;
    }

    private enum DriverPlan { Keep, Add, Update }

    private DriverPlan PlanDriver(Record record)
    {
        var there = machine.Drivers;
        if (there.Count == 0) return DriverPlan.Add;
        var best = there.Max(driver => driver.Version)!;
        // With somebody else's, all adapters stay as they are.
        if (there.Any(driver => !record.Drivers.Contains(driver)))
            return best >= OldestDriver ? DriverPlan.Keep
                : throw new SetupFailed(ExitCode.OldDriver, $"OpenVPN on this computer has the driver ovpn-dco {best}. PassTunnel needs {OldestDriver} or later. Update OpenVPN, then try again.");
        return best >= machine.DriverOf(Place.New) ? DriverPlan.Keep : DriverPlan.Update;
    }

    private void Move(Place from, Place to)
    {
        // Left by an installation that could not delete it.
        if (machine.Exists(to)) machine.Delete(to);
        machine.Move(from, to);
        undo.Push(("move the files back", () => machine.Move(to, from)));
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
        machine.CloseApp();
        if (machine.Service == ServiceState.Running) machine.StopService();
        if (machine.Exists(Place.Old))
        {
            if (machine.Exists(Place.Installed))
            {
                machine.MoveState(Place.Installed, Place.Old);
                machine.Delete(Place.Installed);
            }
            machine.Move(Place.Old, Place.Installed);
        }
        machine.Record = record with { IsUnfinished = false };
        if (machine.Service == ServiceState.Stopped) Try("start the service", machine.StartService);
    }

    /// What was made in the moment before the power went off, and is not in the record yet.
    private Record Complete(Record record)
    {
        if (!record.IsUnfinished) return record;
        // An installation only begins when no adapter of somebody else has this name.
        if (machine.Adapters.FirstOrDefault(adapter => adapter is { IsOpenVpn: true, Name: Name }) is { } made) record = record with { Adapter = made.Id };
        return record.AddsDriver ? record with { Drivers = machine.Drivers, AddsDriver = false } : record;
    }

    /// Goes on after a problem, so that as much as possible is removed.
    /// <exception cref="SetupFailed">Something is left. Then the files stay too, and it can be tried again.</exception>
    public void Uninstall(bool forgets)
    {
        // An app that runs would write them again.
        var isClean = Try("close PassTunnel", machine.CloseApp);
        if (forgets) isClean &= Try("delete the profiles", machine.DeleteProfiles);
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
        if (record.Adapter is { } adapter && machine.Adapters.Any(found => found.Id == adapter))
        {
            machine.Say("Removing the network adapter");
            isClean &= Try("remove the network adapter", () => machine.DeleteAdapter(adapter));
        }
        isClean &= RemoveDrivers(record);
        if (machine.HasGroup)
        {
            if (record.MadeGroup) isClean &= Try("remove the group", machine.DeleteGroup);
            else machine.Say($"The group {Group} stays: it was there before PassTunnel");
        }
        isClean &= Try("remove \"Start with Windows\"", machine.DeleteStartEntries);
        if (!isClean || keepsFiles || !Try("delete the record", machine.DeleteRecord)) return false;
        machine.Say("Deleting the files");
        DeleteOld();
        // All or nothing: a folder with a file in use cannot be moved. Then the uninstaller is still there.
        if (machine.Exists(Place.Installed) && !Try("delete the files", () => machine.Move(Place.Installed, Place.Old))) return false;
        DeleteOld();
        return true;
    }

    /// If it cannot be deleted now, the next installer does it.
    private void DeleteOld()
    {
        if (machine.Exists(Place.Old)) Try("delete the old files", () => machine.Delete(Place.Old));
    }

    private bool RemoveDrivers(Record record)
    {
        var ours = machine.Drivers.Intersect(record.Drivers).ToList();
        if (ours.Count == 0) return true;
        if (machine.HasOpenVpn || machine.Adapters.Any(adapter => adapter is { IsOpenVpn: true, IsThere: true } && adapter.Id != record.Adapter))
        {
            machine.Say("The OpenVPN driver stays: another program uses it");
            return true;
        }
        machine.Say("Removing the OpenVPN driver");
        return Try("remove the driver", () => DeleteDrivers(ours));
    }

    private void DeleteDrivers(IReadOnlyList<Driver> drivers)
    {
        foreach (var driver in drivers) machine.DeleteDriver(driver);
        // Harmless if it stays.
        if (machine.Drivers.Count == 0) Try("remove the rest of the driver", machine.DeleteDriverRest);
    }

    private bool Undo()
    {
        var isUndone = true;
        while (undo.TryPop(out var step)) isUndone &= Try(step.What, step.Action);
        return isUndone;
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
