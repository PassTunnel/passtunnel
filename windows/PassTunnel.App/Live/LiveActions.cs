using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// Everything the app needs from outside, so that the checks can give it something else.
public sealed record Surroundings(
    IFiles Files, IProtector Protector, Library Library, IService Service, IDesktop Desktop, IClipboard Clipboard, TimeProvider Time,
    Updater Updater, INetwork Network, IHello Hello);

/// The real app behind the views. Everything runs on the thread of the window.
public sealed class LiveActions : IAppActions, IConnectorEvents
{
    private const string Repository = "https://github.com/PassTunnel/passtunnel";
    private static readonly TimeSpan CopiedShown = TimeSpan.FromSeconds(1.6), SetupPoll = TimeSpan.FromSeconds(3), MaxReading = TimeSpan.FromSeconds(30),
        /// After the user has confirmed, for the page of this profile alone. A connect asks again.
        Shown = TimeSpan.FromMinutes(1);

    private readonly AppState app;
    private readonly IFiles files;
    private readonly Library library;
    private readonly IDesktop desktop;
    private readonly IClipboard clipboard;
    private readonly TimeProvider time;
    private readonly IProtector protector;
    private readonly IHello hello;
    private readonly ProfileStore store;
    private readonly Confirmation confirmation;
    private readonly Connector connector;
    private readonly Reconnector reconnector;
    private readonly Networks networks;
    private readonly Comparison comparison;
    private readonly ActivityLog log;
    private readonly CopiedCode copied;
    private readonly Dictionary<ProfileState, CodeMoment> codes = [];

    /// Of protected profiles whose code is on the screen, with the time of the answer. And the questions for that.
    private readonly Dictionary<ProfileState, (KeptSecrets Secrets, long At)> opened = [];
    private readonly Dictionary<ProfileState, CancellationTokenSource> questions = [];

    /// What each profile is shown from, and those that are about to go.
    private readonly Dictionary<ProfileState, StoredProfile> shown = [];
    private readonly HashSet<ProfileState> leaving = [];

    /// The code of a saved secret with settings that are not saved.
    private (SecretState Secret, CodeSettings Settings, CodeMoment Code)? tried;
    private readonly Updater updater;
    private Updates? updates;
    private Updating? updating;
    private SilentUpdate? silent;
    private Preferences preferences;
    private bool isLoading, isChecking, checksAgain, isLeaving, wasChecked;
    private long lastCheck;

    private LiveActions(AppState app, Surroundings from)
    {
        this.app = app;
        (files, library, desktop, clipboard, time, protector, hello) = (from.Files, from.Library, from.Desktop, from.Clipboard, from.Time, from.Protector, from.Hello);
        updater = from.Updater;
        preferences = Preferences.Load(files);
        store = new ProfileStore(files, protector, library);
        confirmation = new Confirmation(hello, store);
        copied = new CopiedCode(clipboard, time);
        log = new ActivityLog(files, time);
        connector = new Connector(
            from.Service, store, library, new UsedCodes(files, protector, time), files, time, () => preferences.WaitForFreshCode, this,
            () => reconnector!.HasMoved, (profile, reply) => comparison!.Conflict(profile.Id, reply), log, confirmation.Open);
        reconnector = new Reconnector(
            connector, store, from.Network, files, time, log, protector, (profile, failure) => ((IConnectorEvents)this).Failed(profile, failure, wasUp: false));
        networks = new Networks(files);
        comparison = new Comparison(store, library, networks);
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
        var profile = new ProfileState(app, this) { Id = stored.Id, IsAccount = stored.IsAccount };
        Show(stored, profile);
        app.Insert(profile);
        return profile;
    }

    private void Show(StoredProfile stored, ProfileState profile)
    {
        shown[profile] = stored;
        profile.Now = time.GetLocalNow();
        (profile.Name, profile.Server, profile.Transport) = (stored.Name, stored.Server, stored.Transport);
        (profile.FileName, profile.UserName) = (stored.FileName, stored.UserName);
        (profile.SignsIn, profile.SendsCodeSeparately) = (stored.SignsIn, stored.SendsCodeSeparately);
        profile.Reconnects = stored.Reconnects;
        (profile.AsksPassword, profile.AsksCode, profile.HasPassword) = (stored.AsksPassword, stored.AsksCode, stored.Password != null);
        (profile.HasSecret, profile.IsProtected) = (stored.CodeSecret != null, stored.IsProtected);
        Hide(profile);
        reconnector.Changed(profile);
        (profile.LeftOut, profile.Codes) = (stored.LeftOut, stored.Codes);
        profile.Format = Enum.GetValues<CodeFormat>().FirstOrDefault(format => library.Template(format) == stored.Template);
        codes.Remove(profile);
        UpdateCode(profile);
        if (!profile.IsActive) profile.Connection = store.CanReadSecrets(stored) ? new Connection.None() : new Connection.Failed(new(FailureKind.Unreadable));
    }

