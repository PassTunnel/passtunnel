namespace PassTunnel.App.Commands;

/// `passtunnel help`. The order and the words are the Mac's, except where Windows differs.
internal static class Help
{
    private static readonly (string Name, string Synopsis, string Summary)[] all =
    [
        ("status", "passtunnel status [ID] [--json]", "Show the state of all profiles, or of one (exit code 3 when not connected)."),
        ("connect", "passtunnel connect [ID] [--force] [--wait] [--timeout S] [--no-app] [--json]",
            "Connect a profile. Asks for missing input on a terminal. --wait gives up after --timeout seconds (default 60)."),
        ("disconnect", "passtunnel disconnect [ID] | --all [--wait] [--timeout S] [--json]", "Disconnect a profile, or every profile with --all."),
        ("toggle", "passtunnel toggle [ID] [--no-app] [--json]", "Connect when disconnected, disconnect otherwise."),
        ("copy", "passtunnel copy ID username|password|code", "Copy an account’s user name or password, or any profile’s one-time code, without printing it."),
        ("code", "passtunnel code [ID] [-c|--copy] [--json]", "Print the current one-time code and the seconds left; -c copies it."),
        ("list", "passtunnel list [--json] [-q|--quiet]", "List profiles."),
        ("show", "passtunnel show ID [--json]", "Show the settings of a profile."),
        ("log", "passtunnel log ID [-f|--follow] [-n N] [--activity] [--json]",
            "Print what PassTunnel did for a profile: connecting, codes, sign-in, drops. -f keeps following it, -n prints only the last N lines."),
        ("update", "passtunnel update [--check] [-y|--yes] [--json]",
            "Look for a new version of PassTunnel and install it. --check only looks (exit code 8 when there is one)."),
        ("version", "passtunnel version [--json]", "Print the version."),
        ("help", "passtunnel help [COMMAND]", "Show this, or how to use one command.")
    ];

    public static IReadOnlyList<string> Commands { get; } = [.. all.Select(command => command.Name)];

    /// <param name="command">Null, or an unknown one: all of them.</param>
    public static string Text(string? command)
    {
        if (all.FirstOrDefault(known => known.Name == command) is { Name: not null } one)
        {
            var text = $"Usage: {one.Synopsis}\n  {one.Summary}";
            return command switch
            {
                "connect" => text + "\n  --no-app skips opening PassTunnel in the notification area."
                    + "\n  --force connects although the last connection met one that is there now. It never ends another connection.",
                "toggle" => text + "\n  --no-app skips opening PassTunnel in the notification area.",
                "update" => text + "\n  --yes answers the question whether VPN connections may end.",
                _ => text
            };
        }
        var width = all.Max(known => known.Synopsis.Length) + 2;
        return string.Join('\n',
        [
            "Usage:",
            .. all.Select(known => $"  {known.Synopsis.PadRight(width)}{known.Summary}"),
            "",
            "Without arguments, passtunnel prints the status of all profiles.",
            "Option for every command: --no-input never asks on the terminal (also PASSTUNNEL_NO_INPUT=1).",
            "Exit codes: 0 ok, 1 error, 2 usage, 3 not found or not connected, 4 input needed or cancelled, 5 service missing or not answering, "
                + "6 connection failed, 7 timeout.",
            "With update: 8 there is a newer version, 9 it could not be looked for or installed, 10 the installer has started."
        ]);
    }
}
