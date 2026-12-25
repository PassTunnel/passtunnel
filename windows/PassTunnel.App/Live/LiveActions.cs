using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// Everything the app needs from outside, so that the checks can give it something else.
public sealed record Surroundings(
    IFiles Files, IProtector Protector, Library Library, IService Service, IDesktop Desktop, IClipboard Clipboard, TimeProvider Time,
    Updater Updater, INetwork Network, ISignInPrograms SignIns);

/// The real app behind the views. Everything runs on the thread of the window.
public sealed class LiveActions : IAppActions, IConnectorEvents
{
    /// The service refuses a larger one (`ConfigPolicy.MaxBytes`). Said here before the user fills in the form.
    private const int MaxProfile = 128 * 1024, MaxFile = 1024 * 1024;

    private const string Repository = "https://github.com/PassTunnel/passtunnel";
    private static readonly TimeSpan CopiedShown = TimeSpan.FromSeconds(1.6), SetupPoll = TimeSpan.FromSeconds(3), MaxReading = TimeSpan.FromSeconds(30);

    private readonly AppState app;
    private readonly IFiles files;
    private readonly Library library;
    private readonly IDesktop desktop;
    private readonly IClipboard clipboard;
    private readonly TimeProvider time;
    private readonly ProfileStore store;
    private readonly Connector connector;
    private readonly Reconnector reconnector;
    private readonly Networks networks;
    private readonly CopiedCode copied;
    private readonly Dictionary<ProfileState, CodeMoment> codes = [];

    /// The code of a saved secret with settings that are not saved.
    private (SecretState Secret, CodeSettings Settings, CodeMoment Code)? tried;
    private readonly Updater updater;
    private Updates? updates;
    private Updating? updating;
    private SilentUpdate? silent;
    private Preferences preferences;
    private bool isLoading, isChecking, isLeaving, wasChecked;
    private long lastCheck;

    private LiveActions(AppState app, Surroundings from)
    {
        this.app = app;
        (files, library, desktop, clipboard, time) = (from.Files, from.Library, from.Desktop, from.Clipboard, from.Time);
        updater = from.Updater;
        preferences = Preferences.Load(files);
        store = new ProfileStore(files, from.Protector, library);
        copied = new CopiedCode(clipboard, time);
        connector = new Connector(
            from.Service, from.SignIns, store, library, new UsedCodes(files, from.Protector, time.GetUtcNow()), files, time, () => preferences.WaitForFreshCode, this,
            () => reconnector!.HasMoved, Conflict);
        reconnector = new Reconnector(connector, store, from.Network, files, time);
        networks = new Networks(files);
        // Of an app that has ended. Nothing goes on by itself after a start.
        ReconnectRecord.Delete(files);
    }

    /// The app with everything it had when it ended. `CheckService` is still to be called.
    public static AppState Start(Surroundings from)
    {
        var app = new AppState(state => new LiveActions(state, from));
        ((LiveActions)app.Actions).Load();
        return app;
    }

    private void Load()
    {
        isLoading = true;
        var settings = app.Settings;
        (settings.WaitForFreshCode, settings.NotifyOnDrop) = (preferences.WaitForFreshCode, preferences.NotifyOnDrop);
        (settings.ClearCodeIndex, settings.ThemeIndex) = (Preferences.ClearCodeChoices.ToList().IndexOf(preferences.ClearCodeSeconds), (int)preferences.Theme);
        (settings.CheckForUpdates, settings.GetsBetas) = (preferences.CheckForUpdates, preferences.GetsBetas(updater.Own));
        settings.InstallsAutomatically = preferences.InstallsAutomatically;
        if (updater.Installer.Updated is { } done) settings.LastUpdated = (done.Version, done.At.ToLocalTime());
        settings.StartWithWindows = desktop.StartsWithWindows;
        updates = new Updates(updater, files, time, settings);
        silent = new SilentUpdate(app, updates, updater, files, desktop, time, Leave);
        updating = new Updating(app, updates, updater, silent, desktop, time, Sessions, EndConnections, Leave);
        settings.PropertyChanged += (_, _) => SaveSettings();
        isLoading = false;

        store.Load();
        app.Damaged = store.Damaged;
        foreach (var stored in store.All) Insert(stored);
        app.ShowProfile();
        Tick();
    }

    private ProfileState Insert(StoredProfile stored)
    {
        var profile = new ProfileState(app, this) { Id = stored.Id, IsAccount = stored.IsAccount, IsAnyConnect = stored.IsAnyConnect };
        Show(stored, profile);
        app.Insert(profile);
        return profile;
    }

    private void Show(StoredProfile stored, ProfileState profile)
    {
        profile.Now = time.GetLocalNow();
        (profile.Name, profile.Server, profile.Transport) = (stored.Name, stored.Server, stored.Transport);
        (profile.FileName, profile.UserName) = (stored.FileName, stored.UserName);
        profile.Target = stored.IsAnyConnect ? stored.Target : null;
        (profile.SignsIn, profile.SendsCodeSeparately) = (stored.SignsIn, stored.SendsCodeSeparately);
        profile.Reconnects = stored.Reconnects;
        (profile.AsksPassword, profile.AsksCode, profile.HasPassword) = (stored.AsksPassword, stored.AsksCode, stored.Password != null);
        profile.HasSecret = stored.CodeSecret != null;
        (profile.LeftOut, profile.Codes) = (stored.LeftOut, stored.Codes);
        (profile.Format, profile.Template) = (library.FormatOf(stored.Template), stored.Template);
        codes.Remove(profile);
        ShowCode(profile);
        if (!profile.IsActive) profile.Connection = store.CanReadSecrets(stored) ? new Connection.None() : new Connection.Failed(new(FailureKind.Unreadable));
    }

    // MARK: time

    /// Several times a second.
    public void Tick()
    {
        foreach (var profile in app.Profiles)
        {
            profile.Now = time.GetLocalNow();
            ShowCode(profile);
        }
        connector.Tick();
        ShowCodeQuestion();
        reconnector.Tick();
        updates?.Tick();
        updating?.Tick();
        silent?.Tick();
        if (app.Dialog is FormState edit) ShowCode(edit.Secret, edit.Profile);
        else if (app.Page is ReviewState review) ShowCode(review.Secret, null);
        if (app.Page is SetupState && time.GetElapsedTime(lastCheck) >= SetupPoll) CheckService();
    }