    /// The command line adds, changes and deletes profiles too.
    private void ReadProfiles()
    {
        try { store.Load(); }
        // Then at the next opportunity.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (!store.Damaged.SequenceEqual(app.Damaged)) app.Damaged = store.Damaged;
        var wasEmpty = app.IsEmpty;
        foreach (var profile in app.Profiles.ToList())
            if (store.Find(profile.Id) is not { } stored || stored.IsAccount != profile.IsAccount) Leave(profile);
            else if (!ReferenceEquals(shown[profile], stored)) Change(profile, stored);
        foreach (var stored in store.All)
            if (!app.Profiles.Any(profile => profile.Id == stored.Id)) Insert(stored);
        app.Arrange([.. store.All.Select(stored => stored.Id)]);
        if (wasEmpty && !app.IsEmpty && app is { Dialog: null, Page: AddState { HasError: false } }) app.ShowProfile();
    }

    private void Change(ProfileState profile, StoredProfile stored)
    {
        // The command line has deleted it, and given its id to another one, before this app has looked.
        var isOther = !shown[profile].IsStill(stored.Mark);
        if (isOther || !stored.Reconnects) reconnector.Cancel(profile);
        if (isOther)
        {
            app.CloseAbout(profile);
            profile.Activity = [];
        }
        // With another file it can be another VPN. What is known of another profile is of that one.
        else if (!shown[profile].Config.AsSpan().SequenceEqual(stored.Config)) networks.Forget(profile.Id);
        Show(stored, profile);
    }

    /// To save one, the store has read all of them. What it knows of the others by now has to be what the window shows and a waiting try goes by.
    private ProfileState AlsoOthers(ProfileState saved)
    {
        ReadProfiles();
        return saved;
    }

    /// It has read them also if nothing was saved then.
    /// <param name="edited">The one that was to be changed. Null for a new one.</param>
    private string? Saving(ProfileState? edited, Action save)
    {
        return Problem(save) is { } problem ? NotSaved(edited, problem) : null;
    }

