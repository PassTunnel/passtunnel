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
        ("set", "passtunnel set ID key=value… [--json]", "Change settings, e.g. username=alice auto_reconnect=true."),
        ("add", "passtunnel add NAME --type code [--json]", "Create an account, which can have a user name, a password and one-time codes, and no VPN."),
        ("import", "passtunnel import FILE [--name NAME] [--json]", "Import an .ovpn/.conf file or a shared .passtunnel profile."),
        ("export", "passtunnel export ID [-o FILE] [--json]", "Export a profile as a .passtunnel file, with the VPN’s private key and without your password and TOTP secret."),
        ("rm", "passtunnel rm ID [-y|--yes] [--json]", "Delete a profile and its saved password and TOTP secret. Its connection ends."),
        ("secret", "passtunnel secret ID password|totp [--json]", "Save a password or TOTP secret. Asks for it on a terminal, and reads standard input otherwise."),
        ("default", "passtunnel default [ID] [--json]", "Show or set the default profile."),
        ("log", "passtunnel log ID [-f|--follow] [-n N] [--activity] [--json]",
            "Print what PassTunnel did for a profile: connecting, codes, sign-in, drops. -f keeps following it, -n prints only the last N lines."),
        ("route", "passtunnel route TARGET [--json]", "Check which adapter and VPN profile carry traffic to an address, network or host name."),
        ("diagnose", "passtunnel diagnose [--check-clock] [--json]", "Check the installation and each profile without connecting. --check-clock asks a time server too."),
        ("mcp", "passtunnel mcp [--allow-connect]", "Run the MCP server for AI assistants on standard input and output. Read-only unless --allow-connect."),
        ("update", "passtunnel update [--check] [-y|--yes] [--json]",
            "Look for a new version of PassTunnel and install it. --check only looks (exit code 8 when there is one). "
            + "Exit code 10 is no failure: the installer has started and goes on without the command."),
        ("version", "passtunnel version [--json]", "Print the version."),
        ("completion", "passtunnel completion powershell", "Print a completion script for PowerShell."),
        ("help", "passtunnel help [COMMAND]", "Show this, or how to use one command.")
    ];

    public static IReadOnlyList<string> Commands { get; } = [.. all.Select(command => command.Name)];

    public static string Synopsis(string command) => all.First(known => known.Name == command).Synopsis;

    /// Commands of the Mac or of Linux that have nothing to do here, and why.
    public static string? Elsewhere(string command) => command switch
    {
        "pin" or "unpin" => $"There is no “{command}” on Windows: PassTunnel has one icon in the notification area, for all profiles.",
        "helper" => "There is no “helper” on Windows: the PassTunnel service does its work, and the installer looks after that. “passtunnel diagnose” says whether it runs.",
        "secret-store" => "There is no “secret-store” on Windows: Windows itself encrypts what is saved, for this user.",
        _ => null
    };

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
                "set" => text + "\n  An account: name, username, password_mode (none), otp_mode (none), digits, period, algorithm, order, require_auth."
                    + "\n  A VPN: the same, password_mode (ask), otp_mode (none or ask), otp_delivery, otp_template and auto_reconnect."
                    + "\n  password_mode and otp_mode delete what was saved. “passtunnel secret” saves it and changes them back."
                    + "\n  require_auth=always (experimental) asks with Windows Hello before the saved password and codes are used or shown, off does not."
                    + "\n  If you reset your Windows PIN after that, you have to enter them again."
                    + "\n  Every program of this user can read an argument. A password or secret is none: use “passtunnel secret”.",
                "import" => text + "\n  What the file does not have is asked for at each connect until “passtunnel secret” saves it.",
                "export" => text + "\n  Without -o it is ID.passtunnel in the current folder. Only you can read the file, on a drive that keeps rights."
                    + "\n  Keep it to yourself all the same: the private key in it is part of how you sign in.",
                "secret" => text + "\n  For example: Get-Content secret.txt | passtunnel secret ID totp"
                    + "\n  Windows PowerShell 5.1 changes letters such as “ğ” or “é” in what it hands over. Type such a password when you are asked,"
                    + "\n  or give it a file in UTF-8: cmd /c \"passtunnel secret ID password < secret.txt\"",
                "completion" => text + "\n  For this window: passtunnel completion powershell | Out-String | Invoke-Expression"
                    + "\n  For every window, add that line to the file that $PROFILE names.",
                "update" => text + "\n  --yes answers the question whether VPN connections may end.",
                _ => text
            };
        }
        if (command != null && Elsewhere(command) is { } why) return why;
        var width = all.Max(known => known.Synopsis.Length) + 2;
        return string.Join('\n',
        [
            "Usage:",
            .. all.Select(known => $"  {known.Synopsis.PadRight(width)}{known.Summary}"),
            "",
            "Without arguments, passtunnel prints the status of all profiles.",
            "Options for every command: --no-input never asks on the terminal (also PASSTUNNEL_NO_INPUT=1),",
            "--no-auth-prompt never asks with Windows Hello: what a protected profile needs it for fails.",
            "Exit codes: 0 ok, 1 error, 2 usage, 3 not found or not connected, 4 input or confirmation needed, or cancelled, 5 service missing or not answering, "
                + "6 connection failed, 7 timeout.",
            "With update: 8 there is a newer version, 9 it could not be looked for or installed, 10 the installer has started."
        ]);
    }
}
