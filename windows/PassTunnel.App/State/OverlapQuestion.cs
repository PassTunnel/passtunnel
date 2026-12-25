namespace PassTunnel.App.State;

/// What a profile that is to be connected and another connection would both take.
/// <param name="Routes">Networks of both, as `Domains`: the narrower one where one is in the other.</param>
/// <param name="EveryName">Both have DNS servers for every name.</param>
/// <param name="TakesAllTraffic">This profile does, and meets something of the other. `OtherTakesAllTraffic` the other way round.</param>
/// <param name="TrafficConflict">One carries all traffic, and the other does too, or takes a large part of the internet. Or this profile does, and the other has routes past its tunnel.</param>
/// <param name="AddressNetwork">One has its address in it, and the other uses it too. Or null.</param>
/// <param name="Held">The one connection of the other profile that is there now, as `IAppActions.HeldBy`.</param>
/// <param name="IsOnlyOne">Both are Cisco AnyConnect, and this version has one of those at a time.</param>
public sealed record Overlap(
    ProfileState Other, IReadOnlyList<string> Routes, IReadOnlyList<string> Domains, bool EveryName = false, bool TakesAllTraffic = false,
    bool OtherTakesAllTraffic = false, bool TrafficConflict = false, string? AddressNetwork = null, string? DnsServer = null, string? OtherDnsServer = null, string? Held = null,
    bool IsOnlyOne = false)
{
    /// Otherwise the service refuses the second one.
    public bool CanBoth => !IsOnlyOne && !TrafficConflict && AddressNetwork == null;
    public bool IsEmpty => Routes.Count == 0 && Domains.Count == 0 && !EveryName && !TakesAllTraffic && !OtherTakesAllTraffic && CanBoth;
}

/// What the user has answered so far for one connect.
/// <param name="Instead">Connections that end for it. They stay until there is all that this one needs.</param>
/// <param name="Beside">Connections that overlap with it and stay. If one is replaced by another of its profile meanwhile, nobody has said anything
/// about that, as with <paramref name="Instead"/>.</param>
public sealed record Agreed(IReadOnlyList<(ProfileState Other, string? Held)> Instead, IReadOnlyList<(ProfileState Other, string? Held)> Beside)
{
    public static readonly Agreed Nothing = new([], []);

    public bool Covers(Overlap overlap) => Ends(overlap) || overlap.CanBoth && Beside.Contains((overlap.Other, overlap.Held));
    public bool Ends(Overlap overlap) => Instead.Contains((overlap.Other, overlap.Held));
}

/// One thing that both tunnels take: a network, a name, or all traffic.
public sealed record OverlapRow(string Label, bool IsCode, string Theirs, string Mine, string Spoken);

/// What is shared with one connection.
public sealed class OverlapTable
{
    /// So many, and then "and 3 more".
    private const int MaxRows = 6;

    public string Theirs { get; }
    public string Mine { get; }
    public bool HasCaption { get; }
    public IReadOnlyList<OverlapRow> Rows { get; }
    public string? More { get; }
    public bool HasMore => More != null;

    public OverlapTable(Overlap overlap, string mine, bool hasCaption)
    {
        (Theirs, Mine, HasCaption) = (overlap.Other.Name, mine, hasCaption);
        var rows = new List<OverlapRow>();
        void Add(string label, bool isCode, string? theirs, string? own) => rows.Add(new(
            label, isCode, theirs ?? "—", own ?? "—", string.Format(Texts.OverlapSpoken, label, $"{Theirs} {theirs ?? Texts.No}", $"{Mine} {own ?? Texts.No}")));
        if (overlap.TakesAllTraffic || overlap.OtherTakesAllTraffic)
            Add(Texts.AllTraffic, false, overlap.OtherTakesAllTraffic ? Texts.Yes : null, overlap.TakesAllTraffic ? Texts.Yes : null);
        foreach (var route in overlap.Routes) Add(route, true, Texts.Yes, Texts.Yes);
        if (overlap.EveryName) Add(Texts.OverlapEveryName, false, overlap.OtherDnsServer ?? Texts.Yes, overlap.DnsServer ?? Texts.Yes);
        foreach (var domain in overlap.Domains) Add(string.Format(Texts.OverlapName, domain), true, overlap.OtherDnsServer ?? Texts.Yes, overlap.DnsServer ?? Texts.Yes);
        Rows = [.. rows.Take(MaxRows)];
        if (rows.Count > MaxRows) More = string.Format(Texts.OverlapMore, rows.Count - MaxRows);
    }
}

