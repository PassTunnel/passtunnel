using System.Globalization;

namespace PassTunnel.App.Commands;

/// What somebody typed after `passtunnel`. Names, options and words are the Mac's (`CLICommand`), so that a script does not have to know where it runs.
/// Nothing here looks at a profile or asks anybody.
internal sealed record Invocation(string Command)
{
    /// Null: the profile that there is, if there is only one.
    public string? Id { get; init; }
    public bool Json { get; init; }

    /// Never asks on the terminal.
    public bool NoInput { get; init; }

    /// Never asks with Windows Hello.
    public bool NoAuthPrompt { get; init; }

    /// Of `connect`: not by what the VPN had the last time. Of `connect` and `toggle`: leaves the app closed.
    public bool Force { get; init; }
    public bool NoApp { get; init; }

    /// Seconds. Null: as long as it takes.
    public int? Timeout { get; init; }

    /// Of `disconnect`.
    public bool All { get; init; }

    /// Of `code`, and what `copy` copies or `secret` saves.
    public bool Copy { get; init; }
    public string? Field { get; init; }

    /// Of `add` and `import`: what the new profile is called, and what kind of one it is.
    public string? Name { get; init; }
    public string? Type { get; init; }

    /// What `import` reads, and where `export` writes.
    public string? File { get; init; }

    /// Of `set`. A value can be private, so no message has one.
    public IReadOnlyList<(string Key, string Value)> Settings { get; init; } = [];

    /// Of `route`: an address, a network or a name.
    public string? Target { get; init; }

    /// Of `diagnose`: asks a time server too.
    public bool CheckClock { get; init; }

    /// Of `list`: the ids alone.
    public bool Quiet { get; init; }

    /// Of `log`.
    public bool Follow { get; init; }
    public int? Lines { get; init; }

    /// Of `mcp`: whether an assistant may connect and disconnect.
    public bool AllowConnect { get; init; }

    /// Of `update`. The second one also of `rm`.
    public bool Check { get; init; }
    public bool Yes { get; init; }

    /// What `help` is about.
    public string? Topic { get; init; }

    /// Of `--wait` without `--timeout`.
    public const int DefaultTimeout = 60;
    private const int MaxTimeout = 86_400;

    public static IReadOnlyDictionary<string, string> Aliases => aliases;

    private static readonly Dictionary<string, string> aliases = new()
    {
        ["ls"] = "list", ["on"] = "connect", ["up"] = "connect", ["off"] = "disconnect", ["down"] = "disconnect", ["otp"] = "code", ["logs"] = "log",
        ["remove"] = "rm", ["delete"] = "rm"
    };

    /// <param name="noInput">`PASSTUNNEL_NO_INPUT` is set.</param>
    /// <param name="noApp">`PASSTUNNEL_NO_APP` is set.</param>
    /// <exception cref="UsageProblem"/>
    public static Invocation Parse(IReadOnlyList<string> args, bool noInput = false, bool noApp = false)
    {
        // For every command, and anywhere.
        var own = args.TakeWhile(arg => arg != "--").ToList();
        noInput |= own.Contains("--no-input");
        var rest = own.Where(arg => arg is not ("--no-input" or "--no-auth-prompt")).Concat(args.Skip(own.Count)).ToList();
        var read = Read(rest);
        return read with { NoInput = noInput, NoAuthPrompt = own.Contains("--no-auth-prompt"), NoApp = read.NoApp || noApp };
    }

    /// Whether the answer is to be JSON, also when the rest makes no sense.
    public static bool WantsJson(IEnumerable<string> args) => args.TakeWhile(arg => arg != "--").Contains("--json");

