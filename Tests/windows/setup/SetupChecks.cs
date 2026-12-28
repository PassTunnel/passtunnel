using PassTunnel.Shared;

namespace PassTunnel.Setup.Checks;

internal static class SetupChecks
{
    private static readonly ReleaseVersion V1 = new(1, 8, 0), V2 = new(1, 9, 0);
    private static readonly User Alice = new(@"PC\alice", "S-1-5-21-1-2-3-1001"), Bob = new(@"PC\bob", "S-1-5-21-1-2-3-1002");

    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("the PATH gets the command and keeps everything else", Command),
        ("a PATH without room, or that is no text, stops nothing", NoRoomOnPath),
        ("the first installation makes everything, and the person can connect", First),
        ("an update keeps adapter, group, members and logs", Updated),
        ("an update adds nobody but a user whose name was shown and confirmed", UpdateAddsNobody),
        ("an update by the app adds nobody at all, and says it when nobody is in the group", AppAddsNobody),
        ("an update by the app stops at a connection that nobody has agreed to end", StopsAtConnection),
        ("nobody loses a connection that begins in the last moment of an update", KeepsLastMoment),
        ("a silent update ends no app, and waits for one that ends by itself", Silent),
        ("a silent update after a power cut ends no app and no connection either", SilentAfterPowerCut),
        ("going back ends no connection either, also when nobody knows whether the service has stopped, and the next installer finishes it", KeepsWhenGoingBack),
        ("going back leaves a whole version, whatever cannot be moved or deleted", WholeWhenGoingBack),
        ("the service can connect after every installation, also one that went back", Admits),
        ("a log that cannot be written keeps nothing from going back", LogFails),
        ("a group without anybody Windows knows is said, on an update too", NobodyInGroup),
        ("a program that has our files open is named before anything changes", Held),
        ("a service of somebody else is refused, and a changed one is corrected", OthersService),
        ("the profiles of nobody are deleted without a person at the desktop", ForgetsNobody),
        ("without anybody signed in it says that nobody was added", NobodyThere),
        ("the same version repairs", Repaired),
        ("an older version is refused", OlderRefused),
        ("damaged files and an old Windows are refused before anything changes", RefusedFirst),
        ("a failure at any point leaves everything as it was", FailsAnywhere),
        ("a version whose service does not start gives way to the old one", BrokenUpdate),
        ("what cannot be undone is said, and the next installer goes back to the version before", NotUndone),
        ("a power cut at any point is repaired by the next installer", CutAnywhere),
        ("after a power cut the record and the files are of the same version, also when nothing is installed then", CutThenRefused),
        ("a power cut never puts older files that were left in the place of the version before", CutWithRest),
        ("a power cut at any point can be uninstalled", CutThenUninstalled),
        ("a driver of somebody else is used and stays", OthersDriver),
        ("a driver that Windows never deletes stops neither an uninstall nor an installation", KeptDriver),
        ("a driver that was left and that Windows prefers is no success", PreferredDriver),
        ("what went wrong is said so that a person can do something", Reasons),
        ("a restart that Windows wants is said", WantsRestart),
        ("beside a driver that Windows gives to no device, ours is added", UselessDriver),
        ("a driver that somebody else adds meanwhile is not ours", OthersDriverMeanwhile),
        ("of somebody else's drivers, only one that does harm is refused", OthersOldDriver),
        ("an adapter that would change the driver of others is not made", OthersOtherDriver),
        ("an adapter that another installer has moved to its driver stays, and an uninstall takes our package", MovedAdapter),
        ("an adapter whose driver is gone is made anew", LostDriver),
        ("our own older driver is updated, and a failure keeps the new one", OwnOlderDriver),
        ("a driver that Windows has under another number is not ours", ReusedNumber),
        ("an adapter with our name that is not ours is refused", OthersAdapter),
        ("the name of an adapter that is gone is taken back", AdapterGone),
        ("uninstalling leaves no trace, but the profiles", Uninstalled),
        ("the profiles go when the person asks for it", Forgotten),
        ("uninstalling leaves the driver to others who use it", DriverStays),
        ("a group that was there before stays", GroupStays),
        ("an uninstall that fails at any point can be repeated", UninstallAnywhere),
        ("an adapter that is broken and cannot be removed stops no update", StuckAdapter),
        ("Windows gets some more tries at an adapter, and not for ever", BusyDevices),
        ("an update from a version with one adapter makes the others, and going back takes them away", MoreAdapters),
        ("without all adapters PassTunnel is installed all the same, and what others have stays as it is", FewerAdapters)
    ];

    private static void That(bool isTrue, string what)
    {
        if (!isTrue) throw new CheckFailed(what);
    }

    private static void Same<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new CheckFailed($"{what}: expected\n{expected}\nfound\n{actual}");
    }

    /// An update to `V2` from `V1`, of which the power cut or somebody has made an end.
    internal static IEnumerable<(string Name, FakeMachine Machine)> CutUpdates() => Cut().Where(cut => cut.Item2.Kept is { IsUnfinished: true, Version: not null });

    private static ExitCode Code(Action action)
    {
        try { action(); }
        catch (SetupFailed e) { return e.Code; }
        return ExitCode.Ok;
    }

    private static void AppAddsNobody()
    {
        var machine = Installed();
        machine.Members = [];
        Same(ExitCode.NobodyMay, new Setup(Unpacked(machine, V2)).Install(V2, Bob, isNamed: true, isConfirmed: true, isUpdate: true), "with a name that no window has shown");
        Same(0, machine.Members!.Count, "members");
        // Somebody has deleted the group. A window would have to say who gets into the new one.
        machine = Installed();
        machine.Members = null;
        Same(ExitCode.NobodyMay, new Setup(Unpacked(machine, V2)).Install(V2, Alice, isUpdate: true), "without the group");
        Same(0, machine.Members!.Count, "members of the new group");
    }

    private static void StopsAtConnection()
    {
        foreach (var isLate in new[] { false, true })
        {
            var machine = Unpacked(Installed(), V2);
            (machine.HasConnection, machine.ConnectsMeanwhile) = (!isLate, isLate);
            machine.Folders[Place.New] = machine.Folders[Place.New] with { IsProtected = true };
            var before = machine.All;
            Same(ExitCode.Connected, Code(() => new Setup(machine).Install(V2, Alice, isUpdate: true)), "with a connection");
            Same((before, ServiceState.Running, !isLate), (machine.All, machine.State, machine.AppRuns), "the computer");
            Same(ExitCode.Ok, new Setup(machine).Install(V2, Alice, isUpdate: true, endsConnection: true), "with a yes");
        }
        // The installer's own window says it.
        var other = Installed();
        other.HasConnection = true;
        Same(ExitCode.Ok, Install(other, V2), "by hand");
    }

    private static void KeepsLastMoment()
    {
        foreach (var isSilent in new[] { false, true })
        {
            var machine = Unpacked(Installed(), V2);
            machine.Folders[Place.New] = machine.Folders[Place.New] with { IsProtected = true };
            (machine.AppRuns, machine.ConnectsAtTheEnd) = (false, true);
            var before = machine.All;
            Same(ExitCode.Connected, Code(() => new Setup(machine).Install(V2, null, isUpdate: true, isSilent: isSilent)), "exit code");
            Same((before, true, false), (machine.All, machine.HasConnection, machine.HasLostConnection), "the computer");
        }
    }

    private static void Silent()
    {
        var machine = Unpacked(Installed(), V2);
        machine.Folders[Place.New] = machine.Folders[Place.New] with { IsProtected = true };
        machine.AppRuns = true;
        var before = machine.All;
        Same(ExitCode.AppOpen, Code(() => new Setup(machine).Install(V2, null, isUpdate: true, isSilent: true)), "with an app that stays open");
        Same((before, true, ServiceState.Running), (machine.All, machine.AppRuns, machine.State), "the computer");
        machine.EndsByItself = true;
        Same(ExitCode.Ok, new Setup(machine).Install(V2, null, isUpdate: true, isSilent: true), "with one that ends");
        Same((V2, false), (machine.Kept.Version, machine.HasLostConnection), "afterwards");
        // The word alone does nothing.
        machine = Unpacked(Installed(), V2);
        machine.AppRuns = true;
        Same(ExitCode.Ok, new Setup(machine).Install(V2, Alice, isSilent: true), "without /UPDATE");
    }

    private static void SilentAfterPowerCut()
    {
        var count = 0;
        foreach (var (name, machine) in CutUpdates())
        {
            Unpacked(machine, V2);
            // Windows starts it when it can.
            if (machine.State == ServiceState.Stopped && machine.Exists(Place.Installed)) machine.State = ServiceState.Running;
            var service = machine.State;
            machine.AppRuns = true;
            Same(ExitCode.AppOpen, Code(() => new Setup(machine).Install(V2, null, isUpdate: true, isSilent: true)), $"{name}: with the app");
            That(machine.AppRuns && machine.State == service, $"{name}: something was closed");
            machine.AppRuns = false;
            if (service == ServiceState.Running)
            {
                machine.ConnectsAtTheEnd = true;
                Same(ExitCode.Connected, Code(() => new Setup(machine).Install(V2, null, isUpdate: true, isSilent: true)), $"{name}: with a connection");
                (machine.ConnectsAtTheEnd, machine.HasConnection) = (false, false);
                count++;
            }
            Same(ExitCode.Ok, new Setup(machine).Install(V2, null, isUpdate: true, isSilent: true), $"{name}: at last");
            Same((V2, false, false), (machine.Kept.Version, machine.Kept.IsUnfinished, machine.HasLostConnection), $"{name}: afterwards");
        }
        That(count > 0, "no power cut left a service that runs");
    }

    private static void KeepsWhenGoingBack()
    {
        var good = Unpacked(Installed(), V2);
        good.AppRuns = false;
        new Setup(good).Install(V2, null, isUpdate: true, isSilent: true);
        var kept = 0;
        foreach (var hangs in new[] { false, true })
        for (var at = 1; ; at++)
        {
            var machine = Unpacked(Installed(), V2);
            (machine.AppRuns, machine.ConnectsWith, machine.Hangs) = (false, V2, hangs);
            machine.FailsAt = machine.Changes + at;
            if (machine.FailsAt > good.Changes) break;
            var code = Code(() => new Setup(machine).Install(V2, null, isUpdate: true, isSilent: true));
            That(!machine.HasLostConnection, $"change {at}: a connection has ended");
            if (code != ExitCode.NotUndone) continue;
            kept++;
            Same((true, true, ServiceState.Running, V2, V1), (machine.HasConnection, machine.Kept.IsUnfinished, machine.State, machine.Folders[Place.Installed].Version, machine.Folders[Place.Old].Version), $"change {at}: it stays");
            (machine.HasConnection, machine.ConnectsWith, machine.FailsAt) = (false, null, 0);
            Same(ExitCode.Ok, new Setup(Unpacked(machine, V2)).Install(V2, null, isUpdate: true, isSilent: true), $"change {at}: the next installer");
            Same((V2, false), (machine.Kept.Version, machine.Kept.IsUnfinished), $"change {at}: afterwards");
        }
        Same((true, 0), (kept > 0, kept % 2), "how many failed after somebody had connected");
    }

    private static void WholeWhenGoingBack()
    {
        var (count, stayed) = (0, 0);
        foreach (var at in Enumerable.Range(1, 12))
        foreach (var (name, machine) in CutUpdates())
        {
            if (!machine.Exists(Place.Installed) || !machine.Exists(Place.Old)) continue;
            machine.AppRuns = false;
            machine.FailsAt = machine.Changes + at;
            try { new Setup(machine).GoBack(); }
            catch (InvalidOperationException) { stayed++; }
            var files = machine.Folders.GetValueOrDefault(Place.Installed);
            That(files is { IsWhole: true } && (files.Version == V1 || machine.Kept.IsUnfinished && machine.Exists(Place.Old)), $"{name}, change {at}: what is there\n{machine.All}");
            machine.FailsAt = 0;
            // As `Update.After` does.
            if (!machine.Kept.IsUnfinished) machine.StartService();
            // What is left is in nobody's way.
            BackToV1(machine, $"{name}, change {at}");
            count++;
        }
        That(count > 20 && stayed > 0, $"only {count} were tried, and {stayed} stayed");
    }

    private static void Admits()
    {
        var machine = Installed();
        That(machine.Connects, "after the first");
        machine.Broken = V2;
        Same(ExitCode.Undone, Code(() => Install(machine, V2)), "a version that does not start");
        That(machine.State == ServiceState.Running && machine.Connects, "after going back");
        machine.Broken = null;
        Install(machine, V2);
        That(machine.Connects, "after an update");
    }

    private static void LogFails()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-log-").FullName;
        try
        {
            var machine = Unpacked(Installed(), V2);
            machine.Broken = V2;
            var before = machine.Folders[Place.Installed];
            var log = Path.Combine(folder, "setup.log");
            var output = new Output(log);
            machine.Writes = text =>
            {
                output.Say(text);
                if (text != "Stopping the service") return;
                // From now on nothing can be written.
                That(File.ReadAllText(log).Contains(text), "the log is empty");
                File.Delete(log);
                Directory.CreateDirectory(log);
            };
            Same(ExitCode.Undone, Code(() => new Setup(machine).Install(V2, Alice)), "a version that does not start");
            Same((before, ServiceState.Running), (machine.Folders[Place.Installed], machine.State), "the version before");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static FakeMachine Unpacked(FakeMachine machine, ReleaseVersion version)
    {
        machine.Folders[Place.New] = new(version, IsProtected: false);
        return machine;
    }

    private static ExitCode Install(FakeMachine machine, ReleaseVersion version, User? user = null, bool isNamed = false, bool isConfirmed = false) =>
        new Setup(Unpacked(machine, version)).Install(version, user ?? Alice, isNamed, isConfirmed);

    /// With an older version that is in use.
    private static FakeMachine Installed()
    {
        var machine = new FakeMachine();
        Install(machine, V1);
        machine.AppRuns = machine.HasStartEntry = true;
        return machine;
    }

    /// The app is closed in any case, and the installer deletes what it has unpacked.
    private static string Settled(FakeMachine machine)
    {
        machine.Folders.Remove(Place.New);
        return machine.All;
    }

    private static void Command()
    {
        var folder = new FakeMachine().CommandFolder;
        var longPath = string.Concat(Enumerable.Repeat(@"%SystemRoot%\tools;;", 400)) + @"C:\elsewhere";
        foreach (var kind in new[] { Microsoft.Win32.RegistryValueKind.String, Microsoft.Win32.RegistryValueKind.ExpandString })
        foreach (var text in new[] { null, "", ";", longPath, longPath + ";", "one;\"" + folder.ToLowerInvariant() + "\\\";two" })
        {
            var machine = new FakeMachine();
            var before = machine.MachinePath = new(text, kind);
            Install(machine, V1);
            Install(machine, V2);
            var expected = string.IsNullOrEmpty(text) ? folder : text.StartsWith("one;") ? text : text + ";" + folder;
            That(machine.MachinePath == before with { Text = expected }, "PATH or its kind changed on repair");
            new Setup(machine).Uninstall(false);
            That(machine.MachinePath == before, "PATH was not restored");
        }
        foreach (var ours in new[] { folder, folder.ToUpperInvariant() + "\\", $"\"{folder}\"" })
        {
            var installed = Installed();
            installed.MachinePath = installed.MachinePath with { Text = "first;" + ours + ";;last" };
            new Setup(installed).Uninstall(false);
            Same("first;;last", installed.MachinePath.Text, "after what others have added");
        }
    }

    private static void NoRoomOnPath()
    {
        var full = new string('x', SearchPath.Longest - new FakeMachine().CommandFolder.Length - 1);
        foreach (var (path, isAdded) in new (SearchPath, bool)[]
        {
            (new(full, Microsoft.Win32.RegistryValueKind.ExpandString), true),
            (new(full + "x", Microsoft.Win32.RegistryValueKind.ExpandString), false),
            (new(null, Microsoft.Win32.RegistryValueKind.MultiString), false)
        })
        {
            var machine = new FakeMachine { MachinePath = path };
            Same(ExitCode.Ok, Install(machine, V1), "exit code");
            Same(isAdded, machine.MachinePath != path, "added");
            Same(isAdded, machine.Kept.AddedPath, "the record");
            Same(isAdded, !machine.Said.Any(text => text.Contains("PATH")), "nothing is said");
            new Setup(machine).Uninstall(false);
            Same(path, machine.MachinePath, "afterwards");
        }
    }

    private static void First()
    {
        var machine = new FakeMachine();
        Same(ExitCode.Ok, Install(machine, V1), "result");
        That(!machine.Said.Any(line => line.Contains("sign out")), "it asks for a sign-out");
        Same(ServiceState.Running, machine.State, "service");
        Same(new Files(V1, HasState: true), machine.Folders.Single().Value, "files");
        Same(Alice.Name, machine.Members!.Single(), "members");
        Same("PassTunnel, PassTunnel 2, PassTunnel 3, PassTunnel 4", string.Join(", ", machine.AdapterList.Select(adapter => adapter.Name)), "adapters");
        That(machine.AdapterList[0].Id == machine.Kept.Adapter && machine.AdapterList.Skip(1).Select(adapter => adapter.Id).SequenceEqual(machine.Kept.MoreAdapters), "adapters in the record");
        That(machine.Kept is { NewAdapters: [], AddsAdapter: null }, "the record is not finished");
        Same(machine.DriverList.Single(), machine.Kept.Drivers.Single(), "driver in the record");
        That(machine.Kept is { IsUnfinished: false, MadeGroup: true } && machine.Kept.Version == V1, "the record is not complete");
    }

    private static void Updated()
    {
        var machine = Installed();
        var (adapters, driver) = (string.Join(", ", machine.AdapterList), machine.DriverList.Single());
        Same(ExitCode.Ok, Install(machine, V2), "result");
        Same(new Files(V2, HasState: true), machine.Folders.Single().Value, "files");
        Same((adapters, driver, ServiceState.Running), (string.Join(", ", machine.AdapterList), machine.DriverList.Single(), machine.State), "adapter, driver and service");
        That(machine.Kept.Version == V2 && machine.HasStartEntry && machine.HasProfiles && !machine.AppRuns, "record, start entry, profiles, app");
    }

    private static void UpdateAddsNobody()
    {
        var machine = Installed();
        Same(ExitCode.Ok, Install(machine, V2, Bob), "result");
        Same(Alice.Name, machine.Members!.Single(), "members");
        Same(ExitCode.Ok, Install(machine, V2, Bob, isNamed: true), "result without a window");
        Same(Alice.Name, machine.Members!.Single(), "members without a window");
        That(machine.Said.Any(line => line.Contains(@"""PC\bob"" /add")), "it does not say how to add the user");
        Same(ExitCode.Ok, Install(machine, V2, Bob, isNamed: true, isConfirmed: true), "result for the named one");
        Same(2, machine.Members!.Count, "members");
    }

    private static void NobodyInGroup()
    {
        foreach (var deleted in new[] { false, true })
        {
            var machine = Installed();
            // An administrator has removed the only member, or the account is gone.
            if (deleted) machine.Deleted.Add(Alice.Name);
            else machine.Members!.Clear();
            Same(ExitCode.NobodyMay, new Setup(Unpacked(machine, V2)).Install(V2, Bob), "result");
            That(machine.Said.Contains(Setup.NobodyMay) && !machine.Members!.Contains(Bob.Name), "it does not say it, or adds somebody");
        }
    }

    private static void Held()
    {
        var machine = Installed();
        var (before, changes) = (machine.All, machine.Changes);
        machine.Programs.Add("backup.exe (process 7)");
        foreach (var action in new Action[] { () => Install(machine, V2), () => new Setup(machine).Uninstall(forgets: true) })
        {
            try { action(); }
            catch (SetupFailed e) { That(e.Code == ExitCode.InUse && e.Message.Contains("backup.exe (process 7)"), $"{e.Code} {e.Message}"); }
            Same((before, changes, true), (Settled(machine), machine.Changes, machine.AppRuns), "computer");
        }
    }

    private static void OthersService()
    {
        var machine = new FakeMachine { State = ServiceState.Stopped, IsServiceOurs = false };
        var before = machine.All;
        Same(ExitCode.OtherService, Code(() => Install(machine, V1)), "exit code");
        Same((before, 0), (Settled(machine), machine.Changes), "computer");
        machine = Installed();
        machine.IsServiceOurs = false;
        Install(machine, V1);
        That(machine is { IsServiceOurs: true, State: ServiceState.Running }, "a repair leaves it");
    }

    private static void ForgetsNobody()
    {
        var machine = Installed();
        var (before, changes) = (machine.All, machine.Changes);
        machine.HasDesktop = false;
        Same(ExitCode.Failed, Code(() => new Setup(machine).Uninstall(forgets: true)), "exit code");
        Same((before, changes), (machine.All, machine.Changes), "computer");
        new Setup(machine).Uninstall(forgets: false);
    }

    private static void NobodyThere()
    {
        var machine = Unpacked(new(), V1);
        Same(ExitCode.NobodyMay, new Setup(machine).Install(V1, null), "result");
        That(machine.Members!.Count == 0 && machine.Said.Any(line => line.Contains("nobody was added")), "it does not say it");
    }

    private static void Repaired()
    {
        var machine = Installed();
        var before = machine.All;
        machine.State = ServiceState.Missing;
        machine.Members = null;
        Same(ExitCode.Ok, Install(machine, V1), "result with a new group");
        Same(before, machine.All, "computer");
    }

    private static void OlderRefused()
    {
        var machine = Installed();
        Install(machine, V2);
        var before = machine.All;
        Same(ExitCode.Newer, Code(() => Install(machine, V1)), "exit code");
        Same(before, Settled(machine), "computer");
    }

    private static void RefusedFirst()
    {
        var machine = Installed();
        var (before, changes) = (machine.All, machine.Changes);
        machine.DamageOfNew = "PassTunnel.dll is missing";
        Same(ExitCode.Damaged, Code(() => Install(machine, V2)), "exit code");
        machine.Unsupported = "too old";
        Same(ExitCode.Unsupported, Code(() => Install(machine, V2)), "exit code");
        Same((before, changes, true), (Settled(machine), machine.Changes, machine.AppRuns), "computer");
    }

    private static readonly (string Name, Func<FakeMachine> Make)[] Starts =
    [
        ("new", () => new()),
        ("installed", Installed),
        ("with one adapter", WithOneAdapter),
        ("stopped", () => { var machine = Installed(); machine.State = ServiceState.Stopped; return machine; }),
        ("with OpenVPN", () => { var machine = new FakeMachine { HasOpenVpn = true, HasDriverRest = true }; machine.DriverList.Add(new("oem3.inf", new(2, 8, 10, 0))); return machine; }),
        ("with an older OpenVPN", () => WithOthers(new(1, 3, 3, 0), out _)),
        ("with a group", () => new() { Members = ["admin"] })
    ];

    private static void FailsAnywhere()
    {
        foreach (var (name, make) in Starts)
        {
            var good = make();
            var first = good.Changes;
            Install(good, V2);
            // The last change is that the old files are deleted, and may fail.
            var last = name is "installed" or "stopped" or "with one adapter" ? good.Changes - 1 : good.Changes;
            That(last - first > 5, "hardly anything happened");
            for (var step = 0; step < 2 * (last - first); step++)
            {
                var (at, isAfter) = (first + 1 + step / 2, step % 2 == 1);
                var machine = make();
                var before = machine.All;
                (machine.FailsAt, machine.FailsAfter) = (at, isAfter);
                var where = $"{name}, {(isAfter ? "after" : "before")} change {at - first}";
                var code = Code(() => Install(machine, V2));
                // An adapter less is no reason to fail.
                if (code == ExitCode.Ok && machine.Said.Any(line => line.Contains("could not be added")))
                    That(machine.AdapterList.Count(adapter => adapter.Name.StartsWith("PassTunnel")) is >= 1 and < 4 && machine.AdapterList.All(adapter => adapter.Id == FakeMachine.SomeAdapter || machine.Kept.Owns(adapter.Id)), $"{where}: adapters");
                else
                {
                    Same(ExitCode.Undone, code, $"{where}, exit code");
                    Same(before, Settled(machine), $"{where}, computer");
                }
                // And then it works.
                machine.FailsAt = 0;
                Install(machine, V2);
                Same(4, machine.AdapterList.Count(adapter => adapter.Name.StartsWith("PassTunnel")), $"{where}: adapters afterwards");
                That(machine.State == ServiceState.Running && machine.Kept.Version == V2, $"{where}: no installation afterwards");
            }
        }
    }

    private static void BrokenUpdate()
    {
        var machine = Installed();
        var before = machine.All;
        machine.Broken = V2;
        Same(ExitCode.Undone, Code(() => Install(machine, V2)), "exit code");
        Same(before, Settled(machine), "computer");
    }

    private static void NotUndone()
    {
        // The new one does not start. Then each step back fails once.
        FakeMachine Broken()
        {
            var machine = WithOneAdapter();
            machine.Broken = V2;
            return machine;
        }
        var good = Broken();
        var first = good.Changes;
        Same(ExitCode.Undone, Code(() => Install(good, V2)), "exit code");
        var said = new List<string>();
        for (var at = first + 1; at <= good.Changes; at++)
        {
            var machine = Broken();
            machine.FailsAt = at;
            var code = Code(() => Install(machine, V2));
            if (code == ExitCode.Undone) continue;
            var where = $"change {at - first}";
            Same((ExitCode.NotUndone, true), (code, machine.Kept.IsUnfinished), $"{where}: exit code and record");
            said.AddRange(machine.Said.Where(line => line.StartsWith("Could not")));
            BackToV1(machine, where);
            Same((1, 0), (machine.AdapterList.Count, machine.Kept.MoreAdapters.Count), $"{where}: adapters");
        }
        foreach (var what in new[] { "start the service", "move the files back", "restore the record" }) That(said.Any(line => line.StartsWith($"Could not {what}")), $"it was not tried, or not said: {what}");
    }

    /// With an installer that then installs nothing.
    private static void BackToV1(FakeMachine machine, string where)
    {
        machine.FailsAt = 0;
        machine.DamageOfNew = "PassTunnel.dll is missing";
        Same(ExitCode.Damaged, Code(() => Install(machine, V2)), $"{where}: the next installer");
        Settled(machine);
        Same((V1, false, ServiceState.Running), (machine.Kept.Version, machine.Kept.IsUnfinished, machine.State), $"{where}: record and service");
        Same(new Files(V1, HasState: true), machine.Folders.Single().Value, $"{where}: files");
    }

    private static IEnumerable<(string, FakeMachine)> Cut()
    {
        foreach (var (name, make) in Starts)
        {
            var good = make();
            var first = good.Changes;
            Install(good, V2);
            for (var at = first + 1; at <= good.Changes; at++)
            {
                foreach (var isAfter in new[] { false, true })
                {
                    var machine = make();
                    (machine.CutAt, machine.CutsAfter) = (at, isAfter);
                    try { Install(machine, V2); }
                    catch (Exception e) when (e is PowerCut or SetupFailed) { }
                    machine.PowerOn();
                    // As Windows starts again: the service with it, if it can.
                    machine.AppRuns = false;
                    if (machine.State == ServiceState.Running) machine.State = ServiceState.Stopped;
                    yield return ($"{name}, power cut {(isAfter ? "after" : "before")} change {at - first}", machine);
                }
            }
        }
    }

    private static void CutAnywhere()
    {
        foreach (var (name, machine) in Cut())
        {
            Install(machine, V2);
            Same((ServiceState.Running, V2, false), (machine.State, machine.Kept.Version, machine.Kept.IsUnfinished), name);
            Same(new Files(V2, HasState: true), machine.Folders.Single().Value, $"{name}: files");
            Same(machine.AdapterList.Single(adapter => adapter.Name == "PassTunnel").Id, machine.Kept.Adapter, $"{name}: adapter");
            Same((4, 3), (machine.AdapterList.Count(adapter => machine.Kept.Owns(adapter.Id)), machine.Kept.MoreAdapters.Distinct().Count()), $"{name}: adapters");
        }
    }

    private static void CutThenRefused()
    {
        var versions = new HashSet<ReleaseVersion>();
        foreach (var (name, machine) in Cut())
        {
            machine.DamageOfNew = "PassTunnel.dll is missing";
            Same(ExitCode.Damaged, Code(() => Install(machine, V2)), $"{name}: exit code");
            Settled(machine);
            var files = machine.Folders.GetValueOrDefault(Place.Installed);
            Same((files?.Version, false), (machine.Kept.Version, machine.Kept.IsUnfinished), $"{name}: record");
            That(machine.Folders.Count == (files == null ? 0 : 1), $"{name}: folders\n{machine.All}");
            if (files != null) versions.Add(files.Version);
            // With the version before, nothing is there that it would not remove.
            if (name.StartsWith("with one adapter") && files!.Version == V1) Same((1, 0), (machine.AdapterList.Count, machine.Kept.MoreAdapters.Count), $"{name}: adapters");
        }
        Same(2, versions.Count, "versions that were found");
    }

    private static void CutWithRest()
    {
        FakeMachine WithRest()
        {
            var machine = Installed();
            machine.Folders[Place.Old] = new(new(1, 7, 0));
            // The next installer cannot delete it at once either.
            machine.FailsAt = machine.Changes + 1;
            return machine;
        }
        var good = WithRest();
        var first = good.Changes;
        Install(good, V2);
        That(good.Said.Any(line => line.StartsWith("Could not delete the old files")), "the old files did not stay");
        for (var at = first + 2; at <= good.Changes; at++)
        {
            var machine = WithRest();
            machine.CutAt = at;
            try { Install(machine, V2); }
            catch (Exception e) when (e is PowerCut or SetupFailed) { }
            machine.PowerOn();
            if (machine.State == ServiceState.Running) machine.State = ServiceState.Stopped;
            machine.AppRuns = false;
            machine.DamageOfNew = "PassTunnel.dll is missing";
            Same(ExitCode.Damaged, Code(() => Install(machine, V2)), "exit code");
            Same(machine.Folders[Place.Installed].Version, machine.Kept.Version, $"files and record after change {at - first}");
        }
    }

    private static void CutThenUninstalled()
    {
        foreach (var (name, machine) in Cut())
        {
            // Without its files there is no uninstaller, and the installer has to be run first.
            if (!machine.Exists(Place.Installed)) continue;
            new Setup(machine).Uninstall(forgets: false);
            That(machine.State == ServiceState.Missing && machine.Folders.Count == 0 && machine.AdapterList.All(adapter => adapter.Id == FakeMachine.SomeAdapter) && machine.Members?.Contains("admin") != false, $"{name}: something is left\n{machine.All}");
        }
    }

    private static void OthersDriver()
    {
        var machine = Starts.Single(start => start.Name == "with OpenVPN").Make();
        var driver = machine.DriverList.Single();
        Install(machine, V1);
        Same(driver, machine.DriverList.Single(), "driver");
        That(machine.Kept.Drivers.Count == 0, "it is in the record as ours");
        new Setup(machine).Uninstall(forgets: false);
        That(machine.DriverList.Single() == driver && machine.HasDriverRest, "it is gone");
    }

    private static void KeptDriver()
    {
        var machine = Installed();
        machine.KeepsDrivers = true;
        new Setup(machine).Uninstall(forgets: false);
        That(machine.State == ServiceState.Missing && machine.Folders.Count == 0 && machine.AdapterList.Count == 0, "more than the driver is left");
        Install(machine, V1);
        Same(1, machine.DriverList.Count, "drivers");

        // After an installation that did not finish.
        machine = new() { CutAt = 9 };
        try { Install(machine, V1); }
        catch (Exception e) when (e is PowerCut or SetupFailed) { }
        That(machine.DriverList.Count == 1, "it was cut before the driver, so this shows nothing");
        machine.PowerOn();
        if (machine.State == ServiceState.Running) machine.State = ServiceState.Stopped;
        machine.KeepsDrivers = true;
        Same(ExitCode.Ok, Code(() => Install(machine, V1)), "exit code after a cut");
    }

    private static void PreferredDriver()
    {
        var machine = new FakeMachine();
        machine.DriverList.Add(new("oem20.inf", new(1, 2, 1, 0)) { Date = new(2030, 1, 1) });
        Same(ExitCode.Undone, Code(() => Install(machine, V1)), "exit code");
        That(machine.AdapterList.Count == 0 && machine.DriverList.Count == 1 && machine.State == ServiceState.Missing, "something is left");

        // A device without a driver uses none.
        machine = new();
        machine.DriverList.Add(new("oem20.inf", new(1, 2, 1, 0)));
        machine.AdapterList.Add(new(FakeMachine.SomeAdapter, "Acme", true, true));
        Same(ExitCode.Ok, Code(() => Install(machine, V1)), "exit code beside a device without a driver");
    }

    private static void Reasons()
    {
        static string Of(Exception problem) => Setup.Reason(problem);
        static Exception Tool(string number) => WindowsMachine.Known($"tapctl.exe failed with 1: Creating network adapter failed (error {number}).") ?? new InvalidOperationException("unknown");
        That(Of(Tool("0xe0000203")).Contains("Restart the computer") && !Of(Tool("0xe0000203")).Contains("0xe"), "no driver");
        foreach (var number in new[] { "0xe0000248", "0xE0000249" }) That(Of(Tool(number)).Contains("IT department"), number);
        That(Of(new System.ComponentModel.Win32Exception(1072)).Contains("Restart the computer"), "a service that is being deleted");
        That(Of(Tool("0x5")).StartsWith("unknown. ") && Of(Tool("0x5")).Contains("setup.log"), "another one");
    }

    private static void WantsRestart()
    {
        var user = new User("alice", "S-1-5-21-1");
        Same(ExitCode.Restart, Install(new() { WantsRestart = true }, V1, user), "exit code");
        Same(ExitCode.NobodyMay, new Setup(Unpacked(new() { WantsRestart = true }, V1)).Install(V1, null), "exit code when nobody may connect");
    }

    private static void UselessDriver()
    {
        // The second one is newer than ours, and Windows would prefer it.
        foreach (var other in new[] { new Driver("oem84.inf", new(1, 3, 3, 0)) { Date = new(2025, 8, 6) }, new Driver("oem84.inf", new(3, 0, 1, 0)) { Date = new(2027, 8, 6) } })
        {
            FakeMachine With()
            {
                var machine = new FakeMachine { DriverList = { other }, Useless = { other } };
                return machine;
            }
            var before = With().All;
            var good = With();
            Install(good, V1);
            var ours = good.DriverList.Single(driver => driver != other);
            Same((FakeMachine.Shipped, ours), (ours.Version, good.Kept.Drivers.Single()), "ours");
            Same(ours.Name, good.AdapterList.Single(adapter => adapter.Name == Setup.Name).Driver, "driver of the adapter");
            Install(good, V2);
            Same(2, good.DriverList.Count, "drivers after an update");
            new Setup(good).Uninstall(forgets: false);
            Same(other, good.DriverList.Single(), "driver after the uninstall");

            var count = With();
            Install(count, V1);
            for (var at = 1; at <= count.Changes; at++)
            {
                foreach (var isAfter in new[] { false, true })
                {
                    var machine = With();
                    (machine.FailsAt, machine.FailsAfter) = (at, isAfter);
                    try { Install(machine, V1); }
                    catch (SetupFailed e)
                    {
                        Same(ExitCode.Undone, e.Code, $"exit code after change {at}");
                        // With another package there, the file of the driver stays.
                        machine.HasDriverRest = false;
                        Same(before, Settled(machine), $"computer after change {at}");
                    }
                }
            }
        }

        // It works for somebody, so ours is no help, and would change it for them.
        var used = WithOthers(new(1, 3, 3, 0), out var theirs);
        used.Useless.Add(theirs);
        Same(ExitCode.Undone, Code(() => Install(used, V1)), "exit code beside an adapter of others");
        Same(theirs, used.DriverList.Single(), "driver of others");
    }

    private static void OthersDriverMeanwhile()
    {
        foreach (var version in new[] { new Version(2, 8, 10, 0), new Version(3, 0, 1, 0) })
        {
            var other = new Driver("oem99.inf", version);
            // At the end, at a failure and at a power cut.
            foreach (var isCut in new[] { false, true })
            {
                var good = new FakeMachine { AddedByOthers = other };
                Install(good, V1);
                That(good.Kept.Drivers.Single().Version == FakeMachine.Shipped, "the driver of somebody else is in the record as ours");
                for (var at = 1; at <= good.Changes; at++)
                {
                    var machine = new FakeMachine { AddedByOthers = other, FailsAt = isCut ? 0 : at, FailsAfter = true, CutAt = isCut ? at : 0, CutsAfter = true };
                    try { Install(machine, V1); }
                    catch (Exception e) when (e is PowerCut or SetupFailed) { }
                    machine.PowerOn();
                    if (machine.State == ServiceState.Running) machine.State = ServiceState.Stopped;
                    var wasThere = machine.DriverList.Contains(other);
                    new Setup(machine).Uninstall(forgets: false);
                    That(machine.DriverList.SequenceEqual(wasThere ? [other] : []), $"drivers after change {at}: {string.Join(' ', machine.DriverList)}");
                }
            }
        }
    }

    private static void OthersOldDriver()
    {
        foreach (var (version, isGood) in new[]
        {
            ("1.2.1.0", false), ("1.3.0.0", false), ("1.3.1.0", true), ("1.3.3.0", true), ("1.3.4.0", true), ("2.0.0.0", false), ("2.5.8.0", false),
            ("2.5.9.0", true), ("2.8.0.0", false), ("2.8.1.0", false), ("2.8.2.0", true), ("2.8.7.0", true), ("3.0.1.0", true)
        })
        {
            // Whether or not one of their adapters is there.
            foreach (var hasAdapter in new[] { true, false })
            {
                var machine = WithOthers(Version.Parse(version), out var driver);
                if (!hasAdapter) machine.AdapterList.Clear();
                var before = machine.All;
                // Left by a program that is gone: ours comes beside it.
                var isLeft = !isGood && !hasAdapter;
                Same(isGood || isLeft ? ExitCode.Ok : ExitCode.OldDriver, Code(() => Install(machine, V1)), $"exit code with {version}");
                if (isLeft) Same(FakeMachine.Shipped, machine.DriverList.Single(found => found.Name == machine.AdapterList[0].Driver).Version, $"driver of the adapter with {version}");
                else Same(driver, machine.DriverList.Single(), "driver");
                if (isGood || isLeft) new Setup(machine).Uninstall(forgets: false);
                else Same(0, machine.Changes, "changes");
                Same(before, Settled(machine), $"computer with {version}");
            }
        }
    }

    /// Another OpenVPN with its driver and an adapter on it.
    private static FakeMachine WithOthers(Version version, out Driver driver)
    {
        var machine = new FakeMachine { HasOpenVpn = true, HasDriverRest = true };
        driver = new("oem3.inf", version) { Date = new(2026, 3, 1) };
        machine.DriverList.Add(driver);
        machine.AdapterList.Add(new(FakeMachine.SomeAdapter, "OpenVPN Data Channel Offload", true, true, driver.Name));
        return machine;
    }

    private static void OthersOtherDriver()
    {
        // The date counts more than the version.
        foreach (var version in new[] { new Version(2, 8, 15, 0), new Version(1, 3, 1, 0) })
        {
            var machine = WithOthers(new(1, 3, 3, 0), out _);
            machine.DriverList.Add(new("oem4.inf", version) { Date = new(2026, 9, 1) });
            var before = machine.All;
            Same(ExitCode.OldDriver, Code(() => Install(machine, V1)), $"exit code beside {version}");
            Same((before, 0), (Settled(machine), machine.Changes), "computer");
        }
        // An older one that nobody uses changes nothing.
        var good = WithOthers(new(1, 3, 3, 0), out var used);
        good.DriverList.Add(new("oem4.inf", new(2, 8, 15, 0)) { Date = new(2025, 9, 1) });
        Install(good, V1);
        Same(used.Name, good.AdapterList.Single(adapter => adapter.Name == "PassTunnel").Driver, "driver of the adapter");
    }

    private static void MovedAdapter()
    {
        var machine = Installed();
        var ours = machine.DriverList.Single();
        var theirs = new Driver("oem20.inf", new(1, 3, 3, 0));
        machine.DriverList.Add(theirs);
        machine.HasOpenVpn = true;
        machine.AdapterList.Add(new(FakeMachine.SomeAdapter, "OpenVPN Data Channel Offload", true, true));
        foreach (var id in machine.AdapterList.Select(adapter => adapter.Id).ToList()) machine.UseDriver(id, theirs);
        var adapter = machine.AdapterList[0];
        Install(machine, V2);
        That(machine.AdapterList.Contains(adapter) && machine.DriverList.SequenceEqual([ours, theirs]), "the update changes adapters or drivers");
        new Setup(machine).Uninstall(forgets: false);
        Same(theirs, machine.DriverList.Single(), "driver");
        Same(FakeMachine.SomeAdapter, machine.AdapterList.Single().Id, "adapter");
    }

    private static void LostDriver()
    {
        // The other program's uninstaller takes its driver away from every adapter. Then ours is added.
        var machine = WithOthers(new(1, 3, 3, 0), out _);
        Install(machine, V1);
        var old = machine.Kept.Adapter!.Value;
        machine.DriverList.Clear();
        machine.HasOpenVpn = false;
        machine.AdapterList.RemoveAll(adapter => adapter.Id == FakeMachine.SomeAdapter);
        var all = machine.AdapterList.Select(adapter => adapter.Id).ToList();
        foreach (var id in all) machine.UseDriver(id, null);
        Install(machine, V1);
        That(machine.AdapterList.Count == 4 && !machine.AdapterList.Any(adapter => all.Contains(adapter.Id)), "not all are new");
        var adapter = machine.AdapterList[0];
        That(adapter.Id != old && adapter.Id == machine.Kept.Adapter, "no new adapter");
        Same((machine.DriverList.Single().Name, FakeMachine.Shipped), (adapter.Driver, machine.Kept.Drivers.Single().Version), "driver");
        new Setup(machine).Uninstall(forgets: false);
        Same(new FakeMachine().All, machine.All, "computer");
    }

    private static void OwnOlderDriver()
    {
        foreach (var fails in new[] { false, true })
        {
            var machine = new FakeMachine { ShippedDriver = new(2, 8, 12, 0) };
            Install(machine, V1);
            machine.ShippedDriver = FakeMachine.Shipped;
            if (fails) machine.Broken = V2;
            Same(fails ? ExitCode.Undone : ExitCode.Ok, Code(() => Install(machine, V2)), "exit code");
            Same((2, 2), (machine.DriverList.Count, machine.Kept.Drivers.Count), "drivers there and in the record");
            Same((fails ? V1 : V2, ServiceState.Running), (machine.Kept.Version, machine.State), "version and service");
            new Setup(machine).Uninstall(forgets: false);
            Same(0, machine.DriverList.Count, "drivers after the uninstall");
        }
    }

    private static void ReusedNumber()
    {
        var machine = Installed();
        // Ours was removed by hand, and another program's got its number.
        var other = new Driver(machine.DriverList.Single().Name, new(2, 8, 10, 0));
        machine.DriverList[0] = other;
        new Setup(machine).Uninstall(forgets: false);
        Same(other, machine.DriverList.Single(), "driver");
    }

    private static void OthersAdapter()
    {
        var machine = new FakeMachine();
        machine.AdapterList.Add(new(FakeMachine.SomeAdapter, "passtunnel", true, false));
        var before = machine.All;
        Same(ExitCode.OtherAdapter, Code(() => Install(machine, V1)), "exit code");
        Same(before, Settled(machine), "computer");
    }

    private static void AdapterGone()
    {
        var machine = Installed();
        var old = machine.AdapterList.ToArray();
        machine.AdapterList[0] = old[0] with { IsThere = false };
        machine.AdapterList[2] = old[2] with { IsThere = false };
        Install(machine, V2);
        That(machine.AdapterList.Count == 4 && machine.AdapterList.All(adapter => adapter.IsThere) && machine.AdapterList.Count(old.Contains) == 2, "no new adapters");
        That(machine.AdapterList.Single(adapter => adapter.Name == "PassTunnel").Id == machine.Kept.Adapter && machine.Kept.MoreAdapters.Count == 3, "the record");
    }

    private static FakeMachine WithOneAdapter()
    {
        var machine = Installed();
        machine.HaveOneAdapter();
        return machine;
    }

    private static void MoreAdapters()
    {
        var machine = WithOneAdapter();
        var first = machine.AdapterList.Single();
        Install(machine, V2);
        That(machine.AdapterList.Count == 4 && machine.AdapterList[0] == first && machine.Kept.MoreAdapters.Count == 3, "adapters after the update");
        new Setup(machine).Uninstall(forgets: false);
        Same(new FakeMachine().All, machine.All, "computer after the uninstall");

        machine = WithOneAdapter();
        var before = machine.All;
        machine.Broken = V2;
        Same(ExitCode.Undone, Code(() => Install(machine, V2)), "exit code");
        Same(before, Settled(machine), "computer after going back");
        // What is left of an installation that was finished then says nothing.
        foreach (var name in new[] { "NewAdapters", "AddsAdapter" }) That(RecordValues.Read(value => value == name ? new[] { $"{FakeMachine.SomeAdapter:B}" } : null) is { NewAdapters: [], AddsAdapter: null }, name);
    }

    private static void StuckAdapter()
    {
        var machine = Installed();
        var broken = machine.AdapterList.Single(adapter => adapter.Name == "PassTunnel 3");
        machine.AdapterList[machine.AdapterList.IndexOf(broken)] = broken with { IsThere = false, Driver = null };
        machine.StuckAdapters.Add(broken.Name);
        Same(ExitCode.Ok, Install(machine, V2), "exit code");
        That(machine.Kept is { IsUnfinished: false } kept && kept.Version == V2 && kept.Owns(broken.Id) && kept.MoreAdapters.Count == 3, "it stays in the record, so that it can go later");
        That(machine.Said.Any(line => line.Contains("PassTunnel 3 that does not work")), "what is said");
        machine.StuckAdapters.Clear();
        Same(ExitCode.Ok, Install(machine, V2), "the next time");
        That(!machine.AdapterList.Any(adapter => adapter.Id == broken.Id) && machine.AdapterList.Count == 4 && machine.Kept.MoreAdapters.Count == 3, "then it is made anew");

        // It cannot be made and leaves something behind.
        machine = WithOneAdapter();
        (machine.HalfMade, _) = ("PassTunnel 2", machine.StuckAdapters.Add("PassTunnel 2"));
        Same(ExitCode.Ok, Install(machine, V2), "exit code of the other");
        That(machine.AdapterList.Count == 2 && machine.Kept.Owns(machine.AdapterList[1].Id) && !machine.Kept.IsUnfinished, "the rest of it is in the record");
        machine.StuckAdapters.Clear();
        new Setup(machine).Uninstall(forgets: false);
        Same(new FakeMachine().All, machine.All, "computer after the uninstall");
    }

    private static void BusyDevices()
    {
        // One no at the first adapter of each: to be removed, to be added, and to be made anew by an update.
        var machine = Installed();
        machine.BusyTimes = 1;
        new Setup(machine).Uninstall(forgets: false);
        Same(new FakeMachine().All, machine.All, "computer after the uninstall");
        machine = new() { BusyTimes = 1 };
        Same((ExitCode.Ok, 4), (Install(machine, V1, new("alice", "S-1-5-21-1")), machine.AdapterList.Count), "a new installation");
        machine = Installed();
        machine.AdapterList[0] = machine.AdapterList[0] with { IsThere = false, Driver = null };
        machine.BusyTimes = 1;
        Same((ExitCode.Ok, 4), (Install(machine, V2), machine.AdapterList.Count(adapter => adapter.IsThere)), "an update");

        // It always says no: then the uninstaller says so, and is still there for the next time.
        machine = Installed();
        machine.BusyTimes = int.MaxValue;
        Same(ExitCode.Failed, Code(() => new Setup(machine).Uninstall(forgets: false)), "a no for ever");
        That(machine.Exists(Place.Installed) && machine.AdapterList.Count == 4 && int.MaxValue - machine.BusyTimes is > 4 and < 60, $"{int.MaxValue - machine.BusyTimes} tries");
        machine.BusyTimes = 0;
        new Setup(machine).Uninstall(forgets: false);
        Same(new FakeMachine().All, machine.All, "computer after the next uninstall");

        // What the tool says is not all: it can be gone, and what is left of a half one goes before the next try.
        var (tries, waited) = (0, 0);
        void Pause(Exception problem) => waited++;
        TimeSpan Clock() => TimeSpan.FromSeconds(waited);
        WindowsMachine.Removed(() => { tries++; throw new InvalidOperationException("no"); }, () => false, Clock, Pause);
        Same((1, 0), (tries, waited), "one that is gone");
        var isHalf = false;
        var made = WindowsMachine.Added(() =>
        {
            That(!isHalf, "the name is taken");
            isHalf = true;
            return ++tries < 4 ? throw new InvalidOperationException("no") : FakeMachine.SomeAdapter;
        }, () => isHalf = false, Clock, Pause);
        Same((FakeMachine.SomeAdapter, 2), (made, waited), "one that is made at the third try");
        // Each try takes longer than all the patience.
        (tries, waited) = (0, 0);
        Same(FakeMachine.SomeAdapter, WindowsMachine.Added(() => { waited += 15; return ++tries < 3 ? throw new InvalidOperationException("no") : FakeMachine.SomeAdapter; }, () => { }, Clock, Pause), "a slow one");
        (tries, waited) = (0, 0);
        WindowsMachine.Removed(() => { waited += 15; if (++tries < 3) throw new InvalidOperationException("no"); }, () => true, Clock, Pause);
        Same(3, tries, "tries to remove a slow one");
        (tries, waited) = (0, 2);
        // One that hangs has had three minutes already.
        try
        {
            WindowsMachine.Removed(() => throw new TimeoutException(), () => true, Clock, Pause);
            throw new CheckFailed("it is not said that it hangs");
        }
        catch (TimeoutException) { Same(2, waited, "waits for one that hangs"); }
    }

    private static void FewerAdapters()
    {
        // The name of one belongs to somebody else.
        var machine = new FakeMachine();
        machine.AdapterList.Add(new(FakeMachine.SomeAdapter, "passtunnel 3", true, false));
        var before = machine.All;
        Same(ExitCode.Ok, Install(machine, V1), "exit code");
        That(machine.Kept.MoreAdapters.Count == 2 && !machine.Kept.Owns(FakeMachine.SomeAdapter) && machine.AdapterList.Count == 4 && machine.Said.Any(line => line.Contains("PassTunnel 3")), "beside an adapter of somebody else");
        new Setup(machine).Uninstall(forgets: false);
        Same(before, machine.All, "computer");

        // Another program has brought a newer driver, and others still use ours. A new adapter would change the file under them.
        machine = WithOneAdapter();
        machine.DriverList.Add(new("oem20.inf", new(3, 0, 1, 0)) { Date = new(2027, 1, 1) });
        Same(ExitCode.Ok, Install(machine, V2), "exit code");
        That(machine.AdapterList.Count == 1 && machine.Said.Any(line => line.StartsWith("No more network adapters")), "beside another driver");
    }

    private static void Uninstalled()
    {
        var before = new FakeMachine().All;
        var machine = Installed();
        machine.HasNameRule = machine.HasUpdateFolder = true;
        new Setup(machine).Uninstall(forgets: false);
        Same(before, machine.All, "computer");
    }

    private static void Forgotten()
    {
        var machine = Installed();
        new Setup(machine).Uninstall(forgets: true);
        That(!machine.HasProfiles && machine.Folders.Count == 0, "something is left");
    }

    private static void DriverStays()
    {
        foreach (var isInstalled in new[] { true, false })
        {
            var machine = Installed();
            if (isInstalled) machine.HasOpenVpn = true;
            else machine.AdapterList.Add(new(FakeMachine.SomeAdapter, "OpenVPN Data Channel Offload", true, true));
            new Setup(machine).Uninstall(forgets: false);
            That(machine is { HasDriverRest: true, DriverList.Count: 1 }, "the driver is gone");
            Same(isInstalled ? 0 : 1, machine.AdapterList.Count, "adapters");
        }
    }

    private static void GroupStays()
    {
        var machine = new FakeMachine { Members = ["admin"] };
        Install(machine, V1);
        That(!machine.Kept.MadeGroup, "it is in the record as ours");
        new Setup(machine).Uninstall(forgets: false);
        That(machine.Members?.Contains("admin") == true, "it is gone");
    }

    private static void UninstallAnywhere()
    {
        var good = Installed();
        var first = good.Changes;
        new Setup(good).Uninstall(forgets: true);
        for (var at = first + 1; at <= good.Changes; at++)
        {
            var machine = Installed();
            machine.FailsAt = at;
            var code = Code(() => new Setup(machine).Uninstall(forgets: true));
            That(machine.Said.Any(line => line.StartsWith("Could not")), $"a failure at change {at - first} is not said");
            // Only what does no harm may be left without a second try.
            if (code == ExitCode.Ok)
            {
                That(machine.HasDriverRest || machine.Exists(Place.Old) || machine.All == good.All, $"a failure at change {at - first} is called a success");
                continue;
            }
            That(machine.Exists(Place.Installed), $"the uninstaller is gone after a failure at change {at - first}");
            new Setup(machine).Uninstall(forgets: true);
            Same(good.All, machine.All, $"computer after a failure at change {at - first} and another uninstall");
        }
    }
}