    /// The secret is only decrypted when a new code begins, and wiped again at once.
    private void ShowCode(ProfileState profile)
    {
        var now = time.GetUtcNow();
        if ((!codes.TryGetValue(profile, out var code) || !IsNow(code, now)) && (code = SavedCode(profile, null, now)) != null) codes[profile] = code;
        profile.Code = code?.ToState(now);
    }

    /// With the saved settings, or with others to try them. Null when there is no secret that can be read.
    private CodeMoment? SavedCode(ProfileState profile, CodeSettings? settings, DateTimeOffset now)
    {
        byte[]? secret = null;
        try
        {
            return store.Find(profile.Id) is { } stored && (secret = store.CodeSecret(stored)) != null
                ? library.Codes(secret, settings ?? stored.Codes, now) : null;
        }
        catch (Exception e) when (e is CryptographicException or RefusedInput or CoreException) { return null; }
        finally { SecretBytes.Wipe(secret); }
    }

    /// Also false when the clock was set back.
    private static bool IsNow(CodeMoment code, DateTimeOffset now) => code.SecondsLeft(now) is var left && left > 0 && left <= code.Period;

    private void ShowCode(SecretState secret, ProfileState? saved)
    {
        var now = time.GetUtcNow();
        if (secret.Key is CodeKey key) secret.Code = library.Codes(key.Hex, secret.Settings, now).ToState(now);
        else if (!secret.IsAdded || saved == null) return;
        else if (secret.Settings == saved.Codes) secret.Code = saved.Code;
        else
        {
            if (tried is not { } last || last.Secret != secret || last.Settings != secret.Settings || !IsNow(last.Code, now))
                tried = SavedCode(saved, secret.Settings, now) is { } code ? (secret, secret.Settings, code) : null;
            secret.Code = tried?.Code.ToState(now);
        }
    }

    public void ShowCode(SecretState secret) => ShowCode(secret, (app.Dialog as FormState)?.Profile);

    // MARK: settings

    private void SaveSettings()
    {
        if (isLoading) return;
        var settings = app.Settings;
        var next = new Preferences(
            settings.WaitForFreshCode, settings.NotifyOnDrop, Preferences.ClearCodeChoices[Math.Clamp(settings.ClearCodeIndex, 0, Preferences.ClearCodeChoices.Count - 1)],
            settings.Theme, settings.CheckForUpdates, settings.GetsBetas == preferences.GetsBetas(updater.Own) ? preferences.Betas : settings.GetsBetas,
            settings.InstallsAutomatically);
        if (next != preferences)
        {
            preferences = next;
            // Without a place to save them, the settings hold until the app ends.
            Try(() => next.Save(files));
        }
        if (settings.StartWithWindows == desktop.StartsWithWindows) return;
        Try(() => desktop.StartsWithWindows = settings.StartWithWindows);
        // The switch shows what Windows has.
        isLoading = true;
        settings.StartWithWindows = desktop.StartsWithWindows;
        isLoading = false;
    }

    private static bool Try(Action action) => Problem(action) == null;

    /// Why it did not work, for the user.
    /// <param name="passesField">The caller has words for each field.</param>
    private static string? Problem(Action action, bool passesField = false)
    {
        try { action(); }
        catch (RefusedInput e) when (passesField && e.Kind == "invalid_field") { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException) { return Texts.CannotSave; }
        catch (Exception e) when (e is RefusedInput or CoreException) { return Texts.CannotSaveText; }
        return null;
    }

    // MARK: adding and changing profiles

    public async void OpenFile(string path)
    {
        if (string.Equals(Path.GetExtension(path), ShareExtension, StringComparison.OrdinalIgnoreCase))
        {
            OpenShare(path);
            return;
        }
        var (report, refusal) = await Read(path);
        if (report == null)
        {
            if (app.Page is not AddState) app.StartAdd();
            (app.Page as AddState)?.Refuse(Path.GetFileName(path), refusal!);
            return;
        }
        var review = new ReviewState(app, this)
        {
            FileName = Path.GetFileName(path), Folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? "", Server = report.Server,
            Transport = report.Transport, Certificates = Certificates(report), Outside = Outside(report), Source = report, SignsIn = report.SignsIn,
            Skipped = Lines([.. report.Skipped, .. report.LeftOut]), SkipsScripts = report.Skipped.Count > 0, SkipsWindowsOptions = report.LeftOut.Count > 0,
            Name = Path.GetFileNameWithoutExtension(path), UserName = report.Username ?? "", Password = report.Password ?? ""
        };
        review.Secret.IsRequired = report.NeedsCode;
        app.ShowReview(review);
    }

    public async void ReplaceFile(EditState edit, string path)
    {
        var (report, refusal) = await Read(path);
        if (app.Dialog != edit)
        {
            report?.Dispose();
            return;
        }
        edit.Problem = refusal == null ? null : string.Format(Texts.CannotAdd, Path.GetFileName(path)) + ". " + refusal;
        if (report == null) return;
        edit.Replace(report, Outside(report));
        (edit.File, edit.FileText, edit.SignsIn) = (Path.GetFileName(path), $"{report.Server} · {report.Transport}", report.SignsIn);
        edit.FileNote = (report.Skipped.Count + report.LeftOut.Count) switch
        {
            0 => null,
            1 => Texts.SkippedOne,
            var count => string.Format(Texts.SkippedMany, count)
        };
        edit.Secret.IsRequired = report.NeedsCode;
    }

    private static IReadOnlyList<ProfileLine> Lines(IEnumerable<ReportLine> lines) =>
        [.. lines.OrderBy(line => line.Line).Select(line => new ProfileLine(line.Line, line.Text))];

