using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// The record as values of a registry key. They are written one by one, and the power can go off after each.
internal static class RecordValues
{
    /// There while an installation is not finished. It has the version before, or no text when there was none. So the new one's number means nothing
    /// until this value is gone, and that is a single step.
    private const string Unfinished = "Unfinished";

    /// <param name="get">Null for a value that is not there.</param>
    public static Record Read(Func<string, object?> get)
    {
        var unfinished = get(Unfinished);
        return new()
        {
            Version = ReleaseVersion.Parse((unfinished as string ?? get("Version") as string) ?? ""),
            IsUnfinished = unfinished != null,
            Adapter = Guid.TryParse(get("Adapter") as string, out var adapter) ? adapter : null,
            Drivers = ReadDrivers("Drivers"),
            AddsDriver = Version.TryParse(get("AddsDriver") as string, out var adds) ? adds : null,
            DriversBefore = ReadDrivers("DriversBefore"),
            AddedPath = get("AddedPath") is 1,
            PathWasMissing = get("PathWasMissing") is 1,
            MadeGroup = get("MadeGroup") is not null and not 0
        };

        IReadOnlyList<Driver> ReadDrivers(string name) => [.. (get(name) as string[] ?? []).Select(ReadDriver).OfType<Driver>()];
    }

    /// <param name="put">Null: the value goes.</param>
    /// <param name="flush">What was put is on the disk afterwards.</param>
    public static void Write(Record record, Action<string, object?> put, Action flush)
    {
        // Before the others when it is set, and after them when it is not.
        if (record.IsUnfinished) put(Unfinished, record.Version?.ToString() ?? "");
        put("Version", record.Version?.ToString());
        put("Adapter", record.Adapter?.ToString("B"));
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

        static string[]? Text(IReadOnlyList<Driver> drivers) => drivers.Count == 0 ? null : [.. drivers.Select(driver => $"{driver.Name} {driver.Version}")];
    }

    private static Driver? ReadDriver(string text) =>
        text.Split(' ') is [var name, var number] && Version.TryParse(number, out var version) ? new(name, version) : null;
}
