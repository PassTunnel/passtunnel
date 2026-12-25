using PassTunnel.Shared;

namespace PassTunnel.Setup;

internal enum DriverPlan
{
    /// Nothing is added: what is there serves us too.
    Keep,
    Add,

    /// All that is there is ours and older.
    Update
}

/// The only place that decides which driver the adapters get. Windows has one `ovpn-dco.sys` for all programs, so with somebody else's driver nothing is
/// added or replaced: PassTunnel makes its adapter on that one, or stops.
/// Which versions are good enough is in `AdapterDevice`, because the service asks that before every session too.
internal static class DriverChoice
{
    /// The one a new adapter would get. Windows compares the date first, then the version.
    public static Driver? Best(IEnumerable<Driver> drivers) => drivers.OrderBy(driver => driver.Date).ThenBy(driver => driver.Version).LastOrDefault();

    /// Ours if it is there and has a driver. Another program may have taken that away with its own.
    public static Adapter? Working(IMachine machine, Record record) =>
        machine.Adapters.FirstOrDefault(adapter => adapter.Id == record.Adapter && adapter.IsThere && machine.Drivers.Any(driver => driver.Name == adapter.Driver));

    /// The one for a connection beside the first. The names stay with their numbers, because the service looks for them.
    public static Adapter? Working(IMachine machine, Record record, string name) =>
        machine.Adapters.FirstOrDefault(adapter => record.MoreAdapters.Contains(adapter.Id) && IsNamed(adapter, name) && adapter.IsThere && machine.Drivers.Any(driver => driver.Name == adapter.Driver));

    public static bool IsNamed(Adapter adapter, string name) => adapter.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    /// The one for AnyConnect.
    public static Adapter? WorkingTap(IMachine machine, Record record) =>
        machine.Adapters.FirstOrDefault(adapter => adapter.Id == record.TapAdapter && adapter.IsThere && machine.TapDrivers.Any(driver => driver.Name == adapter.Driver));

    /// A driver that an adapter uses and a new adapter would replace by its own, or null.
    public static Driver? Replaced(IMachine machine) => Replaced(machine.Drivers, machine.Adapters.Where(adapter => adapter.IsOpenVpn));

    private static Driver? Replaced(IReadOnlyList<Driver> there, IEnumerable<Adapter> adapters)
    {
        var names = adapters.Where(adapter => adapter.IsThere).Select(adapter => adapter.Driver).ToHashSet();
        return there.FirstOrDefault(driver => names.Contains(driver.Name) && driver.Version != Best(there)!.Version);
    }

    /// Why a new adapter cannot be made with the tap-windows6 that is there, or null.
    public static string? RefusesTap(IMachine machine)
    {
        if (Replaced(machine.TapDrivers, machine.Adapters.Where(adapter => adapter.IsTap)) is { } other)
            return $"it would change the driver tap-windows6 {other.Version} of another program to {Best(machine.TapDrivers)!.Version}";
        return Best(machine.TapDrivers) is { } best && best.Version < OldestTap ? $"another program has brought the driver tap-windows6 {best.Version}, which is too old" : null;
    }

    /// The first tap-windows6. What is below has the same names and is made for Windows XP.
    private static readonly Version OldestTap = new(9, 21);

    /// <exception cref="SetupFailed">With what is there it does not work, or not without a change to others.</exception>
    public static DriverPlan Plan(IMachine machine, Record record)
    {
        var there = machine.Drivers;
        if (there.Count == 0) return DriverPlan.Add;
        if (there.All(record.Drivers.Contains)) return there.Max(driver => driver.Version)! >= machine.DriverOf(Place.New) ? DriverPlan.Keep : DriverPlan.Update;

        var best = Best(there)!;
        var names = machine.Adapters.Where(adapter => adapter is { IsOpenVpn: true, IsThere: true }).Select(adapter => adapter.Driver).ToHashSet();
        var used = there.Where(driver => names.Contains(driver.Name)).ToList();
        // A new adapter would bring its own file in the place of the one that is loaded, for the adapters of others too.
        if (Working(machine, record) == null && Replaced(machine) is { } other)
            throw new SetupFailed(ExitCode.OldDriver, $"Another program on this computer uses the OpenVPN driver ovpn-dco {other.Version}, and Windows would give a new network adapter version {best.Version}. " +
                "PassTunnel cannot be installed beside it yet without changing that program's driver. Nothing was changed.");
        if ((used.Count == 0 ? [best] : used).Find(driver => !AdapterDevice.IsUsable(driver.Version)) is { } bad)
            throw new SetupFailed(ExitCode.OldDriver, $"Another program on this computer has brought the OpenVPN driver ovpn-dco {bad.Version}, which PassTunnel cannot use yet. Nothing was changed.");
        return DriverPlan.Keep;
    }

    /// Whether others need the packages that we have added.
    /// <param name="ours">Of one driver.</param>
    public static bool IsNeeded(IMachine machine, Record record, IReadOnlyList<Driver> ours, bool isTap)
    {
        var others = machine.Adapters.Where(adapter => (isTap ? adapter.IsTap : adapter.IsOpenVpn) && adapter.IsThere && !record.Owns(adapter.Id)).ToList();
        // Another version of somebody else serves them, unless one of them has got ours. Left behind, ours would go to the next adapter they make.
        return (isTap ? machine.TapDrivers : machine.Drivers).Any(driver => ours.All(own => own.Version != driver.Version)) ? others.Any(adapter => adapter.Driver == null || ours.Any(driver => driver.Name == adapter.Driver)) : (isTap ? machine.HasOpenVpnTap : machine.HasOpenVpn) || others.Count > 0;
    }
}
