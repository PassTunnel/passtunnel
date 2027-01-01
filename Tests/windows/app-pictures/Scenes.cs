using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using PassTunnel.App.Example;
using PassTunnel.App.State;
using PassTunnel.Shared;
using PassTunnel.App.Views;

namespace PassTunnel.App.Pictures;

/// <param name="Title">For the overview, if the picture is in it.</param>
/// <param name="After">With the view on screen: keys, scrolling.</param>
internal sealed record Scene(
    string Name, Func<Control> View, int Width = 1080, int Height = 720, double Scale = 1.5, bool IsWindow = true,
    string? Title = null, Action<TopLevel>? After = null);

/// Every view in every state, with example data and at a fixed time.
internal static class Scenes
{
    public const int Narrow = 640;

    private const string Long = "Acme Engineering, Production Network and Backup Site Frankfurt (read only)";
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 9, 41, 12, TimeSpan.Zero);
    private static readonly DateTimeOffset Since = Now.AddMinutes(-72).AddSeconds(-9);

    public static IReadOnlyList<Scene> All { get; } =
    [
        new("01-first-run", () => Window(ExampleData.App(Now, isEmpty: true)), Title: "First start"),
        new("01-first-run-narrow", () => Window(ExampleData.App(Now, isEmpty: true)), Narrow),
        new("02-disconnected", () => Profile(), Title: "Profiles and the live code"),
        new("02-disconnected-code-ending", () => Window(ExampleData.App(Now.AddSeconds(15)))),
        new("02-disconnected-copied", () => Profile(p => p.CodeCopied = true)),
        new("02-disconnected-no-code", () => Select(3)),
        new("02-disconnected-last", () => Profile(p => p.LastEnd = new(Since, true, Texts.LastByYou))),
        new("02-disconnected-last-narrow", () => Profile(p => p.LastEnd = new(Since.AddDays(-3), true, Texts.Detail_dns_lost)), Narrow),
        new("02-disconnected-last-failed", () => Profile(p => p.LastEnd = new(Since, false, Texts.LastNoAnswer))),
        new("02-disconnected-100-percent", () => Profile(), Scale: 1),
        new("02-search-nothing", () => App(app => app.Search = "Office")),
        new("03-waiting-for-code", () => Window(Waiting())),
        new("04-connecting", () => Profile(p =>
        {
            p.Connection = new Connection.Connecting();
            p.Activity = [.. ExampleData.ConnectedActivity(p, Now.AddSeconds(1)).Take(2)];
        }), Title: "Connecting"),
        new("05-connected", () => Profile(Connect), Title: "Connected"),
        new("05-connected-two", () => App(Several(2)), Title: "Two connected"),
        new("05-connected-two-narrow", () => App(Several(2)), Narrow),
        new("05-connected-reconnecting", () => App(app =>
        {
            Several(2)(app);
            Reconnect(app.Profiles[1], new Connection.Reconnecting(12), 2);
            app.Selected = app.Profiles[1];
        })),
        new("05-connected-reconnecting-narrow", () => App(app =>
        {
            Several(2)(app);
            Reconnect(app.Profiles[1], new Connection.Reconnecting(12), 2);
        }), Narrow),
        new("05-connected-left-out", () => Profile(p => { Connect(p); LeaveOut(p); }), Height: 860),
        new("05-connected-100-percent", () => Profile(Connect), Scale: 1),
        new("05-connected-narrow", () => Profile(Connect), Narrow),
        new("05-connected-narrow-end", () => Profile(p => { Connect(p); LeaveOut(p); }), Narrow, After: ScrollToEnd),
        new("05-connected-wide", () => Profile(p => { Connect(p); LeaveOut(p); }), 1680, 940, 1),
        new("05-connected-not-set", () => Profile(p =>
        {
            Connect(p);
            p.NotSet = ["10.30.0.0/16: conflicts with the network of “Ethernet”", "dns6 2001:db8::1: IPv6 is not supported"];
        }), Height: 900),
        new("05-connected-all-traffic", () => Profile(p =>
        {
            Connect(p);
            p.Connection = p.Up! with { Routes = ["0.0.0.0/0"], DnsServers = [], DnsDomains = [] };
        })),
        new("05-connected-not-reported", () => Profile(p =>
        {
            Connect(p);
            p.Connection = p.Up! with { Routes = null, DnsServers = null, DnsDomains = [] };
        })),
        new("05-disconnecting", () => Profile(p => { Connect(p); p.Connection = new Connection.Disconnecting(); })),
        new("05-certificate-only", () => Profile(p => (p.SignsIn, p.Code) = (false, null))),
        new("05-separate-code", () => Profile(p => p.SendsCodeSeparately = true)),
        new("05-asks-both", () => Profile(p => Ask(p, true, true))),
        new("05-asks-code-separately", () => Profile(p => { Ask(p, false, true); p.SendsCodeSeparately = true; })),
        new("06-damaged-profile", () => App(app => app.Damaged = ["home.json"])),
        new("06-stranger", () => App(app => app.Strangers = [new("1", "work (10.8.0.6)")])),
        new("06-strangers-narrow", () => App(app =>
        {
            app.Damaged = ["home.json"];
            app.Strangers = [new("1", "work (10.8.0.6)"), new("2", "a-very-long-name-of-a-profile (10.123.145.167)")];
        }), Narrow),
        new("06-long-names", () => LongNames(), 1080),
        new("06-long-names-narrow", () => LongNames(), Narrow),
        new("07-add", () => App(app => app.StartAdd())),
        new("07-add-refused", () => App(app =>
        {
            app.StartAdd();
            ((AddState)app.Page).Refuse("notes.ovpn", Texts.CannotAddNotOpenVpn);
        }), Height: 800),
        new("08-review-missing", () => App(app => app.ShowReview(ExampleData.Review(app))), Title: "A file before it is added"),
        new("08-review-ready", () => App(app => Fill(ExampleData.Review(app), app))),
        new("08-review-code-settings", () => App(app =>
        {
            var review = ExampleData.Review(app);
            Fill(review, app);
            review.Secret.IsRequired = false;
            review.Secret.ToggleSettings.Execute(null);
        }), Height: 900, After: view => Period(view).SelectedItem = "60"),
        new("08-review-code-settings-narrow", () => App(app =>
        {
            var review = ExampleData.Review(app);
            Fill(review, app);
            review.Secret.ToggleSettings.Execute(null);
        }), Narrow, After: view =>
        {
            var field = Pictures.Find<TextBox>(Period(view)).Single();
            field.Focus();
            field.SelectAll();
            view.KeyTextInput("6000");
            ScrollToEnd(view);
        }),
        new("08-review-wrong-secret", () => App(app =>
        {
            var review = ExampleData.Review(app);
            review.Secret.Text = "482 913";
            app.ShowReview(review);
        })),
        new("08-review-qr-looking", () => App(app =>
        {
            var review = ExampleData.Review(app);
            review.Secret.StartReading();
            app.ShowReview(review);
        })),
        new("08-review-qr-none-on-screen", () => App(app => app.ShowReview(Refuse(ExampleData.Review(app), Texts.NoCodeOnScreen)))),
        new("08-review-qr-export-narrow", () => App(app => app.ShowReview(Refuse(ExampleData.Review(app), Texts.CodeOfExport))), Narrow, After: ScrollToEnd),
        new("08-review-qr-drop", () => App(app => app.ShowReview(ExampleData.Review(app))),
            After: view => Drag(view, "code.png", RawDragEventType.DragEnter, RawDragEventType.DragOver)),
        new("08-review-certificate-only", () => App(app => app.ShowReview(new ReviewState(app, app.Actions)
        {
            FileName = "work.ovpn", Folder = "Downloads", Server = "vpn.example.com:1194", Transport = "UDP",
            Certificates = "CA, client certificate, key, inside the file", SignsIn = false, Name = "Work"
        }))),
        new("08-review-outside", () => App(app => Fill(ExampleData.Review(app, outside: OutsideFile), app))),
        new("08-review-typed-secret", () => App(app =>
        {
            var review = ExampleData.Review(app);
            foreach (var letter in "JBSWY3DP") review.Secret.Text += letter;
            app.ShowReview(review);
        })),
        new("08-review-not-saved", () => App(app =>
        {
            Fill(ExampleData.Review(app), app);
            ((ReviewState)app.Page).Problem = Texts.CannotSave;
        })),
        new("08-review-narrow", () => App(app => app.ShowReview(ExampleData.Review(app))), Narrow),
        new("08-review-narrow-end", () => App(app => Fill(ExampleData.Review(app), app)), Narrow, After: ScrollToEnd),
        new("09-edit", () => Profile(p => p.Edit.Execute(null)), Title: "Edit"),
        new("09-edit-code-settings", () => Profile(p =>
        {
            p.Codes = new(Period: 60);
            p.Code = ExampleData.Code(p.Name, Now, p.Codes);
            p.Edit.Execute(null);
        }), Height: 860),
        new("09-edit-outside", () => Profile(p =>
        {
            p.Edit.Execute(null);
            var edit = (EditState)p.App.Dialog!;
            (edit.File, edit.FileNote) = ("new.ovpn", Texts.SkippedOne);
            edit.Replace(new MemoryStream(), new OutsideFiles([OutsideFile]));
        })),
        new("09-edit-narrow", () => Profile(p => { Connect(p); p.Edit.Execute(null); }), Narrow),
        new("09-edit-new-secret", () => Profile(p =>
        {
            p.Edit.Execute(null);
            ((EditState)p.App.Dialog!).Secret.Remove.Execute(null);
        })),
        new("09-edit-new-secret-narrow", () => Profile(p =>
        {
            p.Edit.Execute(null);
            ((EditState)p.App.Dialog!).Secret.Remove.Execute(null);
        }), Narrow),
        new("09-edit-qr-no-link", () => Profile(p =>
        {
            p.Edit.Execute(null);
            var secret = ((EditState)p.App.Dialog!).Secret;
            secret.Remove.Execute(null);
            secret.Refuse(Texts.CodeWithoutLink);
        })),
        new("09-edit-replaced", () => Profile(p =>
        {
            p.Edit.Execute(null);
            var edit = (EditState)p.App.Dialog!;
            (edit.File, edit.FileText, edit.FileNote) = ("work-2027.ovpn", "vpn.example.com:443 · TCP", string.Format(Texts.SkippedMany, 2));
        })),
        new("08-review-asks", () => App(app =>
        {
            var review = ExampleData.Review(app);
            (review.AsksPassword, review.AsksCode) = (true, true);
            app.ShowReview(review);
        })),
        new("09-edit-asks", () => Profile(p =>
        {
            p.Edit.Execute(null);
            var edit = (EditState)p.App.Dialog!;
            (edit.AsksPassword, edit.AsksCode) = (true, true);
        }), Title: "Not saved, asked each time"),
        new("09-edit-asks-narrow", () => Profile(p => { Ask(p, true, false); p.Edit.Execute(null); }), Narrow),
        new("09-edit-problem", () => Profile(p =>
        {
            p.Edit.Execute(null);
            ((EditState)p.App.Dialog!).Problem = string.Format(Texts.CannotAdd, "notes.ovpn") + ". " + Texts.CannotAddNotOpenVpn;
        })),
        new("10-delete", () => Profile(p => p.Delete.Execute(null))),
        new("10-delete-connected", () => Profile(p => { Connect(p); p.Delete.Execute(null); }), Narrow),
        new("10-delete-connecting", () => Profile(p => { p.Connection = new Connection.Connecting(); p.Delete.Execute(null); })),
        new("11-overlap", () => Overlap(ExampleData.Overlap), Title: "Before two that overlap"),
        new("11-overlap-narrow", () => Overlap(ExampleData.Overlap), Narrow),
        new("11-overlap-many", () => Overlap(other => ExampleData.Overlap(other) with
        {
            OtherTakesAllTraffic = true, Routes = [.. Enumerable.Range(1, 9).Select(i => $"10.20.{i}.0/24")], EveryName = true
        }, 2), Narrow, 720),
        new("11-overlap-long-names", () => Overlap(ExampleData.Overlap, 1, WithLongNames()), Narrow),
        new("11-overlap-all-traffic", () => Overlap(other => new(other, [], [], TakesAllTraffic: true, OtherTakesAllTraffic: true, TrafficConflict: true))),
        new("11-overlap-address", () => Overlap(other => new(other, ["10.8.0.0/24"], [], AddressNetwork: "10.8.0.0/24"), 2), Narrow),
        new("11-quit", () => Quit()),
        new("11-quit-several", () => Quit(count: 3)),
        new("11-quit-disconnecting", () => Quit((question, _) => question.IsDisconnecting = true)),
        new("11-quit-failed", () => Quit((question, app) => question.StillUp = [app.Profiles[0]]), Narrow),
        new("12-error-sign-in-rejected", () => Fail(new(FailureKind.SignInRejected, true, "AUTH_FAILED", 26), Texts.ActivityRejected),
            Title: "Wrong sign-in"),
        new("12-error-sign-in-rejected-narrow", () => Fail(new(FailureKind.SignInRejected, true, "AUTH_FAILED", 26), Texts.ActivityRejected), Narrow),
        new("12-error-sign-in-rejected-asks", () => Profile(p =>
        {
            Ask(p, true, true);
            Failed(p, new(FailureKind.SignInRejected, true, "AUTH_FAILED"), Texts.ActivityRejected);
        })),
        new("12-error-code-expired", () => Fail(new(FailureKind.SignInRejected, true, null, 2), Texts.ActivityRejected, 14)),
        new("12-error-asked-again", () => Profile(p =>
        {
            Failed(p, new(FailureKind.SignInExpired, true));
            p.Activity = [.. ExampleData.ConnectedActivity(p, Now.AddHours(-1)), new(Now, Texts.ActivityExpired, Tone.Waiting)];
        })),
        new("12-error-not-reached", () => Fail(new(FailureKind.Unreachable, Reason: string.Format(Texts.TimedOut, 60)), Texts.ActivityNoAnswer)),
        new("12-error-service-not-running", () => Fail(new(FailureKind.ServiceNotRunning), Texts.ActivityNoService), Title: "The service is not running"),
        new("12-error-another-user", () => Fail(new(FailureKind.InUse), Texts.ActivityInUse)),
        new("12-error-profile-refused", () => Fail(
            new(FailureKind.ProfileRefused, Reason: "The service must not use the certificates of the PC.", Line: new(17, "cryptoapicert \"SUBJ:alice\"")),
            Texts.ActivityRefused)),
        new("12-error-no-access", () => Fail(new(FailureKind.NoAccess), Texts.ActivityAccess)),
        new("12-error-dropped", () => Fail(
            new(FailureKind.Dropped, true, "the server no longer answers"),
            string.Format(Texts.ActivityDropped, "the server no longer answers"))),
        new("12-error-unreadable", () => Profile(p => p.Connection = new Connection.Failed(new(FailureKind.Unreadable)))),
        new("12-error-conflict", () => Fail(new(FailureKind.Conflict, SignInSent: true, Reason: string.Format(Texts.ConflictAllTraffic, "Lab")), Texts.ActivityFailed)),
        new("12-error-other", () => Fail(new(FailureKind.Other, Reason: "The adapter “PassTunnel” is in use by another program."),
            Texts.ActivityFailed)),
        .. Reconnecting(""),
        .. Reconnecting("-narrow", Narrow),
        new("19-reconnect-off", () => Fail(new(FailureKind.Dropped, true, "the server no longer answers"), string.Format(Texts.ActivityDropped, "the server no longer answers"))),
        new("19-reconnect-edit", () => Profile(p => { p.Reconnects = true; p.Edit.Execute(null); }), Height: 860),
        new("19-reconnect-edit-narrow", () => Profile(p => { p.Reconnects = true; p.Edit.Execute(null); }), Narrow, 900),
        new("19-reconnect-edit-asks", () => Profile(p => { p.Reconnects = true; Ask(p, true, true); p.Edit.Execute(null); }), Height: 860),
        new("19-reconnect-edit-asks-narrow", () => Profile(p => { Ask(p, false, true); p.Edit.Execute(null); }), Narrow, 900),
        new("19-reconnect-long-names-narrow", () =>
        {
            var app = WithLongNames();
            Reconnect(app.Profiles[0], new Connection.Reconnecting(28), 10);
            return Window(app);
        }, Narrow),
        new("19-reconnect-tray", () => Flyout(app => Reconnect(app.Profiles[0], new Connection.Reconnecting(12), 2)), 408, 420, 2, false),
        new("19-reconnect-tray-trying", () => Flyout(app => Reconnect(app.Profiles[0], new Connection.Connecting(), 10)), 408, 420, 2, false),
        new("19-reconnect-tray-code", () => Flyout(app => Reconnect(app.Profiles[0], new Connection.WaitingForCode(28), 10)), 408, 420, 2, false),
        new("19-reconnect-tray-no-network", () => Flyout(app => Reconnect(app.Profiles[0], new Connection.Reconnecting(null), 1)), 408, 420, 2, false),
        new("19-reconnect-notifications", ReconnectNotifications, 420, 860, 2, false),
        new("13-settings", () => App(app => { app.Settings.StartWithWindows = true; app.OpenSettings.Execute(null); }), Title: "Settings"),
        new("13-settings-narrow", () => App(app => { app.Settings.Service = ServiceState.NotRunning; app.OpenSettings.Execute(null); }), Narrow),
        new("13-settings-no-access", () => App(app => { app.Settings.Service = ServiceState.NoAccess; app.OpenSettings.Execute(null); })),
        new("13-setup-no-access", () => Setup(ServiceState.NoAccess), Title: "Before the first connection"),
        new("13-setup-no-access-narrow", () => Setup(ServiceState.NoAccess), Narrow),
        new("13-settings-update", () => App(app =>
        {
            (app.Settings.NewVersion, app.Settings.Update, app.Settings.LastUpdateCheck) = (new(1, 9, 0), UpdateState.Available, Now);
            app.OpenSettings.Execute(null);
        }), Narrow),
        new("13-settings-install", () => Settings(settings => { }), Title: "A new version", After: ScrollToEnd),
        new("13-settings-install-narrow", () => Settings(settings => settings.GetsBetas = true, new(1, 9, 0, 2)), Narrow, After: ScrollToEnd),
        new("13-settings-downloading", () => Settings(settings => (settings.Step, settings.Downloaded) = (UpdateStep.Downloading, 0.4)), After: ScrollToEnd),
        new("13-settings-downloading-narrow", () => Settings(settings => (settings.Step, settings.Downloaded) = (UpdateStep.Downloading, 0.4)), Narrow, After: ScrollToEnd),
        new("13-settings-updated", () => Settings(settings =>
        {
            (settings.NewVersion, settings.Update) = (null, UpdateState.UpToDate);
            settings.LastUpdated = (new(1, 9, 0), Now.AddDays(-1));
        }), Title: "Updates by itself", After: ScrollToEnd),
        new("13-settings-cannot-update", () => Settings(settings => (settings.CannotUpdateItself, settings.LastUpdated) = (true, (new(1, 8, 0), Now.AddDays(-9)))), Narrow, After: ScrollToEnd),
        new("13-settings-not-looking", () => Settings(settings => (settings.CheckForUpdates, settings.NewVersion, settings.Update) = (false, null, UpdateState.Unknown)), After: ScrollToEnd),
        new("13-settings-starting", () => Settings(settings => settings.Step = UpdateStep.Starting), Narrow, After: ScrollToEnd),
        new("13-settings-installing", () => Settings(settings => settings.Step = UpdateStep.Installing), Narrow, After: ScrollToEnd),
        new("13-settings-not-genuine", () => Settings(settings => settings.Problem = UpdateProblem.NotGenuine), After: ScrollToEnd),
        new("13-settings-not-genuine-narrow", () => Settings(settings => settings.Problem = UpdateProblem.NotGenuine), Narrow, After: ScrollToEnd),
        new("13-update-question", () => UpdateQuestion()),
        new("13-update-question-narrow", () => UpdateQuestion(), Narrow),
        new("13-update-question-several", () => UpdateQuestion(count: 2)),
        new("13-update-question-waiting", () => App(app =>
        {
            Several(2)(app);
            Reconnect(app.Profiles[1], new Connection.Reconnecting(12), 2);
            app.OpenSettings.Execute(null);
            app.Dialog = new UpdateQuestion(app.Connections, app);
        }), Narrow),
        new("20-update-available", () => Update(settings => { }), Title: "An update, beside every page"),
        new("20-update-available-beta-narrow", () => Update(settings => settings.GetsBetas = true, new(1, 10, 12, 12)), Narrow),
        new("20-update-by-itself", () => Update(settings => (settings.IsFetching, settings.Downloaded) = (true, 0.6))),
        new("20-update-ready", () => Update(settings => settings.IsReady = true)),
        new("20-update-downloading", () => Update(settings => (settings.Step, settings.Downloaded) = (UpdateStep.Downloading, 0.4))),
        new("20-update-downloading-beta-narrow", () => Update(settings => (settings.Step, settings.Downloaded) = (UpdateStep.Downloading, 0.4), new(1, 10, 12, 12)), Narrow),
        new("20-update-waiting", () => Update(settings => settings.Step = UpdateStep.Waiting)),
        new("20-update-starting", () => Update(settings => settings.Step = UpdateStep.Starting)),
        new("20-update-installing", () => Update(settings => settings.Step = UpdateStep.Installing)),
        new("20-update-failed", () => Update(settings => settings.Problem = UpdateProblem.Failed)),
        new("20-update-failed-long-narrow", () => Update(settings => settings.Problem = UpdateProblem.NoService, new(1, 10, 12, 12)), Narrow),
        new("20-update-cannot-itself", () => Update(settings => settings.CannotUpdateItself = true)),
        new("20-update-page", () => Update(settings => settings.InstallsUpdates = false)),
        new("20-update-tray", () => Flyout(app => (app.Settings.NewVersion, app.Settings.InstallsUpdates, app.Settings.Update) = (new(1, 10, 12, 12), true, UpdateState.Available)), 408, 420, 2, false),
        new("20-update-tray-installing", () => Flyout(app => (app.Settings.NewVersion, app.Settings.Step) = (new(1, 9, 0), UpdateStep.Installing)), 408, 420, 2, false),
        new("13-setup-not-installed", () => Setup(ServiceState.NotInstalled)),
        new("13-setup-not-running", () => Setup(ServiceState.NotRunning)),
        new("13-setup-limited", () => Setup(ServiceState.Limited)),
        new("13-settings-limited", () => App(app => { app.Settings.Service = ServiceState.Limited; app.OpenSettings.Execute(null); }), Narrow),
        new("14-tray", () => Flyout(app => Connect(app.Profiles[0])), 408, 420, 2, false, "The flyout in the notification area"),
        new("14-tray-two", () => Flyout(Several(2)), 408, 420, 2, false),
        new("14-tray-three", () => Flyout(app =>
        {
            Several(3)(app);
            Reconnect(app.Profiles[2], new Connection.Reconnecting(12), 2);
        }), 408, 420, 2, false, "Several connections in the notification area"),
        new("14-tray-three-up", () => Flyout(Several(3)), 408, 420, 2, false),
        new("14-tray-not-connected", () => Flyout(app => Failed(app.Profiles[1], new(FailureKind.Unreachable))), 408, 420, 2, false),
        new("14-tray-long-names", () =>
        {
            var app = WithLongNames();
            Connect(app.Profiles[0]);
            return Desk(new FlyoutView { DataContext = app });
        }, 408, 420, 2, false),
        new("14-tray-empty", () => Desk(new FlyoutView { DataContext = ExampleData.App(Now, isEmpty: true) }), 408, 200, 2, false),
        new("15-notifications", Notifications, 420, 640, 2, false, "Notifications (drawn by Windows)"),
        new("17-ask-both", () => Ask(true, true), Title: "Connect, when something is not saved"),
        new("17-ask-both-typed", () => Ask(true, true, question => (question.Password, question.Code) = ("correct horse", "482 913"))),
        new("17-ask-password", () => Ask(true, false)),
        new("17-ask-code-narrow", () => Ask(false, true), Narrow),
        new("18-account", () => Account(0), Title: "An account without a VPN"),
        new("18-account-copied", () => Account(0, p => p.PasswordAloneCopied = true)),
        new("18-account-narrow", () => Account(0), Narrow),
        new("18-account-no-code", () => Account(1)),
        new("18-account-only-code", () => Account(2)),
        new("18-account-unreadable", () => Account(0, p => p.Connection = new Connection.Failed(new(FailureKind.Unreadable)))),
        new("18-account-add", () => App(app => { app.StartAdd(); app.StartAccount(); }), Title: "A new account"),
        new("18-account-add-narrow", () => App(app => { app.StartAdd(); app.StartAccount(); }), Narrow),
        new("18-account-add-qr-looking", () => App(app =>
        {
            app.StartAdd();
            app.StartAccount();
            ((AccountState)app.Dialog!).Secret.StartReading();
        })),
        new("18-account-add-qr-drop", () => App(app => { app.StartAdd(); app.StartAccount(); }),
            After: view => Drag(view, "code.png", RawDragEventType.DragEnter, RawDragEventType.DragOver)),
        new("18-account-edit-new-secret", () => Account(0, p =>
        {
            p.Edit.Execute(null);
            ((AccountState)p.App.Dialog!).Secret.Remove.Execute(null);
        })),
        new("18-account-edit", () => Account(0, p => p.Edit.Execute(null)), Height: 760),
        new("18-account-edit-remove-password-narrow", () => Account(1, p =>
        {
            p.Edit.Execute(null);
            ((AccountState)p.App.Dialog!).RemovesPassword = true;
        }), Narrow),
        new("18-account-edit-secret-lost", () => Account(0, p =>
        {
            (p.HasSecret, p.Code) = (true, null);
            p.Connection = new Connection.Failed(new(FailureKind.Unreadable));
            p.Edit.Execute(null);
        })),
        new("18-account-delete", () => Account(0, p => p.Delete.Execute(null))),
        new("18-account-tray", () => Desk(new FlyoutView { DataContext = WithAccounts() }), 408, 560, 2, false),
        new("21-hello-page", () => Hello()),
        new("21-hello-page-narrow", () => Hello(), Narrow),
        new("21-hello-shown", () => Hello(p => p.ShowCode.Execute(null))),
        new("21-hello-asking", () => Hello(p => p.IsAsking = true)),
        new("21-hello-confirming", () => Hello(p => p.Connection = new Connection.Confirming("vpn.example.com:1194"))),
        new("21-hello-confirming-narrow", () => Hello(p => p.Connection = new Connection.Confirming(string.Format(Texts.ServerAndMore, "gateway-frankfurt.vpn.example.com:1194", 2))), Narrow),
        new("21-hello-connected", () => Hello(Connect)),
        new("21-hello-unavailable", () => Hello(p => Failed(p, new(FailureKind.NotConfirmed, Refused: Refusal.Unavailable), FailureCard.WhyRefused(Refusal.Unavailable)))),
        new("21-hello-key-lost", () => Hello(p => Failed(p, new(FailureKind.NotConfirmed, Refused: Refusal.KeyLost), FailureCard.WhyRefused(Refusal.KeyLost)))),
        new("21-hello-altered", () => Hello(p => Failed(p, new(FailureKind.NotConfirmed, Refused: Refusal.Altered), FailureCard.WhyRefused(Refusal.Altered)))),
        new("21-hello-dropped", () => Hello(p => { p.Reconnects = true; Failed(p, new(FailureKind.Dropped, Stopped: StopReason.NeedsConfirmation), Texts.StoppedConfirm); })),
        new("21-hello-edit-off", () => Profile(p => p.Edit.Execute(null)), Height: 860),
        new("21-hello-edit-on", () => Profile(p => { p.Edit.Execute(null); ((EditState)p.App.Dialog!).IsProtected = true; }), Height: 860),
        new("21-hello-edit-on-narrow", () => Profile(p => { p.Edit.Execute(null); ((EditState)p.App.Dialog!).IsProtected = true; }), Narrow, After: ScrollToEnd),
        new("21-hello-edit-protected", () => Hello(p => p.Edit.Execute(null)), Height: 860),
        new("21-hello-edit-not-set-up", () => Profile(p => { p.Edit.Execute(null); ((EditState)p.App.Dialog!).IsHelloThere = false; }), Height: 860),
        new("21-hello-edit-waiting", () => Hello(p => { p.Edit.Execute(null); Wait((EditState)p.App.Dialog!); }), Height: 860),
        new("21-hello-edit-waiting-narrow", () => Hello(p => { p.Edit.Execute(null); Wait((EditState)p.App.Dialog!); }), Narrow, After: ScrollToEnd),
        new("21-hello-edit-cancelled", () => Hello(p => { p.Edit.Execute(null); ((EditState)p.App.Dialog!).Problem = Texts.HelloCancelled + " " + Texts.NothingSaved; }), Height: 860),
        new("21-hello-account", () => Account(0, p => (p.IsProtected, p.HasSecret, p.Code) = (true, true, null))),
        new("21-hello-account-edit", () => Account(0, p => p.Edit.Execute(null)), Height: 860),
        new("21-hello-account-unavailable", () => Account(0, p =>
        {
            (p.IsProtected, p.HasSecret, p.Code) = (true, true, null);
            p.Connection = new Connection.Failed(new(FailureKind.NotConfirmed, Refused: Refusal.Unavailable));
        })),
        new("21-hello-tray", () => Flyout(app =>
        {
            var p = app.Profiles[0];
            (p.IsProtected, p.HasSecret, p.Code) = (true, true, null);
            Connect(p);
        }), 408, 420, 2, false),
        new("21-hello-tray-confirming", () => Flyout(app =>
        {
            var p = app.Profiles[0];
            (p.IsProtected, p.HasSecret, p.Code) = (true, true, null);
            p.Connection = new Connection.Confirming("vpn.example.com:1194");
        }), 408, 420, 2, false),
        new("16-keyboard-main-button", () => Profile(), After: view => Tab(view, 6)),
        new("16-keyboard-list", () => Profile(), After: view => Tab(view, 2)),
        new("16-keyboard-switch", () => App(app => app.OpenSettings.Execute(null)), After: view => Tab(view, 5)),
        new("16-keyboard-field", () => App(app => app.ShowReview(ExampleData.Review(app))), After: view => Tab(view, 5))
    ];

    /// Protected, with its code hidden.
    private static Control Hello(Action<ProfileState>? change = null) => Profile(p =>
    {
        (p.IsProtected, p.HasSecret, p.Code) = (true, true, null);
        change?.Invoke(p);
    });

    /// As while Windows asks.
    private static void Wait(EditState edit) => _ = edit.Saving(() => new TaskCompletionSource<bool>().Task);

    private static Control Window(AppState app) => new MainView { DataContext = app };

    private static Control App(Action<AppState> change)
    {
        var app = ExampleData.App(Now);
        change(app);
        return Window(app);
    }

    private static Control Profile(Action<ProfileState>? change = null) => App(app => change?.Invoke(app.Profiles[0]));

    private static Control Select(int index) => App(app => app.Selected = app.Profiles[index]);

    private static void Connect(ProfileState profile)
    {
        profile.Connection = ExampleData.Up(Since);
        profile.Activity = ExampleData.ConnectedActivity(profile, Since);
    }

    /// A connection that dropped and is made again.
    private static void Reconnect(ProfileState profile, Connection connection, int number)
    {
        Connect(profile);
        profile.Reconnects = true;
        profile.Reconnect = new(number);
        profile.Connection = connection;
        profile.LastEnd = new(Now.AddSeconds(-20), true, Texts.Detail_server_lost);
        profile.Activity =
        [
            .. profile.Activity, new(Now.AddSeconds(-20), string.Format(Texts.ActivityDropped, Texts.Detail_server_lost), Tone.Bad),
            connection is Connection.Reconnecting { Seconds: null } ? new(Now.AddSeconds(-20), Texts.ActivityNoNetwork, Tone.Waiting)
                : new(Now.AddSeconds(-20), string.Format(Texts.ActivityReconnecting, 5, 1, State.Reconnect.MaxTries), Tone.Waiting)
        ];
    }

    private static IEnumerable<Scene> Reconnecting(string suffix, int width = 1080) =>
    [
        new($"19-reconnect-waiting{suffix}", () => Profile(p => Reconnect(p, new Connection.Reconnecting(12), 2)), width),
        new($"19-reconnect-no-network{suffix}", () => Profile(p => Reconnect(p, new Connection.Reconnecting(null), 1)), width),
        new($"19-reconnect-trying{suffix}", () => Profile(p => Reconnect(p, new Connection.Connecting(), 2)), width),
        new($"19-reconnect-code{suffix}", () => Profile(p => Reconnect(p, new Connection.WaitingForCode(4), 2)), width),
        new($"19-reconnect-gave-up{suffix}", () => GaveUp(new(FailureKind.Unreachable, Reason: Texts.Detail_server_lost, Stopped: StopReason.TriesUsed)), width),
        new($"19-reconnect-refused{suffix}", () => GaveUp(new(FailureKind.SignInRejected, true, "AUTH_FAILED", 26, Stopped: StopReason.Refused)), width),
        new($"19-reconnect-unstable{suffix}", () => GaveUp(new(FailureKind.Dropped, true, Texts.Detail_server_lost, Stopped: StopReason.Unstable)), width),
        new($"19-reconnect-unwanted{suffix}", () => GaveUp(new(FailureKind.Dropped, true, Texts.DetailNetworkChanged, Stopped: StopReason.Unwanted)), width),
        new($"19-reconnect-codes{suffix}", () => GaveUp(new(FailureKind.Other, Stopped: StopReason.CodesInDoubt)), width),
        new($"19-reconnect-moved{suffix}", () => Profile(p =>
        {
            Reconnect(p, new Connection.Reconnecting(2), 1);
            p.LastEnd = new(Now.AddSeconds(-20), true, Texts.DetailNetworkChanged);
            p.Activity = [.. p.Activity.Select(entry => entry with { Text = entry.Text.Replace(Texts.Detail_server_lost, Texts.DetailNetworkChanged) })];
        }), width)
    ];

    private static Control GaveUp(Failure failure) => Profile(p =>
    {
        Reconnect(p, new Connection.Connecting(), 10);
        p.Reconnect = null;
        p.Connection = new Connection.Failed(failure);
        p.Log(Now, FailureCard.WhyStopped(failure.Stopped!.Value), Tone.Bad);
    });

    private static Control ReconnectNotifications()
    {
        var profile = ExampleData.App(Now).Profiles[0];
        Reconnect(profile, new Connection.Reconnecting(5), 1);
        var first = Notice.Reconnecting(profile);
        profile.Connection = new Connection.Reconnecting(null);
        var offline = Notice.Reconnecting(profile);
        List<Notice> notices = [first, offline];
        foreach (var reason in new[] { StopReason.TriesUsed, StopReason.InDoubt, StopReason.Unwanted, StopReason.CodesInDoubt })
        {
            profile.Connection = new Connection.Failed(new(FailureKind.Other, Stopped: reason));
            notices.Add(Notice.NotReconnected(profile));
        }
        var list = new StackPanel { Spacing = 12, Width = 364 };
        list.Children.AddRange(notices.Select(notice => new Toast { DataContext = notice }));
        return Desk(list);
    }

    private static void LeaveOut(ProfileState profile) => profile.LeftOut = [new(14, "block-outside-dns"), new(15, "register-dns")];

    private static void Ask(ProfileState profile, bool password, bool code)
    {
        (profile.AsksPassword, profile.AsksCode, profile.HasPassword) = (password, code, !password);
        if (code) profile.Code = null;
    }

    private static Control Ask(bool password, bool code, Action<CredentialQuestion>? change = null) => Profile(p =>
    {
        Ask(p, password, code);
        p.App.Connect(p);
        change?.Invoke((CredentialQuestion)p.App.Dialog!);
    });

    /// With a user name, a password and a code, then without the code, then the code alone.
    private static AppState WithAccounts()
    {
        var app = ExampleData.App(Now);
        ExampleData.AddAccount(app, "Mail", Now, "alice@example.com", hasPassword: true, hasCode: true);
        ExampleData.AddAccount(app, "Printer", Now, "alice", hasPassword: true);
        ExampleData.AddAccount(app, "Issue tracker", Now, hasCode: true);
        return app;
    }

    private static Control Account(int index, Action<ProfileState>? change = null)
    {
        var app = WithAccounts();
        app.Selected = app.Profiles.Where(profile => profile.IsAccount).ElementAt(index);
        change?.Invoke(app.Selected!);
        return Window(app);
    }

    private static AppState Waiting()
    {
        var now = Now.AddSeconds(14);
        var app = ExampleData.App(now);
        var profile = app.Profiles[0];
        profile.Connection = new Connection.WaitingForCode(4);
        profile.Activity =
        [
            new(now, string.Format(Texts.ActivityConnecting, profile.Server, profile.Transport)),
            new(now, string.Format(Texts.ActivityWaiting, CodeState.Half(profile.Code!.Current), 4), Tone.Waiting)
        ];
        return app;
    }

    private static void Failed(ProfileState profile, Failure failure, string text = "", int secondsAgo = 8)
    {
        profile.Connection = new Connection.Failed(failure);
        var began = Now.AddSeconds(-secondsAgo - 1);
        List<ActivityEntry> activity = [new(began, string.Format(Texts.ActivityConnecting, profile.Server, profile.Transport))];
        if (failure.SignInSent) activity.Add(new(began.AddSeconds(1), ExampleData.Sending(profile, began.AddSeconds(1))));
        activity.Add(new(began.AddSeconds(3), text, failure.Kind is FailureKind.InUse or FailureKind.SignInExpired ? Tone.Waiting : Tone.Bad));
        profile.Activity = activity;
    }

    private static Control Fail(Failure failure, string text, int secondsAgo = 8) => Profile(p => Failed(p, failure, text, secondsAgo));

    private static AppState WithLongNames()
    {
        var app = ExampleData.App(Now, isEmpty: true);
        ExampleData.Add(app, Long, "frankfurt-production-gateway.vpn.example.com:1194", Now);
        ExampleData.Add(app, "Work", "vpn.example.com:1194", Now);
        ExampleData.Add(app, "Acme-Datacenter-Without-Any-Spaces-In-Its-Name", "vpn2.example.com:1194", Now);
        app.ShowProfile();
        return app;
    }

    private static Control LongNames()
    {
        var app = WithLongNames();
        var profile = app.Profiles[0];
        profile.UserName = "alice.with-a-long-user-name@engineering.example.com";
        Connect(profile);
        return Window(app);
    }

    private const string OutsideFile = @"C:\Users\alice\Documents\Acme\certificates\alice.key";

    private static void Fill(ReviewState review, AppState app)
    {
        review.Secret.Code = ExampleData.Code("New", Now);
        app.ShowReview(review);
    }

    private static ReviewState Refuse(ReviewState review, string why)
    {
        review.Secret.Refuse(why);
        return review;
    }

    private static Control Flyout(Action<AppState> change)
    {
        var app = ExampleData.App(Now);
        change(app);
        return Desk(new FlyoutView { DataContext = app });
    }

    private static Control Notifications()
    {
        var profile = ExampleData.App(Now).Profiles[0];
        Connect(profile);
        var up = Notice.Connected(profile);
        Failed(profile, new(FailureKind.Unreachable));
        var notices = new[] { up, Notice.Dropped(profile), Notice.SignInExpired(profile), Notice.Failed(profile) };
        var list = new StackPanel { Spacing = 12, Width = 364 };
        list.Children.AddRange(notices.Select(notice => new Toast { DataContext = notice }));
        return Desk(list);
    }

    /// To be shown with `ScrollToEnd`: the updates are the last of it.
    private static Control Settings(Action<SettingsState> change, ReleaseVersion? version = null) => App(app =>
    {
        var settings = app.Settings;
        (settings.InstallsUpdates, settings.NewVersion, settings.Update, settings.LastUpdateCheck) = (true, version ?? new(1, 9, 0), UpdateState.Available, Now);
        change(settings);
        app.OpenSettings.Execute(null);
    });

    /// The first ones of the example are connected, each with networks of its own.
    private static Action<AppState> Several(int count) => app =>
    {
        for (var i = 0; i < count; i++)
        {
            var profile = app.Profiles[i];
            Connect(profile);
            if (i > 0) profile.Connection = profile.Up! with { Address = $"10.{40 + i}.0.6", Routes = [$"10.{40 + i}.0.0/24"], DnsServers = [], DnsDomains = [] };
        }
    };

    private static Control Overlap(Func<ProfileState, Overlap> make, int count = 1, AppState? app = null)
    {
        app ??= ExampleData.App(Now);
        Several(count)(app);
        var profile = app.Selected = app.Profiles[count];
        app.Dialog = new OverlapQuestion(profile, [.. app.Profiles.Take(count).Select(make)], Agreed.Nothing, app);
        return Window(app);
    }

    private static Control Update(Action<SettingsState> change, ReleaseVersion? version = null) => App(app =>
    {
        Several(2)(app);
        (app.Settings.NewVersion, app.Settings.InstallsUpdates, app.Settings.Update, app.Settings.LastUpdateCheck) = (version ?? new(1, 9, 0), true, UpdateState.Available, Now);
        change(app.Settings);
    });

    private static Control UpdateQuestion(int count = 1) => App(app =>
    {
        Several(count)(app);
        (app.Settings.InstallsUpdates, app.Settings.NewVersion, app.Settings.Update, app.Settings.LastUpdateCheck) = (true, new(1, 9, 0), UpdateState.Available, Now);
        app.OpenSettings.Execute(null);
        app.Dialog = new UpdateQuestion(app.Connections, app);
    });

    private static Control Quit(Action<QuitQuestion, AppState>? change = null, int count = 1) => App(app =>
    {
        Several(count)(app);
        var question = new QuitQuestion(app.Connections, app, app.Actions);
        change?.Invoke(question, app);
        app.Dialog = question;
    });

    private static Control Setup(ServiceState problem) =>
        App(app => app.ShowSetup(new SetupState(problem, app.Actions) { UserName = @"ACME\alice" }));

    private static Control Desk(Control view) => new Desk { Content = view };

    private static void Tab(TopLevel view, int times)
    {
        for (var i = 0; i < times; i++) view.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
    }

    private static ComboBox Period(TopLevel view) => Pictures.Find<ComboBox>(view).Single(field => field.Name == "PeriodField");

    /// A file from another program, over the middle of the window.
    public static void Drag(TopLevel view, string name, params RawDragEventType[] events)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(DraggedFile.At(Path.Combine(Path.GetTempPath(), name))));
        foreach (var type in events) view.DragDrop(new Point(view.Width / 2, view.Height / 2), type, data, DragDropEffects.Copy);
    }

    private static void ScrollToEnd(TopLevel view) => Pictures.Find<ScrollViewer>(view).Last(viewer => viewer.Extent.Height > viewer.Viewport.Height).ScrollToEnd();
}
