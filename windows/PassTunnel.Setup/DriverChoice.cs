namespace PassTunnel.Setup;

internal enum DriverPlan
{
    /// Nothing is added: what is there serves us too.
    Keep,
    Add,

    /// All that is there is ours and older.
    Update
}

/// The only place that decides which driver the adapter gets. Windows has one `ovpn-dco.sys` for all programs, so with somebody else's driver nothing is
/// added or replaced: PassTunnel makes its adapter on that one, or stops.
internal static class DriverChoice
{
    /// Read in the source: every user can crash Windows with 1.3.0 and older, and with 2.0 to 2.5.8 (CVE-2025-50054). 2.8.0 and 2.8.1 write past
    /// a buffer with the keys that OpenVPN 2.7 uses from 2.8 on. Who may open the adapter is no question here: the service sees to that.
    public static bool IsUsable(Version version) =>
        version >= new Version(1, 3, 1) && version < new Version(2, 0) || version >= new Version(2, 5, 9) && version < new Version(2, 8, 0) || version >= new Version(2, 8, 2);

    /// The one a new adapter would get. Windows compares the date first, then the version.
    public static Driver? Best(IEnumerable<Driver> drivers) => drivers.OrderBy(driver => driver.Date).ThenBy(driver => driver.Version).LastOrDefault();

    /// Ours if it is there and has a driver. Another program may have taken that away with its own.
    public static Adapter? Working(IMachine machine, Record record) =>
        machine.Adapters.FirstOrDefault(adapter => adapter.Id == record.Adapter && adapter.IsThere && machine.Drivers.Any(driver => driver.Name == adapter.Driver));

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
        if (Working(machine, record) == null && used.Find(driver => driver.Version != best.Version) is { } other)
            throw new SetupFailed(ExitCode.OldDriver, $"Another program on this computer uses the OpenVPN driver ovpn-dco {other.Version}, and Windows would give a new network adapter version {best.Version}. " +
                "PassTunnel cannot be installed beside it yet without changing that program's driver. Nothing was changed.");
        if ((used.Count == 0 ? [best] : used).Find(driver => !IsUsable(driver.Version)) is { } bad)
            throw new SetupFailed(ExitCode.OldDriver, $"Another program on this computer has brought the OpenVPN driver ovpn-dco {bad.Version}, which PassTunnel cannot use yet. Nothing was changed.");
        return DriverPlan.Keep;
    }

    /// Whether others need the packages that we have added.
    public static bool IsNeeded(IMachine machine, Record record, IReadOnlyList<Driver> ours)
    {
        var others = machine.Adapters.Where(adapter => adapter is { IsOpenVpn: true, IsThere: true } && adapter.Id != record.Adapter).ToList();
        // Another version of somebody else serves them, unless one of them has got ours. Left behind, ours would go to the next adapter they make.
        return machine.Drivers.Any(driver => ours.All(own => own.Version != driver.Version)) ? others.Any(adapter => adapter.Driver == null || ours.Any(driver => driver.Name == adapter.Driver)) : machine.HasOpenVpn || others.Count > 0;
    }
}
