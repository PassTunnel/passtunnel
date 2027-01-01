using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Commands;

/// The commands. What they say is the contract of docs/CLI-JSON.md: a result as JSON goes to the output, everything that is said on the way to the errors.
internal sealed partial class Runner
{
    private readonly Invocation asked;
    private readonly Around from;
    private readonly ProfileStore store;
    private readonly ActivityLog log;
    private readonly Confirmation confirmation;

    private Runner(Invocation asked, Around from)
    {
        (this.asked, this.from) = (asked, from);
        store = new(from.Files, from.Protector, from.Library.Value);
        log = new(from.Files, from.Time);
        confirmation = new(from.Hello, store);
        store.Load();
    }

    /// <param name="variable">Of the environment.</param>
    /// <param name="update">Does `passtunnel update`.</param>
    /// <returns>The exit code.</returns>
    public static Task<int> Run(string[] args, Around from, Func<string, string?> variable, Func<Invocation, Around, Task<int>> update) =>
        Report(from, Invocation.WantsJson(args), async () =>
        {
            var output = from.Terminal.Output;
            var asked = Invocation.Parse(args, IsYes(variable("PASSTUNNEL_NO_INPUT")), variable("PASSTUNNEL_NO_APP") == "1");
            switch (asked.Command)
            {
                case "help":
                    WriteHelp(output, asked.Topic);
                    return 0;
                case "version":
                    // Neither a build number, which only the Mac has, nor a version of the service: that always comes with the same installer.
                    output.WriteLine(asked.Json ? JsonSerializer.Serialize(new { app_path = from.AppPath, version = from.Version }) : $"PassTunnel {from.Version}");
                    return 0;
                case "completion":
                    foreach (var line in Completion.PowerShell.Split('\n')) output.WriteLine(line);
                    return 0;
                case "update":
                    return await update(asked, from);
                case "mcp":
                    return await McpServer.Run(asked, from);
                default:
                    return await Do(asked, from);
            }
        });

    /// One that somebody else has put together, and that needs the profiles.
    public static Task<int> Run(Invocation asked, Around from) => Report(from, asked.Json, () => Do(asked, from));

    private static Task<int> Do(Invocation asked, Around from)
    {
        Runner runner;
        try { runner = new(asked, from); }
        // Without the library nothing can be read, and without rights for the folder neither.
        catch (Exception) { throw new CommandProblem("file_error", CommandLine.NoProfiles); }
        return End();

        async Task<int> End()
        {
            try { return await runner.Run(); }
            finally { runner.opened?.Dispose(); }
        }
    }

    /// Says what went wrong, if anything does.
    private static async Task<int> Report(Around from, bool json, Func<Task<int>> run)
    {
        var (output, errors) = (from.Terminal.Output, from.Terminal.Errors);
        try { return await run(); }
        catch (UsageProblem e)
        {
            if (json) WriteError(output, "invalid_argument", e.Message);
            else
            {
                errors.WriteLine($"passtunnel: {e.Message}");
                if (e.IsWhole) return 2;
                if (e.Unknown is not { } unknown) WriteHelp(errors, e.Command);
                else
                {
                    if (Invocation.Suggestion(unknown) is { } meant) errors.WriteLine($"Did you mean '{meant}'?");
                    errors.WriteLine("Run 'passtunnel help' for the list of commands.");
                }
            }
            return 2;
        }
        catch (CommandProblem e)
        {
            if (json) WriteError(output, e.Code, e.Message, e.Failure);
            else errors.WriteLine($"passtunnel: {e.Message}");
            // The JSON has no place for all of it, so that it is always said here.
            foreach (var line in new[] { e.Detail, e.Hint }.OfType<string>()) errors.WriteLine(line);
            return e.Exit;
        }
        catch (OperationCanceledException e) when (from.Cancel.IsCancellationRequested)
        {
            if (json) WriteError(output, "cancelled", string.Join(' ', new[] { "Cancelled.", (e as Interrupted)?.SignIn }.OfType<string>()));
            else if (e is Interrupted { SignIn: { } signIn }) errors.WriteLine(signIn);
            return CommandProblem.Interrupted;
        }
        // The kind only: a message could have something of a profile in it.
        catch (Exception e)
        {
            var message = $"PassTunnel has a defect: {e.GetType().Name}.";
            if (json) WriteError(output, "internal", message);
            else errors.WriteLine($"passtunnel: {message}");
            return 1;
        }
    }

