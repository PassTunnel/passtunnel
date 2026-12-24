using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One setting of Windows that a session makes, with all it takes to undo it later.
[JsonDerivedType(typeof(AddressChange), "address")]
[JsonDerivedType(typeof(RouteChange), "route")]
[JsonDerivedType(typeof(AdapterDnsChange), "adapter-dns")]
[JsonDerivedType(typeof(NameRuleChange), "name-rule")]
internal abstract record Change;

internal sealed record AddressChange(ulong Adapter, string Address, int PrefixLength) : Change;

internal sealed record RouteChange(ulong Adapter, string Prefix, string NextHop) : Change
{
    public static RouteChange From(Route route) => new(route.Adapter, route.Prefix.ToString(), route.NextHop.ToString());
    public Route ToRoute() => new(Adapter, IPNetwork.Parse(Prefix), IPAddress.Parse(NextHop));
}

/// DNS servers and search domains of the service's own adapter.
internal sealed record AdapterDnsChange(Guid Adapter, string Servers, string Search) : Change;

/// A rule of the Name Resolution Policy Table: these names are asked at these servers.
internal sealed record NameRuleChange(string Key, string[] Names, string Servers) : Change;

/// The settings of Windows, so that the checks can use something else.
internal interface INetwork
{
    /// False when the same setting is there already and somebody else's. Then nothing was changed.
    bool Apply(Change change);

    /// A setting that is gone already is fine.
    void Undo(Change change);
}

/// Which settings the service has made. Each is on disk before it is made, so whatever happens in between, there is at most a setting
/// too many to undo. One JSON object per line: a line that was cut off belongs to a setting that was not made yet.
internal sealed class Journal(string path, INetwork network)
{
    private sealed record Line(int Number, Change? Change = null);

    private int written;

    /// Changes in the file that were not made, so that this does not depend on the disk alone, which can be full.
    private readonly HashSet<int> notMade = [];

    public bool IsEmpty => !File.Exists(path);

    /// Several at once cost only one wait for the disk.
    public void Make(params IReadOnlyList<Change> changes)
    {
        var first = written;
        written += changes.Count;
        notMade.UnionWith(Enumerable.Range(first, changes.Count));
        Append([.. changes.Select((change, i) => new Line(first + i, change))]);
        for (var i = 0; i < changes.Count; i++)
        {
            // An error does not say whether anything was changed.
            notMade.Remove(first + i);
            if (network.Apply(changes[i])) continue;
            // Not the service's to undo. The rest of `changes` was not made either.
            notMade.Add(first + i);
            try { Append([.. Enumerable.Range(first + i, changes.Count - i).Select(number => new Line(number))]); }
            catch (IOException e) { Log.Write($"the journal cannot be written: {e.Message}"); }
            throw new RefusedException("route_conflict", $"{Describe(changes[i])} is there already");
        }
    }

    /// The last first. Everything is tried, and while something cannot be undone, the journal stays.
    public void Undo()
    {
        if (IsEmpty) return;
        var changes = Read();
        string? problem = null;
        var undone = new List<Line>();
        foreach (var (number, change) in changes.Where(change => !notMade.Contains(change.Key)).Reverse())
        {
            try
            {
                network.Undo(change);
                undone.Add(new Line(number));
                Log.Write($"undone: {Describe(change)}");
            }
            catch (Exception e)
            {
                var error = e is System.ComponentModel.Win32Exception windows ? $"error {windows.NativeErrorCode}" : e.GetType().Name;
                Log.Write($"cannot undo {Describe(change)}: {error}");
                problem ??= error;
            }
        }
        if (problem != null)
        {
            // Not a second time: another session can have the same route by then.
            Forget(undone);
            throw new RefusedException("cleanup_failed", problem);
        }
        File.Delete(path);
        written = 0;
        notMade.Clear();
    }

    /// One of them, before the others.
    public void Undo(Change change)
    {
        var number = Read().Last(line => line.Value == change && !notMade.Contains(line.Key)).Key;
        network.Undo(change);
        Forget([new Line(number)]);
    }

    private void Forget(IReadOnlyCollection<Line> undone)
    {
        notMade.UnionWith(undone.Select(line => line.Number));
        try { Append([.. undone]); }
        catch (IOException e) { Log.Write($"the journal cannot be written: {e.Message}"); }
    }

    /// The keys of the name rules that are still to be undone.
    public string[] NameRules() => IsEmpty ? [] : [.. Read().Values.OfType<NameRuleChange>().Select(rule => rule.Key)];

    private static string Describe(Change change) => change is NameRuleChange rule ? $"name rule {rule.Key}" : change.ToString();

    private SortedDictionary<int, Change> Read()
    {
        var changes = new SortedDictionary<int, Change>();
        foreach (var text in File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            Line? line = null;
            try { line = JsonSerializer.Deserialize<Line>(text); }
            catch (Exception e) when (e is JsonException or NotSupportedException) { Log.Write("the journal has a line that was cut off"); }
            if (line == null) continue;
            if (line.Change != null) changes[line.Number] = line.Change;
            else changes.Remove(line.Number);
        }
        return changes;
    }

    private void Append(Line[] lines)
    {
        using var stream = new FileStream(path, FileMode.Append);
        // A line break first, so that a line that was cut off does not spoil the next.
        stream.Write(Encoding.UTF8.GetBytes("\n" + string.Concat(lines.Select(line => JsonSerializer.Serialize(line) + "\n"))));
        stream.Flush(flushToDisk: true);
    }
}