/// Before a connection beside others that it overlaps with, as on the Mac. Without "Connect both" where the service would refuse the second one: then
/// it is about those alone, and the next question about the rest.
public sealed class OverlapQuestion : DialogState
{
    private readonly ProfileState profile;
    private readonly AppState app;
    private readonly Agreed agreed;
    private readonly IReadOnlyList<ProfileState> others;
    private readonly IReadOnlyList<Overlap> asked;

    /// <param name="overlaps">Those that the user has not answered yet.</param>
    public OverlapQuestion(ProfileState profile, IReadOnlyList<Overlap> overlaps, Agreed agreed, AppState app)
    {
        (this.profile, this.app, this.agreed) = (profile, app, agreed);
        CanBoth = overlaps.All(overlap => overlap.CanBoth);
        asked = CanBoth ? overlaps : [.. overlaps.Where(overlap => !overlap.CanBoth)];
        others = [.. asked.Select(overlap => overlap.Other)];
        Tables = CanBoth ? [.. asked.Select(overlap => new OverlapTable(overlap, profile.Name, asked.Count > 1))] : [];
        var names = Names.Join(others);
        Title = string.Format(CanBoth ? Texts.OverlapTitle : Texts.SwitchQuestion, profile.Name, names);
        Text = CanBoth ? string.Format(others.Count == 1 ? Texts.OverlapText : Texts.OverlapTextMany, names, profile.Name)
            : string.Join("\n\n", asked.Select(overlap => overlap.IsOnlyOne ? string.Format(Texts.OverlapOnlyOne, profile.Name, overlap.Other.Name) : overlap.AddressNetwork is { } network
                ? string.Format(Texts.OverlapAddress, profile.Name, overlap.Other.Name, network) : string.Format(Texts.OverlapAllTraffic, profile.Name, overlap.Other.Name)));
        Hint = string.Format(Texts.SwitchHint, profile.Name, names);
    }

    public override string Title { get; }
    public string Text { get; }
    public string Hint { get; }
    public IReadOnlyList<OverlapTable> Tables { get; }
    public override bool IsWide => Tables.Count > 0;
    public bool CanBoth { get; }
    public string SwitchText => string.Format(Texts.SwitchTo, profile.Name);
    public string BothText => others.Count == 1 ? Texts.ConnectBoth : Texts.ConnectAll;

    private IEnumerable<(ProfileState, string?)> Asked => asked.Select(overlap => (overlap.Other, overlap.Held));
    public Command Switch => new(() => Answer(agreed with { Instead = [.. agreed.Instead, .. Asked] }));
    public Command Both => new(() => { if (CanBoth) Answer(agreed with { Beside = [.. agreed.Beside, .. Asked] }); });
    public override Command Close => new(() => app.Dialog = null);

    private void Answer(Agreed next)
    {
        app.Dialog = null;
        app.Connect(profile, next);
    }
}

public static class Names
{
    /// "Work", "Work and Lab", "Work, Lab and Home".
    public static string Join(IReadOnlyList<string> names) =>
        names.Count < 2 ? string.Concat(names) : string.Format(Texts.ListLast, string.Join(Texts.ListSeparator, names.SkipLast(1)), names[^1]);

    public static string Join(IEnumerable<ProfileState> profiles) => Join([.. profiles.Select(profile => profile.Name)]);
}