    private static bool IsYes(string? text) => text?.Trim().ToLowerInvariant() is "1" or "true" or "yes";

    private static void WriteError(TextWriter output, string code, string message, object? failure = null) =>
        output.WriteLine(JsonSerializer.Serialize(new { error = new { code, failure, message } }, CommandLine.Json));

    /// Line by line, so that all of them end as Windows wants it.
    private static void WriteHelp(TextWriter writer, string? topic)
    {
        foreach (var line in Help.Text(topic).Split('\n')) writer.WriteLine(line);
    }

    private void WriteLine(string text) => from.Terminal.Output.WriteLine(text);
    private void Say(string text) => from.Terminal.Errors.WriteLine(text);
    private void WriteJson(object value) => WriteLine(JsonSerializer.Serialize(Sorted(JsonSerializer.SerializeToNode(value, CommandLine.Json)), CommandLine.Json));

    /// The keys of every object in the order that docs/CLI-JSON.md promises. What comes from the library has none.
    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject fields => new JsonObject(fields.OrderBy(field => field.Key, StringComparer.Ordinal).Select(field => KeyValuePair.Create(field.Key, Sorted(field.Value)))),
        JsonArray items => new JsonArray([.. items.Select(Sorted)]),
        _ => node?.DeepClone()
    };

    private Task<int> Run() => asked.Command switch
    {
        "status" => CommandLine.Run([.. asked.Json ? ["status", "--json"] : (string[])["status"]], () => store, from.Service, from.Time, from.Terminal.Output, from.Terminal.Errors,
            () => ReconnectRecord.Load(from.Files), asked.Id == null ? null : Find(asked.Id).Id, Standard).WaitAsync(from.Cancel),
        "list" when asked.Quiet => Task.FromResult(Quiet()),
        "list" => CommandLine.Run([.. asked.Json ? ["list", "--json"] : (string[])["list"]], () => store, from.Service, from.Time, from.Terminal.Output, from.Terminal.Errors, standard: Standard),
        "connect" => Connect(),
        "disconnect" => Disconnect(),
        "toggle" => Toggle(),
        "code" => ShowCode(),
        "copy" => Copy(),
        "show" => Task.FromResult(Show()),
        "log" => Log(),
        "set" => Set(),
        "add" => Add(),
        "import" => Import(),
        "export" => Task.FromResult(Export()),
        "rm" => Remove(),
        "secret" => SaveSecret(),
        "default" => Task.FromResult(Default()),
        "route" => FindRoute(),
        "diagnose" => Diagnose(),
        _ => throw new InvalidOperationException()
    };

    // MARK: which profile

    /// The one that is named, or the default, or the only one that there is.
    private StoredProfile Find(string? id)
    {
        if ((id ?? Standard) is { } meant) return store.Find(meant) ?? throw NotFound(meant);
        return store.All switch
        {
            [] => throw new CommandProblem("profile_not_found", "There are no profiles yet. Add one in PassTunnel, or with “passtunnel import FILE”."),
            [var one] => one,
            _ => throw new CommandProblem("invalid_argument", "There is more than one profile. Give the id of one: “passtunnel list” shows them. “passtunnel default ID” chooses one for good.")
        };
    }

    /// Somebody who sees the app knows the name of a profile and not its id.
    private CommandProblem NotFound(string id)
    {
        if (store.Damaged.Contains($"{id}.json", StringComparer.OrdinalIgnoreCase)) return new("config_invalid", $"The file of profile “{Shown(id)}” cannot be read.");
        var meant = store.All.Where(profile => string.Equals(profile.Name.Trim(), id.Trim(), StringComparison.CurrentCultureIgnoreCase) || string.Equals(profile.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var ids = string.Join(" or ", meant.Select(profile => $"“{profile.Id}”"));
        return new("profile_not_found", $"Profile “{Shown(id)}” was not found." + (meant.Count > 0 ? $" A profile is meant by its id: use {ids}." : " “passtunnel list” shows the ids."));
    }

    private static string Shown(string? text) => Plain.Line(text) ?? "";
    private static string NameOf(StoredProfile profile) => Shown(profile.Name);

    private int Quiet()
    {
        if (store.Damaged.Count != 0) Say(CommandLine.SomeDamaged);
        foreach (var profile in store.All) WriteLine(profile.Id);
        return 0;
    }

    // MARK: codes and copying

    /// Without an id, the default profile if it has codes, or the only one that has.
    private StoredProfile FindCode()
    {
        if (asked.Id != null) return Find(asked.Id);
        if (Standard is { } id && store.Find(id) is { HasCodes: true } standard) return standard;
        return store.All.Where(profile => profile.HasCodes).ToList() is [var one] ? one : Find(null);
    }

    private async Task<CodeMoment> CodeOf(StoredProfile profile, string what)
    {
        if (!profile.HasCodes)
            throw new CommandProblem("invalid_argument", profile.IsAccount ? $"Profile “{profile.Id}” has no one-time code." : $"Profile “{profile.Id}” does not make codes from a saved secret.");
        if (profile.CodeSecret == null) throw new CommandProblem("credentials_missing", $"No code secret is saved for “{profile.Id}”.");
        var secret = await Open(profile, isPassword: false, what);
        try { return from.Library.Value.Codes(secret, profile.Codes, from.Time.GetUtcNow()); }
        finally { SecretBytes.Wipe(secret); }
    }

    // MARK: Windows Hello

    /// The password or the code secret that is saved for a profile. Asks with Windows Hello if it is protected. The caller wipes it.
    /// <param name="what">It is for, because Windows does not say that.</param>
    private async Task<byte[]> Open(StoredProfile profile, bool isPassword, string what)
    {
        if (!profile.IsProtected) return Open(profile, () => isPassword ? store.Password(profile) : store.CodeSecret(profile))!;
        SayQuestion(what);
        try
        {
            using var secrets = await confirmation.Open(profile, from.Cancel);
            return SecretBytes.Copy(isPassword ? secrets.Password : secrets.CodeSecret);
        }
        catch (CryptographicException) { throw Unreadable(profile); }
        catch (NotConfirmed e)
        {
            from.Cancel.ThrowIfCancellationRequested();
            throw NotConfirmed(profile, e.Why, e.Detail, null);
        }
    }

    private void SayQuestion(string what)
    {
        RefuseQuestion();
        Say($"Confirm with Windows Hello to {what}…");
    }

    private void RefuseQuestion()
    {
        if (asked.NoAuthPrompt) throw new CommandProblem("auth_unavailable", "This needs your confirmation with Windows Hello, but prompts are turned off (--no-auth-prompt).");
    }

    /// For a connect. What it shows afterwards is redacted with what was opened here, and nobody is asked again.
    private async Task<OpenedSecrets> OpenOnce(StoredProfile profile, CancellationToken cancel)
    {
        var secrets = await confirmation.Open(profile, cancel);
        opened?.Dispose();
        opened = new(Copy(secrets.Password), Copy(secrets.CodeSecret));
        return secrets;

        static byte[]? Copy(byte[]? secret) => secret == null ? null : SecretBytes.Copy(secret);
    }

    /// Wiped when the command ends.
    private OpenedSecrets? opened;

    /// <param name="what">What was not done, as a sentence.</param>
    private CommandProblem NotConfirmed(StoredProfile profile, Refusal why, string? detail, string? what)
    {
        if (store.IsGone(profile)) return Gone(profile, store.IsReplaced(profile), what ?? "");
        var (code, message) = why switch
        {
            Refusal.Cancelled => ("auth_cancelled", "Windows Hello was cancelled."),
            Refusal.KeyLost => ("keychain_error",
                $"The Windows Hello key for “{profile.Id}” is gone, for example because the Windows PIN was reset. Enter the password and the code secret again in PassTunnel, both in one go."),
            Refusal.Altered => ("keychain_error",
                $"The configuration or the saved sign-in of “{profile.Id}” was changed outside PassTunnel, so the password is not used any more. Replace them in PassTunnel, all in one go."),
            Refusal.Changed => ("destination_changed", $"Profile “{profile.Id}” was changed meanwhile. Run the command again."),
            Refusal.Slept => ("auth_unavailable", "The PC has slept since you confirmed, so that does not count any more. Run the command again."),
            Refusal.Unusable => ("auth_unavailable", "Windows Hello on this PC cannot be used for this: it does not give PassTunnel the same answer each time."),
            _ => ("auth_unavailable", "Windows Hello cannot ask you now. It has to be set up on this PC, and it does not work in a remote shell.")
        };
        return new(code, what == null ? message : $"{message} {what}") { Detail = detail };
    }

    private static T Open<T>(StoredProfile profile, Func<T> read)
    {
        try { return read(); }
        catch (CryptographicException) { throw Unreadable(profile); }
    }

    private static CommandProblem Unreadable(StoredProfile profile) =>
        new("keychain_error", $"Windows could not decrypt what is saved for “{profile.Id}”. Enter it again in PassTunnel.");

    private async Task<int> ShowCode()
    {
        var profile = FindCode();
        var code = await CodeOf(profile, $"{(asked.Copy ? "copy" : "show")} the code of {NameOf(profile)}");
        var left = (int)Math.Ceiling(code.SecondsLeft(from.Time.GetUtcNow()));
        if (asked.Copy) ToClipboard(code.Current);
        if (asked.Json) WriteJson(new { code = code.Current, period = code.Period, profile = profile.Id, remaining = left });
        else if (from.Terminal.ShowsOutput) WriteLine($"{CodeState.Group(code.Current)}  {left} s left{(asked.Copy ? "  copied" : "")}");
        // For a program that reads it. Copying alone says nothing.
        else if (!asked.Copy) WriteLine(code.Current);
        return 0;
    }

    private async Task<int> Copy()
    {
        var profile = Find(asked.Id);
        if (asked.Field != "code" && !profile.IsAccount) throw new CommandProblem("invalid_argument", "Only accounts support copying a user name or password.");
        if (asked.Field == "code") ToClipboard((await CodeOf(profile, $"copy the code of {NameOf(profile)}")).Current);
        else if (asked.Field == "username")
        {
            if (profile.UserName.Length == 0) throw new CommandProblem("invalid_argument", $"Profile “{profile.Id}” has no user name.");
            ToClipboard(profile.UserName);
        }
        else
        {
            if (profile.Password == null) throw new CommandProblem("credentials_missing", $"No password is saved for “{profile.Id}”.");
            var password = await Open(profile, isPassword: true, $"copy the password of {NameOf(profile)}");
            try { ToClipboard(Encoding.UTF8.GetString(password)); }
            finally { SecretBytes.Wipe(password); }
        }
        return 0;
    }

    private void ToClipboard(string secret)
    {
        if (!from.Copy(secret, Preferences.Load(from.Files).ClearCodeSeconds))
            throw new CommandProblem("internal", "The clipboard cannot be used just now. Nothing was copied.");
    }

    // MARK: settings

    /// The keys of a profile that has none of its own, in the order of the Mac's `show`.
    private static readonly string[] keys =
    [
        "name", "badge", "icon", "badge_style", "pinned", "group", "order", "username", "password_mode", "otp_mode", "digits", "period", "algorithm", "otp_delivery", "otp_template",
        "require_auth", "session_limit_min", "auto_reconnect", "connect_at_login", "health_host", "set_routes", "vpn_routes", "bypass_routes"
    ];

    private int Show()
    {
        var profile = Find(asked.Id);
        var (hasPassword, hasSecret) = (profile.Password != null, profile.CodeSecret != null);
        if (asked.Json)
        {
            WriteJson(SettingsOf(profile));
            return 0;
        }
        const string encrypted = "saved, encrypted by Windows for this user", missing = "not saved";
        var saved = profile.IsProtected ? "saved, protected by Windows Hello" : encrypted;
        var rows = new List<(string Key, string Value)> { ("id", profile.Id), ("type", CommandLine.TypeOf(profile)) };
        foreach (var key in keys)
            if ((profile.Data[key] ?? profile.Data["totp"]?[key]) is { } value) rows.Add((key, value is JsonArray list ? string.Join(", ", list) : value.ToString()));
        if (!profile.IsAccount || hasPassword) rows.Add(("password", hasPassword ? saved : missing));
        if (profile.HasCodes) rows.Add(("totp_secret", hasSecret ? saved : missing));
        if (!profile.IsAccount)
        {
            rows.Add(("config", encrypted));
            rows.Add(("remote", $"{profile.Server} ({profile.Transport})"));
        }
        var width = rows.Max(row => row.Key.Length) + 2;
        foreach (var (key, value) in rows) WriteLine(key.PadRight(width) + Shown(value));
        return 0;
    }

    private object SettingsOf(StoredProfile profile) => new
    {
        is_default = profile.Id == Standard, password_saved = profile.Password != null,
        profile = profile.Data,
        remote = profile.IsAccount ? null : profile.Server, totp_saved = profile.CodeSecret != null
    };

    // MARK: log

    private const int MaxLines = 500;

    private async Task<int> Log()
    {
        var profile = Find(asked.Id);
        var redactor = RedactorOf(profile);
        var events = log.Load(profile.Id);
        var count = asked.Lines ?? int.MaxValue;
        if (asked.Json)
        {
            var shown = events.TakeLast(Math.Min(count, MaxLines)).Select(redactor.Redact).ToList();
            WriteJson(new { events = shown.Select(what => what.ToJson()), id = profile.Id, lines = shown.Select(LineOf), source = "activity", truncated = shown.Count < events.Count });
            return 0;
        }
        foreach (var what in events.TakeLast(count)) WriteLine(LineOf(redactor.Redact(what)));
        if (events.Count == 0) Say("There is no activity for this profile yet.");
        if (!asked.Follow) return 0;
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), from.Time, from.Cancel);
            var now = log.Load(profile.Id);
            // The file only keeps so many, so the oldest go while others come.
            var gone = Enumerable.Range(0, events.Count + 1).First(gone => events.Skip(gone).SequenceEqual(now.Take(events.Count - gone)));
            foreach (var what in now.Skip(events.Count - gone)) WriteLine(LineOf(redactor.Redact(what)));
            events = now;
        }
    }

    private string LineOf(ActivityEvent what) => what.Line(from.Time.LocalTimeZone);

    private string? Redact(StoredProfile profile, string? text) => text == null ? null : RedactorOf(profile).Redact(text);

    /// With what is saved for this profile. For a protected one only with what this command has opened: nobody is asked for that alone, and what looks like a
    /// credential goes all the same. It has strings, which nobody can wipe, so only for a text that is there.
    private Redactor RedactorOf(StoredProfile profile)
    {
        if (profile.IsProtected) return new(new[] { opened?.Password, opened?.CodeSecret }.OfType<byte[]>().Select(Encoding.UTF8.GetString).ToList());
        var secrets = new List<string>();
        foreach (var read in new Func<StoredProfile, byte[]?>[] { store.Password, store.CodeSecret })
        {
            byte[]? secret = null;
            try
            {
                secret = read(profile);
                if (secret != null) secrets.Add(Encoding.UTF8.GetString(secret));
            }
            // Over SSH, for example. Then what looks like a credential still goes.
            catch (CryptographicException) { }
            finally { SecretBytes.Wipe(secret); }
        }
        return new(secrets);
    }
}