    private async Task<string?> Saving(ProfileState? edited, Func<Task> save)
    {
        try { await save(); }
        // Nobody is there any more who would read it, or it is said as for everything else.
        catch (Exception e) { return Problem(() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e)) is { } problem ? NotSaved(edited, problem) : null; }
        return null;
    }

    private string NotSaved(ProfileState? edited, string problem)
    {
        var form = app.Dialog;
        ReadProfiles();
        // The form was about one that has another in its place now, so nobody sees any more what it says. Or its switch shows what is not so any more.
        if (edited != null && form != null && (app.Dialog != form || form is FormState seen && seen.WasProtected != edited.IsProtected)) SayInForm(edited, problem);
        return problem;
    }

    /// In a new one, with what the profile has now.
    private void SayInForm(ProfileState profile, string why)
    {
        if (!app.Profiles.Contains(profile)) return;
        app.StartEdit(profile);
        if (app.Dialog is AccountState account) account.Problem = why;
        else if (app.Dialog is EditState edit) edit.Problem = why;
    }

    private void Refuse(ProfileState profile, Failure failure)
    {
        // So that the next click is about what there is now.
        if (failure.Refused == Refusal.Changed) ReadProfiles();
        if (!app.Profiles.Contains(profile)) return;
        if (profile.IsActive) profile.Log(time.GetLocalNow(), failure.Refused is { } why ? FailureCard.WhyRefused(why) : Texts.ActivityUnreadable, Tone.Bad);
        else profile.Connection = new Connection.Failed(failure);
    }

    private void Refuse(ProfileState profile, string why)
    {
        // It has no connection that could have failed, and a card about one would take the place of its password and code.
        if (profile.IsAccount) SayInForm(profile, why);
        else if (profile.IsActive) profile.Log(time.GetLocalNow(), why, Tone.Bad);
        else profile.Connection = new Connection.Failed(new(FailureKind.Other, Reason: why));
    }

    /// The profile as this app shows it, whatever has its id by now.
    private StoredProfile Meant(ProfileState profile) => shown.GetValueOrDefault(profile) ?? throw new ProfileGone(isReplaced: false);

    /// Somebody else has deleted it, and ended its connection before. One that has begun since has to go too: nobody could end it here any more.
    private async void Leave(ProfileState profile)
    {
        if (!leaving.Add(profile)) return;
        try
        {
            reconnector.End(profile);
            if (connector.Has(profile) && (!await connector.Stop(profile) || connector.Has(profile))) return;
            Remove(profile);
        }
        finally { leaving.Remove(profile); }
        // There can be a new one with this id.
        if (store.Find(profile.Id) != null) ReadProfiles();
    }

    private void Remove(ProfileState profile)
    {
        Hide(profile);
        codes.Remove(profile);
        shown.Remove(profile);
        app.Remove(profile);
    }

    // MARK: time

    /// Several times a second.
    public void Tick()
    {
        foreach (var (profile, mine) in opened.ToList())
            if (time.GetElapsedTime(mine.At) >= Shown) Hide(profile);
        foreach (var profile in app.Profiles)
        {
            profile.Now = time.GetLocalNow();
            UpdateCode(profile);
        }
        connector.Tick();
        reconnector.Tick();
        updates?.Tick();
        updating?.Tick();
        silent?.Tick();
        if (app.Dialog is FormState edit) ShowCode(edit.Secret, edit.Profile);
        else if (app.Page is ReviewState review) ShowCode(review.Secret, null);
        if (app.Page is SetupState && time.GetElapsedTime(lastCheck) >= SetupPoll) CheckService();
    }

    /// The secret is only decrypted when a new code begins, and wiped again at once.
    private void UpdateCode(ProfileState profile)
    {
        var now = time.GetUtcNow();
        if ((!codes.TryGetValue(profile, out var code) || !IsNow(code, now)) && (code = SavedCode(profile, null, now)) != null) codes[profile] = code;
        profile.Code = code?.ToState(now);
    }

    /// With the saved settings, or with others to try them. Null when there is no secret that can be read, or that may be read now.
    private CodeMoment? SavedCode(ProfileState profile, CodeSettings? settings, DateTimeOffset now)
    {
        if (store.Find(profile.Id) is not { } stored) return null;
        byte[]? secret = null;
        try
        {
            if (!stored.IsProtected) secret = store.CodeSecret(stored);
            else if (opened.TryGetValue(profile, out var mine))
            {
                using var secrets = mine.Secrets.Open();
                secret = secrets.CodeSecret == null ? null : SecretBytes.Copy(secrets.CodeSecret);
            }
            return secret == null ? null : library.Codes(secret, settings ?? stored.Codes, now);
        }
        catch (Exception e) when (e is CryptographicException or RefusedInput or CoreException) { return null; }
        finally { SecretBytes.Wipe(secret); }
    }

    /// The one that is saved, as far as nobody has to be asked. The caller wipes it.
    private byte[]? SavedPassword(ProfileState profile)
    {
        if (!opened.TryGetValue(profile, out var mine)) return store.Find(profile.Id) is { IsProtected: false } stored ? store.Password(stored) : null;
        using var secrets = mine.Secrets.Open();
        return secrets.Password == null ? null : SecretBytes.Copy(secrets.Password);
    }

    /// Lets `SavedPassword` and `SavedCode` have what Windows Hello protects, for a minute. Asks at most once at the same time.
    /// <returns>False when there is nothing that may be used.</returns>
    private async Task<bool> Ask(ProfileState profile)
    {
        if (store.Find(profile.Id) is not { IsProtected: true } stored || opened.ContainsKey(profile)) return true;
        if (isLeaving || questions.ContainsKey(profile)) return false;
        if (profile.Connection is Connection.Failed { Failure.Kind: FailureKind.NotConfirmed }) profile.Connection = new Connection.None();
        using var question = questions[profile] = new();
        profile.IsAsking = true;
        try
        {
            using var secrets = await confirmation.Open(stored, question.Token);
            // The profile is another one by now, or gone, or the PC was locked.
            if (question.IsCancellationRequested || !ReferenceEquals(shown.GetValueOrDefault(profile), stored)) return false;
            opened[profile] = (new(protector, stored, secrets), time.GetTimestamp());
            UpdateCode(profile);
            return true;
        }
        catch (NotConfirmed e) { if (e.Why != Refusal.Cancelled) Refuse(profile, new Failure(FailureKind.NotConfirmed, Word: e.Detail, Refused: e.Why)); }
        catch (CryptographicException) { Refuse(profile, new Failure(FailureKind.Unreadable)); }
        finally
        {
            questions.Remove(profile);
            profile.IsAsking = false;
        }
        return false;
    }

    /// The code of a protected profile, and what it is made from. A question for it is over too.
    private void Hide(ProfileState profile)
    {
        if (questions.TryGetValue(profile, out var question)) question.Cancel();
        if (!opened.Remove(profile, out var mine)) return;
        mine.Secrets.Dispose();
        codes.Remove(profile);
        profile.Code = null;
    }

    private void HideAll()
    {
        foreach (var profile in opened.Keys.Concat(questions.Keys).ToList()) Hide(profile);
    }

    /// Somebody else can sit down in front of the PC. What is kept for a lost connection stays: that one comes back while the PC is locked, too.
    public void Locks() => HideAll();

    public async void ShowCode(ProfileState profile) => await Ask(profile);

    public async void CheckHello(FormState form) => form.IsHelloThere = await hello.IsAvailable();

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
    private static string? Problem(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException) { return Texts.CannotSave; }
        catch (Exception e) when (e is RefusedInput or CoreException) { return Texts.CannotSaveText; }
        catch (ProfileGone e) { return e.IsReplaced ? Texts.ProfileReplaced : Texts.ProfileGone; }
        catch (NotConfirmed e) { return FailureCard.WhyRefused(e.Why) + " " + Texts.NothingSaved; }
        return null;
    }

    // MARK: adding and changing profiles

    public async void OpenFile(string path)
    {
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
        // What is being saved is what the user has seen when he pressed Save.
        if (app.Dialog != edit || edit.IsSaving)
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
        try { return (await Task.Run(() => ProfileFile.Read(library, path)), null); }
        catch (RefusedFile e) { return (null, e.Message); }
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
        if (secret.IsReading || secret.IsLocked) return;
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
            secret.Accept(key, library.Codes(key.Hex, key.Settings ?? secret.Saved, now).ToState(now), key.Settings);
            return null;
        }
        catch (RefusedInput e) { return e.Kind == "hotp_not_supported" ? Texts.SecretCounter : wrong; }
        catch (CoreException) { return wrong; }
    }

    public ProfileState? Add(ReviewState review)
    {
        if (review.Source is not ImportReport report) return null;
        StoredProfile? stored = null;
        review.Problem = Saving(null, () => stored = store.Add(new ProfileChange
        {
            Name = review.Name.Trim(), UserName = review.UserName.Trim(), Report = report, FileName = review.FileName,
            Password = review.Password, CodeKey = review.Secret.Key as CodeKey, Codes = review.Secret.NewSettings, Format = (CodeFormat)review.FormatIndex,
            AsksPassword = review.AsksPassword, AsksCode = review.AsksCode
        }));
        return review.Problem == null ? AlsoOthers(Insert(stored!)) : null;
    }

    public async Task<bool> Save(EditState edit)
    {
        var profile = edit.Profile;
        StoredProfile? stored = null;
        edit.Problem = await Saving(profile, async () => stored = await confirmation.Change(Meant(profile), new ProfileChange
        {
            Name = edit.NewName, UserName = edit.NewUserName, Report = edit.Source as ImportReport, FileName = edit.File,
            Password = edit.Password, CodeKey = edit.Secret.Key as CodeKey, Codes = edit.Secret.NewSettings, RemovesCode = edit.Secret.IsRemoved,
            Format = (CodeFormat?)edit.NewFormat, AsksPassword = edit.NewAsksPassword, AsksCode = edit.NewAsksCode, Reconnects = edit.NewReconnects, Protects = edit.NewProtects,
            SeenProtected = edit.WasProtected
        }, edit.Cancelled));
        if (edit.Problem != null) return false;
        Change(profile, stored!);
        AlsoOthers(profile);
        return true;
    }

    public async Task<ProfileState?> Save(AccountState edit)
    {
        var change = new ProfileChange
        {
            IsAccount = true, Name = edit.NewName, UserName = edit.NewUserName, Password = edit.Password, RemovesPassword = edit.RemovesPassword && edit.Password.Length == 0,
            CodeKey = edit.Secret.Key as CodeKey, Codes = edit.Secret.NewSettings, RemovesCode = edit.Secret.IsRemoved, Protects = edit.NewProtects,
            SeenProtected = edit.Profile == null ? null : edit.WasProtected
        };
        StoredProfile? stored = null;
        edit.Problem = await Saving(edit.Profile, async () => stored = edit.Profile is { } old ? await confirmation.Change(Meant(old), change, edit.Cancelled) : store.Add(change));
        if (edit.Problem != null) return null;
        if (edit.Profile is not { } profile) return AlsoOthers(Insert(stored!));
        Show(stored!, profile);
        return AlsoOthers(profile);
    }

    public async void Delete(ProfileState profile, string? held)
    {
        if (IsOther(profile, held))
        {
            app.Dialog = new DeleteQuestion(profile, app, this);
            return;
        }
        if (!shown.TryGetValue(profile, out var meant)) return;
        // Nobody was asked about this one, nor about its connection.
        if (store.IsReplaced(meant))
        {
            ReadProfiles();
            Refuse(profile, Texts.ProfileReplaced);
            return;
        }
        reconnector.End(profile);
        // While it may still be connected it stays, so that the user can try again.
        if (!await connector.Stop(profile) || connector.Has(profile)) return;
        if (Problem(() => store.Delete(meant, networks, log)) is not { } problem)
        {
            Remove(profile);
            return;
        }
        ReadProfiles();
        Refuse(profile, problem);
    }

    // MARK: copying

    public async void CopyCode(ProfileState profile)
    {
        if (await Ask(profile) && profile.Code is { } code) Copy(code.Current, isCopied => profile.CodeCopied = isCopied);
    }

    /// No secret, but it says who the user is, so it is treated like one, as on the Mac.
    public void CopyUserName(ProfileState profile)
    {
        if (profile.UserName.Length > 0) Copy(profile.UserName, isCopied => profile.UserNameCopied = isCopied);
    }

    public async void CopyPassword(ProfileState profile)
    {
        if (!await Ask(profile)) return;
        byte[]? password = null;
        try
        {
            if ((password = SavedPassword(profile)) != null)
                Copy(System.Text.Encoding.UTF8.GetString(password), isCopied => profile.PasswordAloneCopied = isCopied);
        }
        catch (CryptographicException) { profile.Connection = new Connection.Failed(new(FailureKind.Unreadable)); }
        finally { SecretBytes.Wipe(password); }
    }

    public async void CopyPasswordAndCode(ProfileState profile)
    {
        if (!await Ask(profile) || profile.Code is not { } code || store.Find(profile.Id) is not { } stored) return;
        byte[]? password = null, both = null;
        try
        {
            if ((password = SavedPassword(profile)) == null) return;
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

    public void Connect(ProfileState profile, string? password = null, string? code = null, IReadOnlyList<ProfileState>? instead = null)
    {
        if (isLeaving) return;
        reconnector.End(profile);
        // Not before the user has confirmed: otherwise a no would cost the others something.
        connector.Connect(profile, password, code, instead, begins: others =>
        {
            foreach (var other in others) reconnector.End(other);
        });
    }

    public void Disconnect(ProfileState profile)
    {
        // There is no connection then that could say it.
        if (profile.Connection is Connection.Reconnecting) log.Add(profile.Id, ActivityEvent.Ended(wasUp: false));
        reconnector.End(profile);
        _ = connector.Stop(profile);
    }

    public string? HeldBy(ProfileState profile) => connector.HeldBy(profile);

    /// Whether there is a connection of this profile that a question was not about.
    private bool IsOther(ProfileState profile, string? held) => profile.HoldsConnection && held != HeldBy(profile);

    public IReadOnlyList<Overlap> OverlapsOf(ProfileState profile)
    {
        var others = app.Connections.Where(other => other != profile).Select(other => (Other: other, Tunnel: TunnelOf(other))).Where(other => other.Tunnel != null).ToList();
        return [.. comparison.With(profile.Id, [.. others.Select(other => (other.Other.Id, other.Tunnel!, other.Other.IsUp ? other.Other.NotSet : null))]).Zip(others, (overlap, other) => overlap.With(other.Other, HeldBy(other.Other))).Where(overlap => !overlap.IsEmpty)];
    }

    /// What the connection of a profile has, or had the last time if it is not up now: one that is about to come up takes that again.
    private TunnelInfo? TunnelOf(ProfileState profile) => profile.Up is { Routes: { } routes, DnsServers: { } servers } up
        ? new(up.Address, [.. routes], [.. servers], [.. up.DnsDomains]) : networks.Find(profile.Id)?.Tunnel;

    /// Whether the service can be used. Also finds a connection that was up before the app started, and what the command line has done to the profiles.
    public void CheckService()
    {
        ReadProfiles();
        CheckService(hasNews: false);
    }

    /// <param name="hasNews">Something has changed just now, and an answer that is on its way can be from before. Otherwise that answer will do: the setup page
    /// asks every few seconds, and a slow service would never be done with it.</param>
    private async void CheckService(bool hasNews)
    {
        if (isChecking)
        {
            checksAgain |= hasNews;
            return;
        }
        (isChecking, lastCheck) = (true, time.GetTimestamp());
        try
        {
            ServiceState state;
            bool isOld;
            do
            {
                checksAgain = false;
                (state, _, isOld) = await connector.Check();
            }
            while (isOld || checksAgain);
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

    /// The command line has connected or ended something or changed a profile, or wants an end.
    public void Hear(CommandNews news)
    {
        if (!news.IsEnd)
        {
            ReadProfiles();
            CheckService(hasNews: true);
            return;
        }
        foreach (var profile in app.Profiles.Where(profile => profile.IsVpn && (news.Profile == "" || news.Profile == profile.Id)).ToList())
            if (HeldBy(profile) is { } held && news.Names(held) || news.At is { } at && (profile.Connection is Connection.Reconnecting || connector.HasSince(profile, at)))
                Disconnect(profile);
    }

    void IConnectorEvents.Seen(Reply reply)
    {
        // The command line can have added its profile a moment ago.
        if (reply.Sessions!.Any(session => app.Profiles.All(profile => profile.Id != session.ProfileId))) ReadProfiles();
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
                reconnector.Adopted(profile, connector.Adopt(profile, session, isNew: wasChecked));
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
        if (tunnel != null) networks.Remember(profile.Id, tunnel, isWhole: profile.NotSet.Count == 0);
        // After a drop nobody clicked. Then the setting alone decides, also while the window is hidden.
        if (reconnector.CameUp(profile) ? preferences.NotifyOnDrop : !desktop.IsWindowVisible) desktop.Notify(Notice.Connected(profile));
    }

    void IConnectorEvents.SignedIn(ProfileState profile, StoredProfile stored, OpenedSecrets secrets) => reconnector.Keep(profile, stored, secrets);

    void IConnectorEvents.Postponed(ProfileState profile)
    {
        reconnector.Postponed(profile);
        // That can be why.
        ReadProfiles();
    }

    /// As one that is found at the start: it is shown and not made again.
    void IConnectorEvents.Replaced(ProfileState profile) => reconnector.End(profile);

    void IConnectorEvents.Failed(ProfileState profile, Failure failure, bool wasUp)
    {
        if (failure.Refused == Refusal.Changed) Refuse(profile, failure);
        switch (reconnector.After(profile, failure, wasUp))
        {
            case Followed.Waits:
                // Once for each drop, not for each try.
                if (wasUp && preferences.NotifyOnDrop) desktop.Notify(Notice.Reconnecting(profile));
                return;
            case Followed.GaveUp:
                if (preferences.NotifyOnDrop)
                    desktop.Notify(profile.Connection is Connection.Failed { Failure.Stopped: StopReason.NeedsConfirmation } ? Notice.NeedsConfirmation(profile) : Notice.NotReconnected(profile));
                return;
        }
        if (wasUp)
        {
            if (preferences.NotifyOnDrop)
                desktop.Notify(failure.Kind == FailureKind.SignInExpired ? Notice.SignInExpired(profile) : Notice.Dropped(profile));
        }
        else if (!desktop.IsWindowVisible && failure.Refused != Refusal.Cancelled) desktop.Notify(Notice.Failed(profile));
    }

    /// The user has clicked on a notification.
    public void Open(Notice? notice)
    {
        if (notice?.Profile is { } profile && app.Profiles.Contains(profile))
        {
            app.Selected = profile;
            // Only as long as it still is what the notification was about.
            if (notice.Connects && profile.Connection is Connection.Failed { Failure.Stopped: StopReason.NeedsConfirmation }) app.Connect(profile);
        }
        desktop.ShowWindow();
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
    public bool IsLeavingForUpdate => updating?.IsLeaving == true;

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
        HideAll();
        reconnector.WindowsEnds();
    }

    public void FallsAsleep()
    {
        HideAll();
        reconnector.FallsAsleep();
    }

    public void WokeUp()
    {
        HideAll();
        reconnector.WokeUp();
    }

    private async void Leave()
    {
        if (isLeaving) return;
        isLeaving = true;
        HideAll();
        reconnector.CancelAll();
        await copied.ClearAtTheEnd();
        desktop.Exit();
    }
}
