using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// The record as values of a registry key. They are written one by one, and the power can go off after each.
internal static class RecordValues
{
    /// There while an installation is not finished. So the new one's number means nothing until this value is gone, and that is a single step.
    private const string Unfinished = InstalledVersion.Unfinished;

    /// <param name="get">Null for a value that is not there.</param>
    public static Record Read(Func<string, object?> get)
    {
        var installed = InstalledVersion.Read(get);
        return new()
        {
            Version = installed.Version,
            IsUnfinished = installed.IsUnfinished,
            Adapter = Guid.TryParse(get("Adapter") as string, out var adapter) ? adapter : null,
            MoreAdapters = ReadAdapters("MoreAdapters"),
            TapAdapter = Guid.TryParse(get(AdapterDevice.TapRecord) as string, out var tap) ? tap : null,
            TapProblem = get(AdapterDevice.TapProblem) as string,
            // The rest of one that was finished says nothing.
            NewAdapters = installed.IsUnfinished ? ReadAdapters("NewAdapters") : [],
            AddsAdapter = installed.IsUnfinished ? get("AddsAdapter") as string : null,
            Drivers = ReadDrivers("Drivers"),
            AddsDriver = Version.TryParse(get("AddsDriver") as string, out var adds) ? adds : null,
            DriversBefore = ReadDrivers("DriversBefore"),
            AddedPath = get("AddedPath") is 1,
            PathWasMissing = get("PathWasMissing") is 1,
            MadeGroup = get("MadeGroup") is not null and not 0
        };

        IReadOnlyList<Guid> ReadAdapters(string name) => [.. (get(name) as string[] ?? []).Select(text => Guid.TryParse(text, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];
        IReadOnlyList<Driver> ReadDrivers(string name) => [.. (get(name) as string[] ?? []).Select(ReadDriver).OfType<Driver>()];
    }

    /// <param name="put">Null: the value goes.</param>
    /// <param name="flush">What was put is on the disk afterwards.</param>
    public static void Write(Record record, Action<string, object?> put, Action flush)
    {
        // These say nothing without the next one, so what is left of the last time goes first. And one that is among the others and not here would stay when the
        // version before comes back.
        if (record.IsUnfinished) put("NewAdapters", Ids(record.NewAdapters));
        flush();
        // Before the others when it is set, and after them when it is not.
        if (record.IsUnfinished) put(Unfinished, record.Version?.ToString() ?? "");
        put("Version", record.Version?.ToString());
        put("Adapter", record.Adapter?.ToString("B"));
        put("MoreAdapters", Ids(record.MoreAdapters));
        put(AdapterDevice.TapRecord, record.TapAdapter?.ToString("B"));
        put(AdapterDevice.TapProblem, record.TapProblem);
        flush();
        put("AddsAdapter", record.AddsAdapter);
        put("Drivers", Text(record.Drivers));
        // The second is useless without the first, not the other way round.
        put("DriversBefore", Text(record.DriversBefore));
        flush();
        put("AddsDriver", record.AddsDriver?.ToString());
        put("PathWasMissing", record.PathWasMissing ? 1 : null);
        put("AddedPath", record.AddedPath ? 1 : null);
        put("MadeGroup", record.MadeGroup ? 1 : null);
        flush();
        if (!record.IsUnfinished) put(Unfinished, null);
        flush();

        static string[]? Ids(IReadOnlyList<Guid> adapters) => adapters.Count == 0 ? null : [.. adapters.Select(id => id.ToString("B"))];
        static string[]? Text(IReadOnlyList<Driver> drivers) => drivers.Count == 0 ? null : [.. drivers.Select(driver => $"{driver.Name} {driver.Version}")];
    }

    private static Driver? ReadDriver(string text) =>
        text.Split(' ') is [var name, var number] && Version.TryParse(number, out var version) ? new(name, version) : null;
}