    /// What the library found in a file, or why it cannot be used.
    private async Task<(ImportReport?, string?)> Read(string path)
    {
        // Not on this thread: the file can be on a slow network drive, and a hostile one can take the library seconds.
        try { return await Task.Run<(ImportReport?, string?)>(() => ReadNow(path)); }
        catch (RefusedInput e)
        {
            return (null, e.Kind switch
            {
                "ovpn_referenced_file" or "file_error" or "invalid_file" => string.Format(Texts.CannotAddMissing, e.Detail),
                "file_too_large" => string.Format(Texts.CannotAddLarge, MaxProfile / 1024),
                _ => Texts.CannotAddNotOpenVpn
            });
        }
        catch (CoreException e) when (e.Status == CoreStatus.TooLarge) { return (null, string.Format(Texts.CannotAddLarge, MaxProfile / 1024)); }
        catch (CoreException e) when (e.Status == CoreStatus.InvalidUtf8) { return (null, Texts.CannotAddText); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, Texts.CannotAddOpen); }
        catch (Exception e) { return (null, string.Format(Texts.ReasonInternal, e.GetType().Name) + "."); }
    }

    private (ImportReport?, string?) ReadNow(string path)
    {
        var tooLarge = string.Format(Texts.CannotAddLarge, MaxProfile / 1024);
        byte[] config;
        using (var file = File.OpenRead(path))
        {
            if (file.Length > MaxFile) return (null, tooLarge);
            config = SecretBytes.New((int)file.Length);
            file.ReadExactly(config);
        }
        try
        {
            var report = library.Review(config, Path.GetDirectoryName(Path.GetFullPath(path))!);
            string? refusal = null;
            if (report.Servers.Count == 0) refusal = Texts.CannotAddNotOpenVpn;
            else if (report.Blocking.Count > 0 || report.Stored == null)
                refusal = (report.Blocking.Count == 1 ? Texts.CannotAddLinesOne : Texts.CannotAddLinesMany) + "\n" + string.Join('\n', report.Blocking.Select(line =>
                    string.Format(Texts.LineAndReason, line.Line, string.Format(Texts.ReasonBecause, line.Text, line.Reason))));
            else if (report.Stored.Length > MaxProfile) refusal = tooLarge;
            if (refusal == null) return (report, null);
            report.Dispose();
            return (null, refusal);
        }
        finally { SecretBytes.Wipe(config); }
    }

    private static string Certificates(ImportReport report)
    {
        var names = report.Certificates.Select(certificate => certificate.Name switch
        {
            "ca" => Texts.CertificateCa,
            "cert" => Texts.CertificateClient,
            "key" => Texts.CertificateKey,
            "pkcs12" => Texts.CertificateBundle,
            "tls-auth" or "tls-crypt" or "tls-crypt-v2" => Texts.CertificateTls,
            var name => name
        }).Distinct().ToList();
        if (names.Count == 0) return Texts.CertificatesNone;
        var place = report.Outside.Count > 0 ? Texts.CertificatesOutside
            : report.Certificates.Any(certificate => certificate.File != null) ? Texts.CertificatesFolder : Texts.CertificatesInside;
        return string.Format(place, string.Join(", ", names));
    }

    private static OutsideFiles? Outside(ImportReport report) =>
        report.Outside.Count == 0 ? null : new([.. report.Outside.Select(file => file.Text).Distinct()]);

    /// <param name="Wrong">What to say if it is no secret.</param>
    private sealed record Found(string Text, string Wrong);

    public void PasteSecret(SecretState secret)
    {
        string? text = null;
        Find(secret, async stop =>
        {
            text = await Task.Run(() => clipboard.Text);
            if (string.IsNullOrWhiteSpace(text)) text = null;
            // Text alone does not have to wait for a picture that is still being read.
            if (await Task.Run(() => clipboard.HasPicture))
            {
                var link = await Alone(async () =>
                {
                    CopiedPicture? picture;
                    try { picture = clipboard.Picture; }
                    catch (PictureRefused) when (text != null) { return null; }
                    if (picture is { Content: { } content }) return QrCode.Read(content, stop);
                    if (picture is not { Path: { } path }) return null;
                    // Some programs also copy the name of the file.
                    text = null;
                    return await QrCode.ReadFile(path, stop);
                }, stop);
                if (link != null) return new(link, Texts.CodeWithWrongLink);
            }
            return text != null ? new(text, Texts.SecretWrong) : throw new PictureRefused(PictureProblem.Nothing);
        }, Texts.NoCodeInImage,
        // Some programs, such as Excel, also copy a picture of the text.
        () => text);
    }

    public void ReadPicture(SecretState secret, string path) => Find(secret,
        async stop => new(await Alone(() => QrCode.ReadFile(path, stop), stop), Texts.CodeWithWrongLink), Texts.NoCodeInImage);

    public void ScanScreen(SecretState secret) => Find(secret, async stop =>
    {
        await onePicture.WaitAsync(stop);
        try
        {
            var screens = await desktop.TakeScreens(stop);
            return new(await Task.Run(() => QrCode.Read(screens, stop)), Texts.CodeWithWrongLink);
        }
        finally { onePicture.Release(); }
    }, Texts.NoCodeOnScreen);

    /// Pictures are large, so there is one at a time, until the work on it has really ended.
    private readonly SemaphoreSlim onePicture = new(1);

    /// Not on this thread.
    private async Task<T> Alone<T>(Func<Task<T>> read, CancellationToken stop)
    {
        await onePicture.WaitAsync(stop);
        try { return await Task.Run(read); }
        finally { onePicture.Release(); }
    }

    /// <param name="find">Called on this thread, which it does not hold up.</param>
    /// <param name="otherwise">To use when there is no code.</param>
    private async void Find(SecretState secret, Func<CancellationToken, Task<Found>> find, string none, Func<string?>? otherwise = null)
    {
        if (secret.IsReading) return;
        var reading = secret.StartReading();
        string? refusal = null;
        Found? found = null;
        // The file can be on a network drive that does not answer.
        try { found = await find(reading.Token).WaitAsync(MaxReading, time); }
        catch (PictureRefused e) { refusal = Explain(e.Why, none); }
        catch (Exception) { refusal = Texts.ImageUnreadable; }
        // The user went on to something else. Otherwise it ends here, and with it the work, which goes on after the time limit.
        if (!secret.IsStill(reading)) return;
        if (found != null) refusal = Take(secret, found.Text, found.Wrong);
        else if (otherwise?.Invoke() is { } text && Take(secret, text, refusal!) == null) refusal = null;
        if (refusal != null) secret.Refuse(refusal);
    }

    private static string Explain(PictureProblem why, string none) => why switch
    {
        PictureProblem.TooLarge => Texts.ImageTooLarge,
        PictureProblem.NoCode => none,
        PictureProblem.NoLink => Texts.CodeWithoutLink,
        PictureProblem.Export => Texts.CodeOfExport,
        PictureProblem.NotAllowed => Texts.ScreenRefused,
        PictureProblem.Nothing => Texts.SecretNothing,
        _ => Texts.ImageUnreadable
    };

    public void ReadSecret(SecretState secret) => TakeText(secret, secret.Text);

    private void TakeText(SecretState secret, string text)
    {
        if (Take(secret, text, Texts.SecretWrong) is { } refusal) secret.Refuse(refusal);
    }

    /// Null, or why it is not taken: `wrong` for what is no secret.
    private string? Take(SecretState secret, string text, string wrong)
    {
        try
        {
            var key = library.ReadSecret(text);
            var now = time.GetUtcNow();
            secret.Accept(key, library.Codes(key.Hex, key.Settings, now).ToState(now), key.Settings);
            return null;
        }
        catch (RefusedInput e) { return e.Kind == "hotp_not_supported" ? Texts.SecretCounter : wrong; }
        catch (CoreException) { return wrong; }
    }

    private static CodeSettings? Codes(SecretState secret) => secret.IsAdded ? secret.Settings : null;

    public ProfileState? Add(ReviewState review)
    {
        if (review.Source is not ImportReport report) return null;
        StoredProfile? stored = null;
        review.Problem = Problem(() => stored = store.Add(new ProfileChange
        {
            Name = review.Name.Trim(), UserName = review.UserName.Trim(), Report = report, FileName = review.FileName,
            Password = review.Password, CodeKey = review.Secret.Key as CodeKey, Codes = Codes(review.Secret), Format = (CodeFormat)review.FormatIndex,
            AsksPassword = review.AsksPassword, AsksCode = review.AsksCode
        }));
        return review.Problem == null ? Insert(stored!) : null;
    }

    /// Null keeps what there is.
    private static CodeFormat? Chosen(CodeFormat format) => format == CodeFormat.Custom ? null : format;

    public bool Save(EditState edit)
    {
        var profile = edit.Profile;
        StoredProfile? stored = null;
        edit.Problem = Problem(() => stored = store.Change(profile.Id, new ProfileChange
        {
            Name = edit.Name.Trim(), UserName = edit.UserName.Trim(), Report = edit.Source as ImportReport, FileName = edit.File,
            Password = edit.Password, CodeKey = edit.Secret.Key as CodeKey, Codes = Codes(edit.Secret), RemovesCode = edit.Secret.IsRemoved,
            Format = Chosen((CodeFormat)edit.FormatIndex), AsksPassword = edit.AsksPassword, AsksCode = edit.AsksCode,
            Reconnects = edit.Reconnects
        }));
        if (edit.Problem != null) return false;
        if (!stored!.Reconnects) reconnector.Cancel(profile);
        // With another file it can be another VPN.
        if (edit.Source != null) networks.Forget(profile.Id);
        Show(stored!, profile);
        return true;
    }

    public ProfileState? Save(AccountState edit)
    {
        var change = new ProfileChange
        {
            IsAccount = true, Name = edit.Name.Trim(), UserName = edit.UserName.Trim(), Password = edit.Password, RemovesPassword = edit.RemovesPassword && edit.Password.Length == 0,
            CodeKey = edit.Secret.Key as CodeKey, Codes = Codes(edit.Secret), RemovesCode = edit.Secret.IsRemoved
        };
        StoredProfile? stored = null;
        edit.Problem = Problem(() => stored = edit.Profile is { } old ? store.Change(old.Id, change) : store.Add(change));
        if (edit.Problem != null) return null;
        if (edit.Profile is not { } profile) return Insert(stored!);
        Show(stored!, profile);
        return profile;
    }

    // MARK: Cisco AnyConnect

    private const string ShareExtension = ".passtunnel";

    /// A shared profile, from this app or from a Mac.
    private async void OpenShare(string path)
    {
        var (profile, refusal) = await ReadShare(path);
        if (profile == null)
        {
            if (app.Page is not AddState) app.StartAdd();
            (app.Page as AddState)?.Refuse(Path.GetFileName(path), refusal!);
            return;
        }
        var data = new StoredProfile("", profile, "", "", null, null, null, []);
        var form = new AnyConnectState(null, FieldsOf(data), app, this)
        {
            Source = profile, From = string.Format(Texts.ShareFrom, Path.GetFileName(path)), Notes = NotesOf(data), Name = ProfileState.ShortName(data.Name.Length > 0 ? data.Name : Path.GetFileNameWithoutExtension(path)),
            AsksPassword = data.AsksPassword, AsksCode = (string?)profile["otp_mode"] == "ask"
        };
        form.Secret.IsRequired = data.HasCodes;
        form.Reconnects = (bool?)profile["auto_reconnect"] == true;
        app.Dialog = form;
    }

    private async Task<(System.Text.Json.Nodes.JsonObject?, string?)> ReadShare(string path)
    {
        try
        {
            // Not on this thread: the file can be on a slow network drive.
            var profile = await Task.Run(() =>
            {
                using var file = File.OpenRead(path);
                if (file.Length > MaxFile) return null;
                var content = new byte[file.Length];
                file.ReadExactly(content);
                return library.ReadShare(new System.Text.UTF8Encoding(false, true).GetString(content));
            });
            if (profile == null) return (null, Texts.CannotAddShare);
            return (string?)profile["type"] switch
            {
                "anyconnect" => (profile, null),
                "openvpn" => (null, Texts.CannotAddShareOpenVpn),
                "code" => (null, Texts.CannotAddShareAccount),
                _ => (null, Texts.CannotAddShareType)
            };
        }
        catch (RefusedInput e) when (e.Kind == "unsupported_profile_type") { return (null, Texts.CannotAddShareType); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, Texts.CannotAddOpen); }
        catch (Exception) { return (null, Texts.CannotAddShare); }
    }

    private AnyConnectFields FieldsOf(StoredProfile stored) =>
        new(library.ServerText(stored.Host, stored.Port, stored.UserGroup), stored.Group, stored.Pin, stored.TlsOnly, stored.SendsCodeSeparately, library.FormatOf(stored.Template), stored.Template);

    private static IReadOnlyList<string> NotesOf(StoredProfile stored) =>
    [
        .. stored.HasClientCertificate ? [Texts.NoteClientCertificate] : Array.Empty<string>(), .. stored.SetsDns ? [] : new[] { Texts.NoteOwnDns },
        .. stored.SetsRoutes ? [] : new[] { Texts.NoteOwnRoutes }
    ];

    public FormState Edit(ProfileState profile)
    {
        var stored = store.Find(profile.Id)!;
        return new AnyConnectState(profile, FieldsOf(stored), app, this) { Notes = NotesOf(stored) };
    }

    public ProfileState? Save(AnyConnectState edit)
    {
        var old = edit.Profile is { } known ? store.Find(known.Id) : null;
        if (library.ServerProblem(edit.Server) is { } wrong || library.Server(edit.Server) is not { } server)
        {
            edit.Problem = ServerProblem(library.ServerProblem(edit.Server));
            return null;
        }
        if ((edit.Problem = HostNames.Problem(server.Host)) != null) return null;
        // Only another way to write the same name.
        if (old != null && string.Equals(old.Host, server.Host, StringComparison.OrdinalIgnoreCase)) server.Host = old.Host;
        var change = new ProfileChange
        {
            Name = edit.Name.Trim(), UserName = edit.UserName.Trim(), Password = edit.Password, CodeKey = edit.Secret.Key as CodeKey, Codes = Codes(edit.Secret),
            RemovesCode = edit.Secret.IsRemoved, Format = edit.SendsCodeSeparately ? null : Chosen(edit.Format),
            AsksPassword = edit.AsksPassword, AsksCode = edit.AsksCode, Reconnects = edit.Reconnects,
            AnyConnect = new(server.Host, server.Port, server.UserGroup, edit.Group.Trim(), edit.Pin.Trim(), edit.TlsOnly, edit.SendsCodeSeparately, edit.Source as System.Text.Json.Nodes.JsonObject)
        };
        var stored = Store(change, old, problem => edit.Problem = problem);
        if (stored == null) return null;
        if (edit.Profile is not { } profile) return Insert(stored);
        Changed(profile, old!, stored);
        return profile;
    }

    /// Null when it could not be saved.
    private StoredProfile? Store(ProfileChange change, StoredProfile? old, Action<string?> say)
    {
        StoredProfile? stored = null;
        try { say(Problem(() => stored = old == null ? store.Add(change) : store.Change(old.Id, change), passesField: true)); }
        catch (RefusedInput e)
        {
            say(e.Detail switch
            {
                "authgroup" => Texts.GroupWrong,
                "username" => Texts.UserNameWrong,
                "server_cert" => Texts.PinWrong,
                "host" => Texts.ServerHost,
                "port" => Texts.ServerPort,
                "usergroup" => Texts.ServerPath,
                _ => Texts.CannotSaveText
            });
        }
        return stored;
    }

    private void Changed(ProfileState profile, StoredProfile old, StoredProfile stored)
    {
        if (!stored.Reconnects) reconnector.Cancel(profile);
        // Another server or another group can have other networks.
        if (!old.Target.IsSameNetworkAs(stored.Target)) networks.Forget(profile.Id);
        Show(stored, profile);
        // What "What the server receives" shows. A new secret is another array.
        if ((old.UserName, old.Delivery, old.Template, old.AsksCode, old.Codes) != (stored.UserName, stored.Delivery, stored.Template, stored.AsksCode, stored.Codes) || old.CodeSecret != stored.CodeSecret)
            connector.Edited(profile);
    }

    private static string? ServerProblem(string? problem) => problem switch
    {
        "empty" => Texts.ServerEmpty,
        "scheme" => Texts.ServerScheme,
        "user_info" => Texts.ServerUser,
        "query_or_fragment" => Texts.ServerQuery,
        "percent_escape" => Texts.ServerPercent,
        "port" => Texts.ServerPort,
        "group" => Texts.ServerPath,
        _ => Texts.ServerHost
    };

    public async void Share(ProfileState profile, string path)
    {
        if (store.Find(profile.Id) is not { } stored) return;
        profile.Shared = null;
        try
        {
            var file = library.WriteShare(stored.Data);
            await Task.Run(() => File.WriteAllText(path, file, new System.Text.UTF8Encoding(false)));
            profile.Shared = string.Format(Texts.Shared, Path.GetFileName(path));
        }
        catch (Exception) { profile.Shared = Texts.ShareFailed; }
    }

    /// Changes only what the sign-in at this server is about. The rest stays as it is saved.
    private string? ChangeServer(ProfileState profile, StoredProfile stored, string group, string pin)
    {
        string? problem = null;
        var next = Store(new ProfileChange
        {
            Name = stored.Name, UserName = stored.UserName,
            AnyConnect = new(stored.Host, stored.Port, stored.UserGroup, group, pin, stored.TlsOnly, stored.SendsCodeSeparately)
        }, stored, text => problem = text);
        if (next != null) Changed(profile, stored, next);
        return problem;
    }

    public string? Trust(ProfileState profile, TrustOffer offer)
    {
        if (store.Find(profile.Id) is not { } stored || !stored.Target.IsSameAs(offer.Target)) return Texts.TrustStale;
        var problem = ChangeServer(profile, stored, stored.Group, offer.Pin);
        if (problem == null)
        {
            profile.Log(time.GetLocalNow(), Texts.ActivityTrusted, Tone.Good);
            if (!profile.IsActive) profile.Connection = new Connection.None();
        }
        return problem;
    }

    public string? UseGroup(ProfileState profile, GroupOffer offer, string group) =>
        store.Find(profile.Id) is { } stored && stored.Target.IsSameAs(offer.Target) ? ChangeServer(profile, stored, group, stored.Pin) : Texts.TrustStale;

    /// A question that waits until the dialog that is open now is closed: what was typed into that must not get lost.
    private CodeQuestion? nextQuestion;

    private void ShowCodeQuestion()
    {
        if (nextQuestion is not { } question || app.Dialog != null) return;
        nextQuestion = null;
        app.Dialog = question;
        desktop.ShowWindow();
    }

    async Task<string?> IConnectorEvents.AskCode(ProfileState profile, CodeRequest request, CancellationToken gone)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var question = new CodeQuestion(profile, request, answer.SetResult);
        using var end = gone.Register(() =>
        {
            question.Forget();
            if (nextQuestion == question) nextQuestion = null;
            if (app.Dialog == question) app.Dialog = null;
        });
        nextQuestion = question;
        ShowCodeQuestion();
        return await answer.Task;
    }

    public async void Delete(ProfileState profile, string? held)
    {
        if (IsOther(profile, held))
        {
            app.Dialog = new DeleteQuestion(profile, app, this);
            return;
        }
        reconnector.End(profile);
        // While it may still be connected it stays, so that the user can try again.
        if (!await connector.Stop(profile) || connector.Has(profile)) return;
        if (!Try(() => store.Delete(profile.Id)))
        {
            profile.Connection = new Connection.Failed(new(FailureKind.Other, Reason: Texts.CannotSave));
            return;
        }
        codes.Remove(profile);
        networks.Forget(profile.Id);
        SignInRecord.Put(files, profile.Id, null);
        app.Remove(profile);
    }

    // MARK: copying

    public void CopyCode(ProfileState profile)
    {
        if (profile.Code is { } code) Copy(code.Current, isCopied => profile.CodeCopied = isCopied);
    }

    /// No secret, but it says who the user is, so it is treated like one, as on the Mac.
    public void CopyUserName(ProfileState profile)
    {
        if (profile.UserName.Length > 0) Copy(profile.UserName, isCopied => profile.UserNameCopied = isCopied);
    }

    public void CopyPassword(ProfileState profile)
    {
        if (store.Find(profile.Id) is not { } stored) return;
        byte[]? password = null;
        try
        {
            if ((password = store.Password(stored)) != null)
                Copy(System.Text.Encoding.UTF8.GetString(password), isCopied => profile.PasswordAloneCopied = isCopied);
        }
        catch (CryptographicException) { profile.Connection = new Connection.Failed(new(FailureKind.Unreadable)); }
        finally { SecretBytes.Wipe(password); }
    }

    public void CopyPasswordAndCode(ProfileState profile)
    {
        if (profile.Code is not { } code || store.Find(profile.Id) is not { } stored) return;
        byte[]? password = null, both = null;
        try
        {
            if ((password = store.Password(stored)) == null) return;
            // For a page or program with one field, also when the VPN has two.
            both = library.Compose(password, code.Current, "combined", stored.Template);
            Copy(System.Text.Encoding.UTF8.GetString(both), isCopied => profile.PasswordCopied = isCopied);
        }
        catch (Exception e) when (e is CryptographicException or RefusedInput or CoreException) { profile.Connection = new Connection.Failed(new(FailureKind.Unreadable)); }
        finally
        {
            SecretBytes.Wipe(password);
            SecretBytes.Wipe(both);
        }
    }

    private void Copy(string secret, Action<bool> show)
    {
        if (copied.Copy(secret, TimeSpan.FromSeconds(preferences.ClearCodeSeconds))) ShowCopied(show);
    }

    public void CopyDetails(ProfileState profile)
    {
        if (profile.Connection is Connection.Failed failed
            // What the server says is in it, and that is not for the history or the cloud.
            && clipboard.Put(FailureDetails.Text(profile, failed.Failure, app.Settings.VersionText), isSecret: true) != null)
            ShowCopied(isCopied => profile.DetailsCopied = isCopied);
    }

    public void CopyCommand(SetupState setup)
    {
        if (setup.CommandText is { } command && clipboard.Put(command, isSecret: false) != null) ShowCopied(isCopied => setup.CommandCopied = isCopied);
    }

    private async void ShowCopied(Action<bool> show)
    {
        show(true);
        await Task.Delay(CopiedShown, time);
        show(false);
    }

    // MARK: connecting

    public void Connect(ProfileState profile, string? password = null, string? code = null, IReadOnlyList<(ProfileState Other, string? Held)>? instead = null)
    {
        if (isLeaving) return;
        reconnector.End(profile);
        connector.Connect(profile, password, code, instead);
    }

    public void Disconnect(ProfileState profile)
    {
        reconnector.End(profile);
        _ = connector.Stop(profile);
    }

    public string? HeldBy(ProfileState profile) => connector.HeldBy(profile);

    /// Whether there is a connection of this profile that a question was not about.
    private bool IsOther(ProfileState profile, string? held) => profile.HoldsConnection && held != HeldBy(profile);

    public IReadOnlyList<Overlap> OverlapsOf(ProfileState profile)
    {
        var others = app.Connections.Where(other => other != profile).Select(other => (Other: other, Tunnel: TunnelOf(other))).Where(other => other.Tunnel != null).ToList();
        var found = Compare(profile, [.. others.Select(other => (other.Other.Id, other.Tunnel!, other.Other.IsUp ? other.Other.NotSet : null))]).Zip(others, (overlap, other) => overlap.With(other.Other, HeldBy(other.Other))).Where(overlap => !overlap.IsEmpty).ToList();
        if (!profile.IsAnyConnect) return found;
        // Whatever they have: only one of them can be there, also while the other only signs in or waits to be made again.
        var rivals = app.Connections.Where(other => other != profile && other.IsAnyConnect).ToList();
        return [.. rivals.Select(other => new Overlap(other, [], [], Held: HeldBy(other), IsOnlyOne: true)), .. found.Where(overlap => !rivals.Contains(overlap.Other))];
    }

    /// What the profile would take that each of these tunnels has, in their order.
    /// <param name="tunnels">Each with what the service has left out. Null for one that is not up: what that gets is decided when it comes.</param>
    private IReadOnlyList<TunnelOverlap> Compare(ProfileState profile, IReadOnlyList<(string? Profile, TunnelInfo Tunnel, IReadOnlyList<string>? LeftOut)> tunnels)
    {
        if (tunnels.Count == 0 || store.Find(profile.Id) is not { IsAccount: false } stored) return [];
        byte[]? config = null;
        try
        {
            config = store.ServerLines(stored);
            var last = networks.Find(profile.Id);
            return [.. tunnels.Select(other => Compare(config, last, other.Profile, other.Tunnel, other.LeftOut))];
        }
        // Nothing to ask about then. The connect says what is wrong with the profile.
        catch (Exception e) when (e is CryptographicException or RefusedInput or CoreException or InvalidDataException or System.Text.Json.JsonException) { return []; }
        finally { SecretBytes.Wipe(config); }
    }

    private TunnelOverlap Compare(byte[] config, Networks.Last? last, string? other, TunnelInfo tunnel, IReadOnlyList<string>? leftOut)
    {
        // Its own lines say what goes past it, if the service did not leave that out.
        byte[]? otherConfig = null;
        try
        {
            try { otherConfig = leftOut != null && other != null && store.Find(other) is { IsAccount: false } stored ? store.ServerLines(stored) : null; }
            catch (Exception e) when (e is CryptographicException or InvalidDataException) { }
            return library.Overlap(config, last?.Tunnel, last is { IsWhole: false }, tunnel, leftOut ?? [], otherConfig);
        }
        finally { SecretBytes.Wipe(otherConfig); }
    }

    /// What the connection of a profile has, or had the last time if it is not up now: one that is about to come up takes that again.
    private TunnelInfo? TunnelOf(ProfileState profile) => profile.Up is { Routes: { } routes, DnsServers: { } servers } up
        ? new(up.Address, [.. routes], [.. servers], [.. up.DnsDomains], up.Excluded is { } excluded ? [.. excluded] : null) : networks.Find(profile.Id)?.Tunnel;

    /// For a connect that nobody can be asked about any more. From what the service has just said: another program can have connected too.
    private Failure? Conflict(ProfileState profile, Reply reply, IReadOnlyCollection<(ProfileState Other, string? Held)> ending)
    {
        var sessions = reply.Sessions!.Where(session => !ending.Any(end => end.Other.Id == session.ProfileId && end.Held == session.SessionId)).ToList();
        // An older service does not say it, and then it is only known after the sign-in.
        if (profile.IsAnyConnect && reply.AnyConnectProblem is { } problem) return Failures.NoAdapter(problem);
        if (profile.IsAnyConnect && sessions.Select(session => app.Profiles.FirstOrDefault(known => known.Id == session.ProfileId)).FirstOrDefault(known => known is { IsAnyConnect: true } && known != profile) is { } rival)
            return Failures.OneAnyConnect(rival.Name);
        // The service would only say so after the sign-in. (For OpenVPN it says it before anything is sent.) Those that this app is just making count too, but
        // not one that still looks whether it can: it finds that this one goes first.
        if (profile.IsAnyConnect && sessions.Count(session => session.ProfileId != profile.Id)
            + app.Connections.Count(other => other is { IsUp: false, IsDisconnecting: false, HoldsConnection: true } && other != profile && !connector.IsLooking(other) && !ending.Any(end => end.Other == other) && reply.Sessions!.All(session => session.ProfileId != other.Id)) >= Connector.MaxConnections)
            return Failures.TooMany();
        var others = sessions.Where(session => session is { Code: "connected", Tunnel: not null } && session.ProfileId != profile.Id).ToList();
        foreach (var (overlap, other) in Compare(profile, [.. others.Select(session => (session.ProfileId, session.Tunnel!, (IReadOnlyList<string>?)(session.LeftOut ?? [])))]).Zip(others))
        {
            var name = app.Profiles.FirstOrDefault(known => known.Id == other.ProfileId)?.Name;
            if (overlap.AddressNetwork != null) return Failures.SameNetwork(name);
            if (overlap.TrafficConflict) return Failures.BothTakeAllTraffic(name);
        }
        return null;
    }

    /// Whether the service can be used. Also finds a connection that was up before the app started.
    public async void CheckService()
    {
        if (isChecking) return;
        (isChecking, lastCheck) = (true, time.GetTimestamp());
        try
        {
            ServiceState state;
            bool isOld;
            do (state, _, isOld) = await connector.Check();
            while (isOld);
            app.Settings.Service = state;
            if (state != ServiceState.Ready)
            {
                // At the start, but not over what the user is doing by now.
                if (!wasChecked && app is { Dialog: null, Page: ProfileState or AddState } || app.Page is SetupState shown && shown.Problem != state) app.ShowSetup(state);
            }
            else if (app.Page is SetupState) app.ShowProfile();
            wasChecked = true;
        }
        finally { isChecking = false; }
    }

    void IConnectorEvents.Seen(Reply reply)
    {
        var strangers = new List<Stranger>();
        foreach (var session in reply.Sessions!)
        {
            if (app.Profiles.FirstOrDefault(p => p.IsVpn && p.Id == session.ProfileId) is not { } profile)
            {
                if (session.SessionId is not { } name) continue;
                // Its profile was deleted, and nobody can want it any more.
                if (connector.IsOwn(name)) _ = connector.Clear(name);
                else strangers.Add(new(name, session switch
                {
                    { ProfileId: { } id, Tunnel.Address: { } address } => $"{id} ({address})",
                    _ => session.ProfileId ?? session.Tunnel?.Address ?? Texts.Connecting
                }));
            }
            else if (!connector.Has(profile))
            {
                reconnector.End(profile);
                reconnector.Adopted(profile, connector.Adopt(profile, session));
            }
        }
        app.Strangers = strangers;
        foreach (var profile in app.Profiles.Where(profile => profile.Connection is Connection.Reconnecting))
            if (connector.Meanwhile(profile, reply) is { } news) ((IConnectorEvents)this).Failed(profile, news, wasUp: false);
    }

    public async void Disconnect(IReadOnlyList<Stranger> strangers)
    {
        await Task.WhenAll(strangers.Select(stranger => connector.Clear(stranger.Session)));
        // What is still there stays on the screen.
        await connector.Check();
    }

    void IConnectorEvents.ServiceSeen(ServiceState state)
    {
        app.Settings.Service = state;
        if (state != ServiceState.Ready) app.Strangers = [];
    }

    /// The ends that were told last, and whether the network had just changed when each was told first.
    private Dictionary<string, (SessionEnd End, bool HasMoved)> ended = [];

    void IConnectorEvents.Ended(IReadOnlyCollection<SessionEnd> last)
    {
        ended = last.ToDictionary(end => end.ProfileId, end => ended.TryGetValue(end.ProfileId, out var before) && before.End == end ? before : (end, reconnector.HasMoved));
        foreach (var profile in app.Profiles)
            profile.LastEnd = profile.IsVpn && ended.TryGetValue(profile.Id, out var mine) ? Failures.Explain(mine.End, mine.HasMoved) : null;
    }

    void IConnectorEvents.CameUp(ProfileState profile, TunnelInfo? tunnel)
    {
        // With another server or group in the profile by now, these are not what the next connect gets. Nor if nobody knows whom this one is with.
        var isItsOwn = !profile.IsAnyConnect || profile.InUse is { } now && profile.Target is { } next && now.IsSameNetworkAs(next);
        if (tunnel != null && isItsOwn) networks.Remember(profile.Id, tunnel, isWhole: profile.NotSet.Count == 0);
        // After a drop nobody clicked. Then the setting alone decides, also while the window is hidden.
        var tells = reconnector.CameUp(profile) ? preferences.NotifyOnDrop : !desktop.IsWindowVisible;
        // One that is found while the server does not answer is not what "Connected" says.
        if (tells && profile.Up is { IsBroken: false }) desktop.Notify(Notice.Connected(profile));
    }

    void IConnectorEvents.Postponed(ProfileState profile) => reconnector.Postponed(profile);

    /// As one that is found at the start: it is shown and not made again.
    void IConnectorEvents.Replaced(ProfileState profile) => reconnector.End(profile);

    void IConnectorEvents.Ends(ProfileState profile) => reconnector.End(profile);

    void IConnectorEvents.AskAgain(ProfileState profile)
    {
        if (!isLeaving) app.Connect(profile);
    }

    void IConnectorEvents.Failed(ProfileState profile, Failure failure, bool wasUp)
    {
        switch (reconnector.After(profile, failure, wasUp))
        {
            case Followed.Waits:
                // Once for each drop, not for each try.
                if (wasUp && preferences.NotifyOnDrop) desktop.Notify(Notice.Reconnecting(profile));
                return;
            case Followed.GaveUp:
                if (preferences.NotifyOnDrop) desktop.Notify(Notice.NotReconnected(profile));
                return;
        }
        if (wasUp)
        {
            if (preferences.NotifyOnDrop)
                desktop.Notify(failure.Kind == FailureKind.SignInExpired ? Notice.SignInExpired(profile) : Notice.Dropped(profile));
        }
        else if (!desktop.IsWindowVisible) desktop.Notify(Notice.Failed(profile));
        // The user has just clicked, and one more click is all that is missing.
        else if (failure is { Kind: FailureKind.GroupNeeded, Groups: { Names.Count: > 0 } groups } && app.Dialog == null && store.Find(profile.Id)?.Target.IsSameAs(groups.Target) == true)
            app.Dialog = new GroupQuestion(profile, groups, this);
    }

    // MARK: the app itself

    public void CheckForUpdates()
    {
        app.Settings.Problem = null;
        updates?.Check();
    }

    public void InstallUpdate() => updating?.Start();
    public void CancelUpdate() => updating?.Cancel();

    /// `passtunnel update` waits for this app to end.
    public void LeaveForUpdate() => updating?.Follow();

    /// The user has agreed to the end of these connections. Whatever has come since goes on.
    private async Task<bool> EndConnections(IReadOnlyDictionary<ProfileState, string?> sessions)
    {
        foreach (var (profile, session) in sessions)
            if (session == null) reconnector.Cancel(profile);
            else reconnector.End(profile);
        var meant = sessions.Where(session => session.Value != null).ToDictionary(session => session.Key, session => session.Value!);
        var stillUp = await connector.StopAll(meant.Keys, meant);
        // One of them can have ended by itself just before. That is as good, unless there is another one of that profile by now.
        return stillUp.Count == 0 && !meant.Keys.Any(connector.Has);
    }

    /// What the service calls the connection of each profile. One of them can have ended and been made again since the app has looked.
    private async Task<IReadOnlyDictionary<string, string>> Sessions() =>
        (await connector.Check()).Reply?.Sessions?.Where(session => session is { ProfileId: not null, SessionId: not null })
            .ToDictionary(session => session.ProfileId!, session => session.SessionId!) ?? [];

    public void OpenDateAndTime() => desktop.Open("ms-settings:dateandtime");

    public void OpenPage(AppPage page) => desktop.Open(page switch
    {
        AppPage.Licenses => Repository + "/blob/main/THIRD_PARTY_NOTICES.md",
        // Made here from the number alone, never from what GitHub answered.
        AppPage.NewVersion => $"{Repository}/releases/tag/v{app.Settings.NewVersion}",
        AppPage.Privacy => "https://passtunnel.github.io/privacy/",
        _ => Repository
    });

    public void ShowWindow() => desktop.ShowWindow();

    public void Quit()
    {
        // A wait for the next try is nothing to ask about: there is no connection.
        if (app.Connections.Any(profile => profile.HoldsConnection)) AskToQuit();
        else Leave();
    }

    private void AskToQuit()
    {
        var profiles = app.Connections.Where(profile => profile.HoldsConnection).ToList();
        app.Dialog = new QuitQuestion(profiles, app, this, profiles.ToDictionary(profile => profile, HeldBy));
        desktop.ShowWindow();
    }

    /// Whether there is a connection that the question did not name: one that has come since, also of the same profile.
    private bool HasOther(QuitQuestion question) =>
        app.Connections.Any(profile => IsOther(profile, question.Held.GetValueOrDefault(profile)));

    public async void DisconnectAndQuit(QuitQuestion question)
    {
        if (HasOther(question))
        {
            AskToQuit();
            return;
        }
        // The user has seen that it may stay connected.
        if (!question.HasFailed)
        {
            question.IsDisconnecting = true;
            // Also what was only about to be made again by itself.
            reconnector.CancelAll();
            var stillUp = await connector.StopAll(question.Held.Keys);
            question.IsDisconnecting = false;
            // Cancelled in the meantime.
            if (app.Dialog != question) return;
            question.StillUp = stillUp;
            if (question.HasFailed) return;
            if (HasOther(question))
            {
                AskToQuit();
                return;
            }
        }
        Leave();
    }

    /// The user signs out, restarts the PC or updates the app. It can still go on if something else keeps Windows from it.
    public void WindowsEnds()
    {
        copied.Clear();
        reconnector.WindowsEnds();
    }

    public void FallsAsleep() => reconnector.FallsAsleep();
    public void WokeUp() => reconnector.WokeUp();

    private async void Leave()
    {
        if (isLeaving) return;
        isLeaving = true;
        reconnector.CancelAll();
        await copied.ClearAtTheEnd();
        desktop.Exit();
    }
}
