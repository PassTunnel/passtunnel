using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Commands;

/// `set`, `add`, `import`, `export`, `rm`, `secret` and `default`. Each changes the profile as it is at that moment, and tells an open app, which can show or
/// edit the same one (docs/WINDOWS_APP.md, "Command line").
internal sealed partial class Runner
{
    private Library Library => from.Library.Value;

    /// The app reads its profiles again when it hears this.
    private Task Tell() => from.App.Tell(new());

    private static CommandProblem Wrong(string message) => new("invalid_argument", message);

    private static readonly CommandProblem cannotSave = new("file_error", "The profile could not be saved. Is the disk full, or does another PassTunnel hang?");

    /// <param name="change">Gets the profile as it is now. What it refuses, it throws.</param>
    /// <param name="what">It does, in case Windows Hello has to ask.</param>
    private async Task<StoredProfile> Save(StoredProfile meant, Func<StoredProfile, ProfileChange> change, string what)
    {
        const string notSaved = "Nothing was saved.";
        try
        {
            return await Save(async () =>
            {
                var now = store.Current(meant);
                var wanted = change(now);
                if (!now.IsProtected && wanted.Protects != true) return store.Change(meant, change);
                if (ProfileStore.PlanOf(now, wanted) is { NeedsOld: true } or { NeedsKeys: true }) SayQuestion(what);
                return await confirmation.Change(now, wanted, from.Cancel);
            });
        }
        catch (ProfileGone e) { throw Gone(meant, e.IsReplaced, notSaved); }
        catch (NotConfirmed e)
        {
            from.Cancel.ThrowIfCancellationRequested();
            throw NotConfirmed(meant, e.Why, e.Detail, notSaved);
        }
    }

    /// The profile that was meant is not there any more. One that has its id now was not.
    /// <param name="what">What was not done.</param>
    public static CommandProblem Gone(StoredProfile meant, bool isReplaced, string what) =>
        new("profile_not_found", $"Profile “{meant.Id}” was deleted meanwhile{(isReplaced ? ", and another one has its id now" : "")}. {what}");

    /// <param name="isFile">What is saved comes from a file, and not from the command line.</param>
    private static async Task<StoredProfile> Save(Func<Task<StoredProfile>> save, bool isFile = false)
    {
        try { return await save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw cannotSave; }
        catch (CryptographicException) { throw new CommandProblem("keychain_error", "Windows could not encrypt it for this user. Nothing was saved."); }
        catch (RefusedInput e) when (e.Kind == "nothing_to_protect") { throw Wrong("There is no saved password and no saved TOTP secret that Windows Hello could protect. Save one first, with “passtunnel secret”."); }
        catch (Exception e) when (e is RefusedInput or CoreException)
        {
            throw isFile ? new CommandProblem("config_invalid", "PassTunnel cannot use a setting in this file. Nothing was imported.") : Wrong("The profile cannot be saved like this.");
        }
    }

    /// `ProfileSummary`
    private JsonObject SummaryOf(StoredProfile profile) =>
        JsonSerializer.SerializeToNode(CommandLine.Summary(profile, profile.Id == Standard), CommandLine.Json)!.AsObject();

    // MARK: set

    /// The keys of `set`, in the order of `show`.
    public static IReadOnlyList<string> Settable { get; } =
        ["name", "order", "username", "password_mode", "otp_mode", "digits", "period", "algorithm", "otp_delivery", "otp_template", "require_auth", "auto_reconnect"];

    private async Task<int> Set()
    {
        var before = Find(asked.Id);
        var after = await Save(before, now => ChangeOf(before = now), $"change “{before.Id}”");
        await Tell();
        if (before.Password != null && after.Password == null) Say("The saved password was deleted.");
        if (before.CodeSecret != null && after.CodeSecret == null) Say("The saved TOTP secret was deleted.");
        if (before.IsProtected && after is { IsProtected: false, Password: null, CodeSecret: null }) Say("require_auth is off now: nothing is saved that it could protect.");
        if (before.Reconnects && after.Asks) Say("auto_reconnect is off now: nobody would be there to answer.");
        if (asked.Json) WriteJson(SettingsOf(after));
        else WriteLine("Saved.");
        return 0;
    }