    private static Invocation Read(List<string> args)
    {
        switch (args)
        {
            case []: return new("status");
            case ["--help" or "-h", ..]: return Read(["help", .. args.Skip(1).Take(1)]);
            case ["--version" or "-V", ..]: return Read(["version", .. args.Skip(1)]);
            case ["--json", ..]: return Read(["status", .. args]);
        }
        var name = aliases.GetValueOrDefault(args[0], args[0]);
        if (Help.Elsewhere(name) is { } why) throw new UsageProblem(why) { IsWhole = true };
        if (!Help.Commands.Contains(name)) throw new UsageProblem($"unknown command '{Shown(args[0])}'") { Unknown = args[0] };
        var options = new Options(args.Skip(1), name);
        if (options.Has("--help", "-h")) return new("help") { Topic = name };
        var read = new Invocation(name) { Json = name is not ("copy" or "help" or "completion" or "mcp") && options.Has("--json") };
        switch (name)
        {
            case "connect":
                read = read with { Force = options.Has("--force", "-f"), NoApp = options.Has("--no-app"), Timeout = Limit(options), Id = options.Next() };
                break;
            case "toggle":
                read = read with { NoApp = options.Has("--no-app"), Id = options.Next() };
                break;
            case "disconnect":
                read = read with { All = options.Has("--all", "-a"), Timeout = Limit(options), Id = options.Next() };
                if (read is { All: true, Id: not null }) throw new UsageProblem("Use either a profile or --all, not both.", name);
                break;
            case "status":
                read = read with { Id = options.Next() };
                break;
            case "code":
                read = read with { Copy = options.Has("--copy", "-c"), Id = options.Next() };
                break;
            case "copy":
                read = read with { Id = options.Needs("profile"), Field = options.Needs("username|password|code") };
                break;
            case "list":
                read = read with { Quiet = options.Has("--quiet", "-q") };
                break;
            case "show":
                read = read with { Id = options.Needs("profile") };
                break;
            case "log":
                var (follow, isActivity, lines) = (options.Has("--follow", "-f"), options.Has("--activity"), options.Value("--lines", "-n"));
                read = read with { Follow = follow, Lines = lines == null ? null : Number(lines, int.MaxValue) ?? throw new UsageProblem("--lines needs a positive number.", name) };
                read = read with { Id = options.Needs("profile") };
                if (read is { Follow: true, Json: true }) throw new UsageProblem("--follow cannot be combined with --json.", name);
                break;
            case "set":
                read = read with { Id = options.Needs("profile"), Settings = SettingsIn(options) };
                break;
            case "add":
                read = read with { Type = TypeOf(options.Value("--type", "-t") ?? throw new UsageProblem("Missing --type code.", name)), Name = string.Join(' ', options.Rest()).Trim() };
                if (read.Name == "") throw new UsageProblem("Missing profile name.", name);
                break;
            case "import":
                read = read with { Name = options.Value("--name", "-n"), File = options.Needs("file") };
                break;
            case "export":
                read = read with { File = options.Value("--output", "-o"), Id = options.Needs("profile") };
                break;
            case "rm":
                read = read with { Yes = options.Has("--yes", "-y", "--force", "-f"), Id = options.Needs("profile") };
                break;
            case "secret":
                read = read with { Id = options.Needs("profile"), Field = options.Needs("password|totp").ToLowerInvariant() };
                if (read.Field == "certificate") throw new UsageProblem("There is no certificate to save on Windows: that of an OpenVPN profile is in its file.") { IsWhole = true };
                break;
            case "default":
                read = read with { Id = options.Next() };
                break;
            case "route":
                read = read with { Target = options.Needs("route target") };
                break;
            case "diagnose":
                read = read with { CheckClock = options.Has("--check-clock") };
                break;
            case "completion":
                if (options.Needs("powershell").ToLowerInvariant() is not ("powershell" or "pwsh")) throw new UsageProblem("On Windows there is a completion for PowerShell: “passtunnel completion powershell”.", name);
                break;
            case "mcp":
                read = read with { AllowConnect = options.Has("--allow-connect") };
                break;
            case "update":
                read = read with { Check = options.Has("--check"), Yes = options.Has("--yes", "-y") };
                break;
            case "help":
                read = read with { Topic = options.Next() is { } topic ? aliases.GetValueOrDefault(topic, topic) : null };
                break;
        }
        options.End();
        if (read is { Command: "copy", Field: not ("username" or "password" or "code") }) throw new UsageProblem("Give username, password or code after the profile.", name);
        // What is there instead can be the secret itself.
        if (read is { Command: "secret", Field: not ("password" or "totp") }) throw new UsageProblem("Give password or totp after the profile. The command asks for the secret then: it is never an argument.", name);
        return read;
    }

    private static IReadOnlyList<(string, string)> SettingsIn(Options options)
    {
        var settings = options.Rest().Select((word, at) => word.IndexOf('=') is > 0 and var end ? (word[..end], word[(end + 1)..])
            // Where it is, and not what: it can be a password that somebody typed without its key. The profile is the first.
            : throw new UsageProblem($"Argument {at + 2} is not in key=value form.", options.Command)).ToList();
        return settings.Count > 0 ? settings : throw new UsageProblem("Give at least one key=value.", options.Command);
    }

