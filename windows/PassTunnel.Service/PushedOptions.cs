using System.Text.RegularExpressions;

namespace PassTunnel.Service;

/// One `pull-filter` of the profile.
internal sealed record PullFilter(string Action, string Text);

/// The first filter that matches the start of a pushed option decides, as in OpenVPN.
internal static class PullFilters
{
    public const int MaxFilters = 50, MaxLength = 100;

    /// The profile's filters and then the service's, which accept `accepted` and drop everything else. The profile cannot accept
    /// more than the service does: its `accept` becomes the part of `accepted` that it covers, and drops the rest.
    public static List<PullFilter> Merge(IEnumerable<PullFilter> profile, string[] accepted)
    {
        var merged = new List<PullFilter>();
        var seen = new HashSet<string>();
        foreach (var filter in profile)
        {
            if (!seen.Add(filter.Text)) continue;
            if (filter.Action != "accept") merged.Add(filter);
            else
            {
                if (accepted.Any(prefix => filter.Text.StartsWith(prefix, StringComparison.Ordinal))) merged.Add(filter);
                else
                    merged.AddRange(accepted.Where(prefix => prefix.StartsWith(filter.Text, StringComparison.Ordinal))
                        .Select(prefix => new PullFilter("accept", prefix)));
                merged.Add(new PullFilter("ignore", filter.Text));
            }
            // Everything matches it, so nothing comes after it.
            if (filter.Text == "") return merged;
        }
        merged.AddRange(accepted.Select(prefix => new PullFilter("accept", prefix)));
        merged.Add(new PullFilter("ignore", ""));
        return merged;
    }

    /// Whether the profile lets an option through. On the Mac it would have an effect then.
    public static bool LetThrough(IEnumerable<PullFilter> profile, string option) =>
        profile.FirstOrDefault(filter => option.StartsWith(filter.Text, StringComparison.Ordinal))?.Action is null or "accept";
}

/// What only OpenVPN's log tells. On Windows OpenVPN puts the DNS settings in no `up` environment (options.c, `setenv_foreign_option`),
/// so the service lets its pull filter drop them, and OpenVPN logs each on a line of its own (level 3).
///
/// These words are not promised to anybody. So the server's message, which OpenVPN logs as well, is read next to them: what it has and the
/// other lines do not have ends the session, where a change of OpenVPN's words would otherwise mean that the server has no DNS.
///
/// Called on the thread that reads the log. OpenVPN writes a line out before it goes on, so once "Initialization Sequence Completed" is
/// here, everything before it is, too.
internal sealed partial class PushedOptions
{
    /// Far more than the limits of `DnsPolicy` let through.
    internal const int MaxOptions = 100;

    private const string Time = @"\A\d{4}-\d\d-\d\d \d\d:\d\d:\d\d ";

    /// From the start of the line to its end: the server chooses the text in between, and of other lines too.
    [GeneratedRegex(Time + @"Pushed option removed by filter: '(.*)'\z")]
    private static partial Regex RemovedPattern();

    [GeneratedRegex(Time + @"PUSH: Received control message: 'PUSH_REPLY,(.*)'\z")]
    private static partial Regex ReplyPattern();

    [GeneratedRegex(Time + @"Initialization Sequence Completed\z")]
    private static partial Regex CompletedPattern();

    /// One route that OpenVPN cannot read makes it report none of them (route.c, `init_route_list`), and it goes on.
    [GeneratedRegex(Time + @"OpenVPN ROUTE: failed to parse/resolve ")]
    private static partial Regex RoutesFailedPattern();

    /// A server answers: what an earlier one of the profile sent counts no more.
    [GeneratedRegex(Time + @"\[[^\]]*\] Peer Connection Initiated with ")]
    private static partial Regex NewServerPattern();

    private readonly object gate = new();
    private readonly List<string> options = [], announced = [];
    private bool isCompleted, haveRoutesFailed, areTooMany, hasReply;

    public bool IsCompleted { get { lock (gate) return isCompleted; } }
    public bool HaveRoutesFailed { get { lock (gate) return haveRoutesFailed; } }

    public void Observe(string line)
    {
        lock (gate)
        {
            if (isCompleted) return;
            if (RemovedPattern().Match(line) is { Success: true } removed)
            {
                var option = removed.Groups[1].Value;
                if (!IsWanted(option)) return;
                if (options.Count == MaxOptions) areTooMany = true;
                else options.Add(option);
            }
            else if (ReplyPattern().Match(line) is { Success: true } reply)
            {
                hasReply = true;
                // As OpenVPN splits it (options_parse.c, `apply_push_options`).
                foreach (var option in reply.Groups[1].Value.Split(',').Select(option => option.TrimStart(' ')).Where(IsWanted))
                    if (announced.Count == MaxOptions) areTooMany = true;
                    else announced.Add(option);
            }
            else if (CompletedPattern().IsMatch(line)) isCompleted = true;
            else if (RoutesFailedPattern().IsMatch(line)) haveRoutesFailed = true;
            else if (NewServerPattern().IsMatch(line))
            {
                options.Clear();
                announced.Clear();
                haveRoutesFailed = areTooMany = hasReply = false;
            }
        }
    }

    /// The options that mean something to the service, in the server's order. `doesPull`: the profile has the server send some.
    public string[] Take(bool doesPull)
    {
        lock (gate)
        {
            if (areTooMany) throw new PassTunnel.ServiceClient.RefusedException("dns_not_allowed", "the server sent too many options");
            if (doesPull && !hasReply || announced.Except(options).Any())
                throw new PassTunnel.ServiceClient.RefusedException("openvpn_not_supported", "its log does not show what the server sent");
            return [.. options];
        }
    }

    private static bool IsWanted(string option) =>
        option.StartsWith("dns ") || option.StartsWith("dhcp-option ") || option.StartsWith("route-ipv6 ") || option.StartsWith("ifconfig-ipv6 ");
}