    /// What the settings on the command line make of this profile.
    private ProfileChange ChangeOf(StoredProfile profile)
    {
        var (change, fields) = (new ProfileChange(), new List<(string, string)>());
        foreach (var (typed, given) in asked.Settings)
        {
            var (key, value) = FieldOf(profile, typed, given);
            if (!Settable.Contains(key)) throw Wrong($"“{key}” cannot be set on Windows: PassTunnel does nothing with it here.");
            switch (key)
            {
                case "password_mode": change = WithPasswordMode(profile, change, value); break;
                case "otp_mode": change = WithCodeMode(profile, change, value); break;
                case "require_auth" when value == "connect": throw Wrong("The value for “require_auth” is not valid on Windows: always or off. A code is as protected as the password here.");
                case "require_auth": change = change with { Protects = value == "always" }; break;
                case "auto_reconnect": change = change with { Reconnects = value == "true" }; break;
                case "name": change = change with { Name = NameFrom(given) }; break;
                case "username":
                    if (given.Any(char.IsControl)) throw Wrong("A user name cannot have line breaks or other control characters.");
                    if (given.Trim().Length == 0 && profile.SignsIn) throw Wrong("A VPN with a sign-in needs a user name.");
                    change = change with { UserName = given.Trim() };
                    break;
                // The library takes more than what the app can sort by.
                case "order" when !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _): throw Wrong(BadOrder);
                default: fields.Add((key, given)); break;
            }
        }
        var asksCode = change.AsksCode ?? profile.AsksCode;
        if (change.Reconnects == true && ((change.AsksPassword ?? profile.AsksPassword) || asksCode))
            throw Wrong($"“{profile.Id}” asks for something at each connect, so it cannot be connected again by itself. Save that first, with “passtunnel secret”.");
        if (!asksCode && (change.RemovesCode || !profile.HasCodes) && fields.FindLast(field => field.Item1 == "otp_delivery").Item2?.Trim().ToLowerInvariant() == "separate")
            throw Wrong($"There is no code to send: set otp_mode=ask too, or save a secret with “passtunnel secret {profile.Id} totp”.");
        return change with { Fields = fields };
    }

    /// The rules are the library's. A value is never repeated, whatever is wrong with it.
    private (string Key, string Value) FieldOf(StoredProfile profile, string typed, string value)
    {
        try { return Library.ReadSetting(CommandLine.TypeOf(profile), typed, value); }
        catch (RefusedInput e)
        {
            throw Wrong(e.Kind switch
            {
                "wrong_profile_type" => $"{(profile.IsAccount ? "An account" : "An OpenVPN profile")} has no “{Shown(typed)}”.",
                "empty_name" => NoName,
                "invalid_template" => "The value for “otp_template” is not valid: it needs {password} and {otp}, such as {password}{otp}.",
                "invalid_field" when e.Detail == "order" => BadOrder,
                "invalid_field" when keys.Contains(e.Detail) => $"The value for “{e.Detail}” is not valid" + e.Detail switch
                {
                    "password_mode" => profile.IsAccount ? ": keychain or none." : ": keychain or ask.",
                    "otp_mode" => profile.IsAccount ? ": totp or none." : ": totp, ask or none.",
                    "digits" => ": 6, 7 or 8.",
                    "period" => ": 1 to 600 seconds.",
                    "algorithm" => ": sha1, sha256 or sha512.",
                    "otp_delivery" => ": combined or separate.",
                    "auto_reconnect" => ": true or false.",
                    "require_auth" => ": always or off.",
                    _ => "."
                },
                _ => $"Unknown key “{Shown(typed)}”."
            });
        }
        catch (CoreException) { throw Wrong($"The value for “{Shown(typed)}” is not valid."); }
    }

    private const string NoName = "A name cannot be empty.";
    private static readonly string BadOrder = $"The value for “order” is not valid: a whole number from {int.MinValue} to {int.MaxValue}.";

    private static string NameFrom(string typed)
    {
        var name = typed.Trim();
        return name.Length == 0 ? throw Wrong(NoName) : name.Any(char.IsControl) ? throw Wrong("A name cannot have line breaks or other control characters.")
            : name.Length > ProfileState.MaxName ? throw Wrong($"A name can have {ProfileState.MaxName} characters at most.") : name;
    }

    private static CommandProblem NothingSaved(StoredProfile profile, string what, string secret) =>
        Wrong($"No {what} is saved for “{profile.Id}”. “passtunnel secret {profile.Id} {secret}” saves one, and changes this too.");

    private static CommandProblem OnlyCertificate(StoredProfile profile) =>
        Wrong($"“{profile.Id}” signs in with its certificate alone, as its file says. There is no password and no code.");

    private static ProfileChange WithPasswordMode(StoredProfile profile, ProfileChange change, string mode)
    {
        if (!profile.IsAccount && !profile.SignsIn) return mode == "none" ? change : throw OnlyCertificate(profile);
        return mode switch
        {
            "none" when profile.IsAccount => change with { RemovesPassword = true },
            "none" => throw Wrong($"The server of “{profile.Id}” wants a password, as its file says: password_mode can be keychain or ask."),
            "ask" => change with { AsksPassword = true },
            _ => profile.Password != null ? change with { AsksPassword = null, RemovesPassword = false } : throw NothingSaved(profile, "password", "password")
        };
    }

    private static ProfileChange WithCodeMode(StoredProfile profile, ProfileChange change, string mode)
    {
        if (!profile.IsAccount && !profile.SignsIn) return mode == "none" ? change : throw OnlyCertificate(profile);
        return mode switch
        {
            "none" when profile is { IsAccount: false, SendsCodeSeparately: true } => throw Wrong($"The server of “{profile.Id}” wants a code, as its file says: otp_mode can be totp or ask."),
            "none" => change with { AsksCode = false, RemovesCode = true },
            "ask" => change with { AsksCode = true, RemovesCode = false },
            _ => profile.CodeSecret != null ? change with { AsksCode = null, RemovesCode = false } : throw NothingSaved(profile, "TOTP secret", "totp")
        };
    }

    // MARK: add, import and export

    private async Task<int> Add()
    {
        if (asked.Type == "openvpn") throw Wrong("A VPN is added with its file: “passtunnel import FILE”.");
        if (asked.Type != "code") throw new CommandProblem("config_invalid", "PassTunnel for Windows connects OpenVPN only. Nothing was created.");
        var profile = await Create(new() { IsAccount = true, Name = NameFrom(asked.Name!), UserName = "" });
        if (asked.Json) WriteJson(SummaryOf(profile));
        else
        {
            WriteLine($"Created “{NameOf(profile)}” ({profile.Id}).");
            Say($"Optional: “passtunnel set {profile.Id} username=alice” sets a user name, “passtunnel secret {profile.Id} password” saves a password and “passtunnel secret {profile.Id} totp” adds a one-time code.");
        }
        return 0;
    }

    private async Task<StoredProfile> Create(ProfileChange change, bool isFile = false)
    {
        var profile = await Save(() => Task.FromResult(store.Add(change)), isFile);
        await Tell();
        return profile;
    }

    private async Task<int> Import()
    {
        var path = FullPath(asked.File!);
        if (!File.Exists(path)) throw new CommandProblem("file_error", $"There is no file “{Shown(path)}”.");
        ImportReport? report = null;
        SharedProfile? shared = null;
        try
        {
            ProfileChange change;
            try
            {
                if (IsShared(path))
                {
                    shared = ReadShared(path);
                    change = ChangeOf(shared, path, out report);
                }
                else
                {
                    report = ProfileFile.Read(Library, path);
                    await AskForOutside(report);
                    change = new() { Report = report, FileName = Path.GetFileName(path), Name = NameOf(path), UserName = report.Username?.Trim() ?? "", AsksCode = report.NeedsCode };
                    // What the file does not bring is asked for until it is saved.
                    change = report.Password is { Length: > 0 } password ? change with { Password = password } : change with { AsksPassword = true };
                }
            }
            catch (RefusedFile e) { throw new CommandProblem(e.IsUnread ? "file_error" : "config_invalid", string.Join(' ', e.Message.Split('\n').Select(Shown))); }
            if (asked.Name != null) change = change with { Name = NameFrom(asked.Name) };
            var profile = await Create(change, isFile: true);
            WriteImported(profile, report, shared);
            return 0;
        }
        finally
        {
            report?.Dispose();
            shared?.Dispose();
        }
    }

    private void WriteImported(StoredProfile profile, ImportReport? report, SharedProfile? shared)
    {
        // Those of a shared profile were left out when it was made, and it has them as comments.
        var skipped = shared != null || report == null ? []
            : report.Skipped.Concat(report.LeftOut.Select(line => line with { Reason = "windows" })).OrderBy(line => line.Line).ToList();
        if (asked.Json)
        {
            var summary = SummaryOf(profile);
            summary["skipped"] = JsonSerializer.SerializeToNode(skipped.Select(line => new { directive = line.Directive, line = line.Line, reason = line.Reason, text = Plain.Harmless(line.Text) }), CommandLine.Json);
            WriteJson(summary);
        }
        else
        {
            WriteLine($"Imported “{NameOf(profile)}” as {profile.Id}.");
            if (skipped.Count > 0) Say("Skipped lines:");
            foreach (var line in skipped) Say($"  line {line.Line}: {Shown(line.Text)}");
        }
        if (shared != null && Unused(shared.Profile) is { Count: > 0 } unused) Say($"The file has settings that PassTunnel does not use on Windows: {string.Join(", ", unused)}.");
        if ((string?)shared?.Profile["require_auth"] is not (null or "off"))
            Say($"The file wants a confirmation before the sign-in is used. Once the password is saved, “passtunnel set {profile.Id} require_auth=always” turns on Windows Hello for that.");
        if (asked.Json) return;
        if (profile.IsUserNameMissing) Say($"Next: passtunnel set {profile.Id} username=alice");
        if (report?.Password is { Length: > 0 }) Say("The user name and password in the file were moved to the profile. Windows encrypts the password for this user.");
        else if (profile.AsksPassword) Say($"The password is asked for at each connect. To save it: passtunnel secret {profile.Id} password");
        if (profile.AsksCode) Say($"The one-time code is asked for at each connect. To save its secret: passtunnel secret {profile.Id} totp");
        else if (shared != null && profile.IsAccount && (string?)shared.Profile["otp_mode"] == "totp") Say($"Save the TOTP secret with: passtunnel secret {profile.Id} totp");
    }

    /// Where the terminal is, and not where this program is.
    private static string FullPath(string typed)
    {
        try { return Path.GetFullPath(typed); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { throw new CommandProblem("file_error", $"“{Shown(typed)}” is no path of a file."); }
    }

    private static string NameOf(string path) => ProfileState.ShortName(Plain.Line(Path.GetFileNameWithoutExtension(path)) ?? "VPN");

    /// By its name, or by what it begins with.
    private static bool IsShared(string path)
    {
        if (Path.GetExtension(path).Equals(".passtunnel", StringComparison.OrdinalIgnoreCase)) return true;
        var content = ProfileFile.Content(path);
        try { return Encoding.UTF8.GetString(content.AsSpan(0, Math.Min(content.Length, 64))).TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('{'); }
        finally { SecretBytes.Wipe(content); }
    }

    private SharedProfile ReadShared(string path)
    {
        var content = ProfileFile.Content(path);
        try { return Library.ReadShare(content); }
        catch (RefusedInput e) { throw new RefusedFile(e.Kind == "unsupported_profile_type" ? OtherType : "This is not a profile that PassTunnel has exported."); }
        catch (CoreException) { throw new RefusedFile("This is not a profile that PassTunnel has exported."); }
        finally { SecretBytes.Wipe(content); }
    }

    private const string OtherType = "This profile is of another VPN type. PassTunnel for Windows connects OpenVPN only.";

    private ProfileChange ChangeOf(SharedProfile shared, string path, out ImportReport? report)
    {
        report = null;
        string Text(string key) => (string?)shared.Profile[key] ?? "";
        var (type, codes) = (Text("type"), shared.Profile["totp"]);
        if (type is not ("openvpn" or "code")) throw new RefusedFile(OtherType);
        var name = Plain.Line(Text("name"));
        var change = new ProfileChange
        {
            IsAccount = type == "code", Name = name == null ? NameOf(path) : ProfileState.ShortName(name), UserName = Plain.Harmless(Text("username")).Trim(),
            Fields = [("digits", $"{codes?["digits"]}"), ("period", $"{codes?["period"]}"), ("algorithm", $"{codes?["algorithm"]}")]
        };
        if (change.IsAccount) return change;
        report = ProfileFile.Review(Library, shared.Config ?? throw new RefusedFile("The configuration of the VPN is not in this file."), folder: null);
        return change with
        {
            Report = report, FileName = Text("config_source_name") is { Length: > 0 } source ? Shown(source) : Path.GetFileName(path),
            // There is never a password or a secret in such a file.
            AsksPassword = true, AsksCode = report.NeedsCode || Text("otp_mode") is "totp" or "ask", Reconnects = (bool?)shared.Profile["auto_reconnect"],
            Fields = [.. change.Fields, ("otp_delivery", Text("otp_delivery")), ("otp_template", Text("otp_template"))]
        };
    }

    /// What somebody has set elsewhere, and would miss here.
    private static IReadOnlyList<string> Unused(JsonObject profile)
    {
        bool Has(string key) => profile[key] switch { JsonArray list => list.Count > 0, JsonValue value => value.ToString() is not ("" or "0" or "false" or "off"), _ => false };
        return [.. new[] { "session_limit_min", "connect_at_login", "health_host", "vpn_routes", "bypass_routes" }.Where(Has)
            .Concat((bool?)profile["set_routes"] == false ? ["set_routes"] : [])];
    }

    /// A profile that comes from somebody else could take in any file of this user, and the server would get it. So a person has to agree.
    private async Task AskForOutside(ImportReport report)
    {
        if (report.Outside.Count == 0) return;
        var files = report.Outside.Select(file => Shown(file.Text)).Distinct().ToList();
        var takes = $"The profile takes {(files.Count == 1 ? "a file" : "files")} from another folder: {string.Join(", ", files)}.";
        if (asked.NoInput || !from.Terminal.CanAsk) throw new CommandProblem("input_required", $"{takes} Import it in a terminal, or put {(files.Count == 1 ? "it" : "them")} beside the profile.");
        Say($"{takes} PassTunnel would use {(files.Count == 1 ? "it" : "them")} with the server.");
        if (!await Confirms("Import it?")) throw new CommandProblem("cancelled", "Nothing was imported.");
    }

    private async Task<bool> Confirms(string question) => (await Typed($"{question} [y/N] ", isShown: true)).Trim().ToLowerInvariant() is "y" or "yes";

    private int Export()
    {
        var profile = Find(asked.Id);
        var path = FullPath(asked.File ?? $"{profile.Id}.passtunnel");
        byte[]? config = null, clean = null, file = null;
        try
        {
            if (!profile.IsAccount) clean = Library.WithoutCredentials(config = store.Config(profile));
            file = Library.WriteShare(profile.Data, clean);
            PrivateFile.Write(path, file);
        }
        catch (CryptographicException) { throw Unreadable(profile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { throw new CommandProblem("file_error", $"“{Shown(path)}” could not be written."); }
        finally { foreach (var part in new[] { config, clean, file }) SecretBytes.Wipe(part); }
        if (asked.Json) WriteJson(new { id = profile.Id, path });
        else
        {
            WriteLine($"Exported to {Shown(path)}");
            if (!profile.IsAccount) Say("Keep it to yourself: the private key of the VPN is in it.");
        }
        return 0;
    }

    // MARK: rm

    private const string NotDeleted = "Nothing was deleted.";

    private async Task<int> Remove()
    {
        var profile = Find(asked.Id);
        if (!asked.Yes)
        {
            if (asked.NoInput || !from.Terminal.CanAsk) throw new CommandProblem("input_required", "Deleting asks for a confirmation. Add --yes to delete without asking.");
            if (!await Confirms($"Delete “{NameOf(profile)}” and its saved password and secret?")) throw new CommandProblem("cancelled", NotDeleted);
        }
        // Nobody has agreed to the end of another one, nor of its connection.
        if (store.IsReplaced(profile)) throw Gone(profile, isReplaced: true, NotDeleted);
        if (!profile.IsAccount) await EndBefore(profile);
        try { store.Delete(profile, new Networks(from.Files), log); }
        catch (ProfileGone e) { throw Gone(profile, e.IsReplaced, NotDeleted); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CommandProblem("file_error", "The profile could not be deleted."); }
        // A try that had begun before that, and that nobody could end any more. From here on nobody can begin one, unless there is a new profile with this id.
        if (!profile.IsAccount && !store.IsReplaced(profile))
            try { await EndBefore(profile); }
            catch (CommandProblem e) { Say(e.Message); }
        await Tell();
        if (asked.Json) WriteJson(new { deleted = true, id = profile.Id });
        else WriteLine($"Deleted “{NameOf(profile)}”.");
        return 0;
    }

    /// Without the service there is no connection. If it does not say, the profile stays: a connection without one is hard to end.
    private async Task EndBefore(StoredProfile profile)
    {
        try { await TunnelStatus.Read(from.Service, from.Time).WaitAsync(from.Cancel); }
        catch (ServiceFailure e) when (e.State is ServiceState.NotInstalled or ServiceState.NotRunning) { return; }
        catch (Exception) when (!from.Cancel.IsCancellationRequested) { /* `End` says why. */ }
        await End([profile]);
    }

    // MARK: secret

    private async Task<int> SaveSecret()
    {
        var profile = Find(asked.Id);
        var isPassword = asked.Field == "password";
        if (!profile.IsAccount && !profile.SignsIn) throw OnlyCertificate(profile);
        if (asked.NoInput) throw new CommandProblem("input_required", "The secret is read from standard input or the terminal, which --no-input does not allow.");
        if (profile.IsProtected) RefuseQuestion();
        var typed = await ReadSecret(isPassword ? $"Password for {NameOf(profile)}: " : $"TOTP secret or otpauth:// link for {NameOf(profile)}: ");
        using var key = isPassword ? null : KeyFrom(typed);
        var (meant, before) = (profile, profile);
        profile = await Save(profile, now =>
        {
            before = now;
            if (!now.IsAccount && !now.SignsIn) throw OnlyCertificate(now);
            // Whoever began to type it for a protected profile does not want it saved without protection.
            bool? seen = meant.IsProtected ? true : null;
            return isPassword ? new() { Password = typed, AsksPassword = false, SeenProtected = seen } : new() { CodeKey = key, AsksCode = false, SeenProtected = seen };
        }, $"save the {(isPassword ? "password" : "TOTP secret")} of {NameOf(profile)}");
        await Tell();
        // What it was before is gone when it comes in here, so this is all that can be said.
        if (isPassword && from.Terminal.HasInput && typed.Contains('?'))
            Say("Windows PowerShell turns letters such as “ğ” or “é” into “?” before a program gets them. If the password has such letters, save it again: “passtunnel help secret” says how.");
        if (asked.Json)
        {
            WriteJson(new { id = profile.Id, saved = true, secret = asked.Field });
            return 0;
        }
        WriteLine($"{(isPassword ? "Password" : "TOTP secret")} saved, {(profile.IsProtected ? "protected by Windows Hello" : "encrypted by Windows for this user")}.");
        if (isPassword ? before.AsksPassword : before.AsksCode) Say($"The {(isPassword ? "password" : "one-time code")} is no longer asked for.");
        // For a person who can compare it. `code` is there for programs.
        if (key != null && from.Terminal.ShowsOutput)
            WriteLine($"Current code: {CodeState.Group(Library.Codes(key.Hex, profile.Codes, from.Time.GetUtcNow()).Current)} (compare it with your authenticator app)");
        return 0;
    }

    private CodeKey KeyFrom(string typed)
    {
        try { return Library.ReadSecret(typed); }
        catch (RefusedInput e) when (e.Kind == "hotp_not_supported") { throw Wrong("This secret makes codes by a counter and not by the time. PassTunnel cannot use it."); }
        catch (Exception e) when (e is RefusedInput or CoreException) { throw Wrong("This is no TOTP secret and no otpauth:// link."); }
    }

    /// From the terminal, or all of the standard input without the end of its last line.
    private async Task<string> ReadSecret(string question)
    {
        string text;
        if (from.Terminal.HasInput)
        {
            var (reading, stopped) = (from.Terminal.ReadInput(), Stopped);
            await Task.WhenAny(reading, stopped);
            from.Cancel.ThrowIfCancellationRequested();
            var input = await reading ?? throw Wrong("The input is too long for a secret.");
            try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(input).TrimStart('\uFEFF').TrimEnd('\r', '\n'); }
            catch (DecoderFallbackException) { throw Wrong("The input is not UTF-8 text."); }
            finally { SecretBytes.Wipe(input); }
            if (text.Any(char.IsControl)) throw Wrong("The input has more than one line, or characters that nobody can type.");
        }
        else if (from.Terminal.CanAsk) text = await Typed(question);
        else throw new CommandProblem("input_required", "The secret has to be typed. Run the command in a terminal, or give it the secret as its input.");
        return text.Length > 0 ? text : throw Wrong("Nothing was entered.");
    }

    // MARK: default

    /// The default profile, if it is still there.
    private string? Standard => DefaultProfile.Read(from.Files) is { } id && store.Find(id) != null ? id : null;

    private int Default()
    {
        if (asked.Id != null)
        {
            var id = Find(asked.Id).Id;
            try { DefaultProfile.Set(from.Files, id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CommandProblem("file_error", "The default profile could not be saved."); }
            if (asked.Json) WriteJson(new { @default = id });
            else WriteLine($"Default profile: {id}");
            return 0;
        }
        var standard = Standard;
        // With the null, which is left out everywhere else.
        if (asked.Json) WriteLine(new JsonObject { ["default"] = standard }.ToJsonString());
        else if (standard != null) WriteLine(standard);
        else Say("No default profile is set.");
        return standard != null ? 0 : 1;
    }
}