    private static string TypeOf(string typed) => typed.ToLowerInvariant() switch
    {
        "code" or "openvpn" => typed.ToLowerInvariant(),
        "forti" or "fortigate" or "anyconnect" or "globalprotect" => "other",
        _ => throw new UsageProblem($"Unknown profile type “{Shown(typed)}” (use code, or “passtunnel import FILE” for a VPN).", "add")
    };

    /// `--timeout`, which means `--wait` too.
    private static int? Limit(Options options)
    {
        var waits = options.Has("--wait", "-w");
        return options.Value("--timeout", "-t") is not { } text ? waits ? DefaultTimeout : null
            : Number(text, MaxTimeout) ?? throw new UsageProblem("--timeout needs a number of seconds (1–86400).", options.Command);
    }

    private static int? Number(string text, int largest) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= largest ? number : null;

    /// The command that was meant, if one is close.
    public static string? Suggestion(string name)
    {
        var (best, distance) = Help.Commands.Concat(aliases.Keys).Select(known => (known, Distance(name, known))).MinBy(known => known.Item2);
        return distance <= Math.Min(2, Math.Max(1, name.Length / 3)) ? aliases.GetValueOrDefault(best, best) : null;
    }

    /// How many letters have to be added, left out or changed.
    private static int Distance(string a, string b)
    {
        var before = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var row = new int[b.Length + 1];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++) row[j] = Math.Min(Math.Min(before[j], row[j - 1]) + 1, before[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            before = row;
        }
        return before[b.Length];
    }

    /// As somebody typed it, but nothing that a terminal would obey.
    internal static string Shown(string typed) => Live.Plain.Line(typed) ?? "";

    /// The words after the command: options in any place, `--option value` or `--option=value`, and `--` before what only looks like one.
    private sealed class Options
    {
        private readonly List<string> items;
        private readonly Queue<string> literal;
        public string Command { get; }

        public Options(IEnumerable<string> words, string command)
        {
            var all = words.ToList();
            Command = command;
            items = [.. all.TakeWhile(word => word != "--")];
            literal = new(all.Skip(items.Count + 1));
        }

        private static bool IsOption(string word) => word.StartsWith('-') && word != "-";

        public bool Has(params string[] names) => items.RemoveAll(names.Contains) > 0;

        /// The last one counts.
        public string? Value(string name, string brief)
        {
            string? value = null;
            for (var i = 0; i < items.Count;)
            {
                if (items[i] == name || items[i] == brief)
                {
                    if (i + 1 == items.Count) throw new UsageProblem($"{items[i]} needs a value.", Command);
                    value = items[i + 1];
                    items.RemoveRange(i, 2);
                }
                else if (items[i].StartsWith(name + "="))
                {
                    value = items[i][(name.Length + 1)..];
                    items.RemoveAt(i);
                }
                else i++;
            }
            return value;
        }

        public string? Next()
        {
            RefuseOptions();
            if (items.Count == 0) return literal.TryDequeue(out var next) ? next : null;
            var first = items[0];
            items.RemoveAt(0);
            return first;
        }

        /// All that is left.
        public IReadOnlyList<string> Rest()
        {
            var rest = new List<string>();
            while (Next() is { } word) rest.Add(word);
            return rest;
        }

        public string Needs(string what) => Next() ?? throw new UsageProblem($"Missing {what}.", Command);

        /// What is too much is not repeated: it could be a password that somebody thought belongs there.
        public void End()
        {
            if (Next() != null) throw new UsageProblem($"“{Command}” does not take that many arguments.", Command);
        }

        /// Without what stands after "=": it could be a password that was typed with the wrong name. With these commands all of it can be one, or the second half
        /// of one with a space in it.
        private void RefuseOptions()
        {
            if (items.Find(IsOption) is not { } unknown) return;
            throw new UsageProblem(Command is "secret" or "set" ? $"“{Command}” does not know one of these options." : $"Unknown option “{Shown(unknown.Split('=')[0])}”.", Command);
        }
    }
}

/// A command line that says nothing sensible.
/// <param name="command">Whose usage helps then.</param>
internal sealed class UsageProblem(string message, string? command = null) : Exception(message)
{
    public string? Command => command;

    /// The first word, if there is no such command.
    public string? Unknown { get; init; }

    /// Nothing else has to be said.
    public bool IsWhole { get; init; }
}
