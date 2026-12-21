using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// The clipboard, the settings, notifications, the page about the service, and the end.
internal static class AppChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a copied code is marked and cleared as the setting says", Cleared),
        ("what somebody else copied stays", OthersStay),
        ("a second copy has its own time", SecondCopy),
        ("a clipboard in use is no copy", ClipboardInUse),
        ("settings are kept", SettingsKept),
        ("the entry to start with Windows is what Windows has", StartEntry),
        ("a drop is notified, as the setting says", DropNotified),
        ("other news is only for a hidden window", OtherNotices),
        ("a user without the group is told what to do", NoGroup),
        ("a missing service and one that does not run are told apart", ServiceMissing),
        ("the page about the service does not take one away", NotOverWork),
        ("quitting asks when something is connected", QuitAsks),
        ("quitting waits for the disconnect", QuitWaits),
        ("quitting without a connection does not ask", QuitAtOnce),
        ("quitting while it waits for a code sends none", QuitWhileWaiting),
        ("the app has no network access of its own", NoNetwork),
        ("each code of the service has words, and each format fits", TextsFit)
    ];

    private static void Cleared()
    {
        foreach (var (index, seconds) in new[] { (0, 30), (1, 60), (2, 120) })
        {
            var world = new World();
            var work = world.Add();
            world.App.Settings.ClearCodeIndex = index;
            foreach (var isBoth in new[] { false, true })
            {
                if (isBoth) world.Actions.CopyPasswordAndCode(work);
                else world.Actions.CopyCode(work);
                Same((isBoth ? Password : "") + work.Code!.Current, world.Clipboard.Text, "clipboard");
                That(world.Clipboard.IsSecret, "it is not marked as a secret");
                world.Pass(seconds - 0.5);
                That(world.Clipboard.Text != null, "cleared too early");
                world.Pass(1);
                That(world.Clipboard.Text == null, $"not cleared after {seconds} s");
            }
        }
        var ending = new World();
        ending.Actions.CopyCode(ending.Add());
        ending.Actions.Quit();
        That(ending.Clipboard.Text == null, "not cleared when the app ends");
    }

    private static void OthersStay()
    {
        var world = new World();
        world.Actions.CopyCode(world.Add());
        world.Clipboard.Text = "a letter";
        world.Pass(200);
        Same("a letter", world.Clipboard.Text, "clipboard");
        world.Actions.Quit();
        Same("a letter", world.Clipboard.Text, "clipboard after the end");
    }

    private static void SecondCopy()
    {
        var world = new World();
        var work = world.Add();
        world.Actions.CopyCode(work);
        world.Pass(50);
        world.Actions.CopyCode(work);
        world.Pass(50);
        That(world.Clipboard.Text != null, "the first copy's time cleared the second");
        world.Pass(11);
        That(world.Clipboard.Text == null, "not cleared");
    }

    private static void ClipboardInUse()
    {
        var world = new World();
        var work = world.Add();
        world.Clipboard.IsLocked = true;
        world.Actions.CopyCode(work);
        That(!work.CodeCopied, "it says that it was copied");
        world.Clipboard.IsLocked = false;
        world.Actions.CopyCode(work);
        That(work.CodeCopied, "it does not say that it was copied");
        world.Pass(2);
        That(!work.CodeCopied, "it says so for ever");
    }

    private static void SettingsKept()
    {
        var world = new World();
        var settings = world.App.Settings;
        (settings.WaitForFreshCode, settings.NotifyOnDrop, settings.ClearCodeIndex, settings.ThemeIndex) = (false, false, 2, 2);
        world.Restart();
        settings = world.App.Settings;
        Same((false, false, 2, AppTheme.Dark), (settings.WaitForFreshCode, settings.NotifyOnDrop, settings.ClearCodeIndex, settings.Theme), "settings");
        world.Files.Fails = _ => true;
        settings.ThemeIndex = 1;
        Same(AppTheme.Light, settings.Theme, "a setting that cannot be saved still holds");
    }

    private static void StartEntry()
    {
        var world = new World();
        world.App.Settings.StartWithWindows = true;
        That(world.Desktop.StartsWithWindows, "there is no entry");
        world.App.Settings.StartWithWindows = false;
        world.Desktop.RefusesStart = true;
        world.App.Settings.StartWithWindows = true;
        That(!world.App.Settings.StartWithWindows, "the switch says what Windows does not have");
    }

    private static void DropNotified()
    {
        foreach (var isOn in new[] { true, false })
        {
            var world = new World();
            var work = world.Add();
            world.App.Settings.NotifyOnDrop = isOn;
            world.Connect(work);
            world.Service.Status = new("disconnected", "server_lost ping-exit");
            world.Pass(5);
            Same(isOn ? string.Format(Texts.NoticeDropped, "Work") : null, world.Desktop.Notices.SingleOrDefault()?.Title, "notification");
            That(!isOn || world.Desktop.Notices[0].Profile == work, "it does not lead to the profile");
        }
        var ended = new World();
        var other = ended.Add();
        ended.Connect(other);
        ended.Disconnect(other);
        That(ended.Desktop.Notices.Count == 0, "a notification for what the user did");
    }

    private static void OtherNotices()
    {
        var world = new World();
        var work = world.Add();
        world.Desktop.IsWindowVisible = false;
        world.Connect(work);
        Same(string.Format(Texts.ConnectedTo, "Work"), world.Desktop.Notices.Single().Title, "notification");
        world.Disconnect(work);
        world.Pass(30);
        world.Service.AnswerConnect(new("connect_failed", "timeout"));
        world.Connect(work);
        Same(string.Format(Texts.NoticeFailed, "Work"), world.Desktop.Notices.Last().Title, "notification of a failure");
        That(world.Desktop.Notices.All(notice => !notice.Text.Contains("alice") && !notice.Text.Contains(work.Code!.Current)), "a secret is in it");
    }

    private static void NoGroup()
    {
        var world = new World();
        var work = world.Add();
        world.Service.Fail(ServiceState.NoAccess);
        world.Actions.CheckService();
        world.Loop.Settle();
        var setup = world.App.Page as SetupState ?? throw new CheckFailed("no page about it");
        That(setup.CommandText!.StartsWith("net localgroup \"PassTunnel Users\" \"") && setup.CommandText.EndsWith("\" /add"), setup.CommandText);
        setup.CopyCommand.Execute(null);
        That(world.Clipboard.Text == setup.CommandText && !world.Clipboard.IsSecret, "the command is not copied");

        world.App.Selected = work;
        world.Connect(work);
        Same((FailureKind.NoAccess, false), (Failed(work).Kind, Failed(work).SignInSent), "failure of a connect");
        work.Failure!.Facts.Single().Open!.Execute(null);
        That(world.App.Page is SetupState, "the failure does not lead to the page");

        world.Service.Reset();
        world.Pass(4);
        That(world.App.Page == work, "the page stays although it works now");
        Same(ServiceState.Ready, world.App.Settings.Service, "what the settings say");
    }

    private static void ServiceMissing()
    {
        var world = new World();
        world.Service.Fail(ServiceState.NotInstalled);
        world.Actions.CheckService();
        world.Loop.Settle();
        Same(Texts.SetupMissing, (world.App.Page as SetupState)?.Title, "page");
        world.Service.Fail(ServiceState.NotRunning);
        world.Pass(4);
        Same(Texts.NoServiceLong, (world.App.Page as SetupState)?.Title, "page after it was installed");

        // One that has the pipe but never answers.
        world = new World();
        world.Service.AnswersStatus = () => new TaskCompletionSource<Reply>().Task;
        world.Actions.CheckService();
        world.Pass(11);
        Same(Texts.NoServiceLong, (world.App.Page as SetupState)?.Title, "page for one that never answers");
    }

    private static void NotOverWork()
    {
        var world = new World();
        var review = world.Review();
        world.Service.Fail(ServiceState.NotRunning);
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.App.Page == review, "what the user was entering is gone");
        review.Cancel.Execute(null);
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.App.Page is AddState, "it comes again each time");
        That(world.App.Settings.IsServiceStopped, "the settings do not say it");
    }

    private static void QuitAsks()
    {
        var world = new World();
        var work = world.Add();
        world.Connect(work);
        world.Desktop.IsWindowVisible = false;
        world.Actions.Quit();
        world.Loop.Settle();
        var question = world.App.Dialog as QuitQuestion ?? throw new CheckFailed("the user is not asked");
        That(world.Desktop.IsWindowVisible && !world.Desktop.HasExited && work.IsUp, "it does not wait for the answer");
        question.Close.Execute(null);
        world.Pass(5);
        That(!world.Desktop.HasExited && work.IsUp, "No is not taken for an answer");
        world.Actions.Quit();
        ((QuitQuestion)world.App.Dialog!).Quit.Execute(null);
        world.Loop.Settle();
        That(world.Desktop.HasExited, "it does not end");
        Same("not_connected", world.Service.Status.Code, "what the service has");
    }

    private static void QuitWaits()
    {
        var world = new World();
        var work = world.Add();
        world.Connect(work);
        world.Service.Disconnect = () => new TaskCompletionSource<Reply>().Task;
        world.Actions.Quit();
        var question = (QuitQuestion)world.App.Dialog!;
        question.Quit.Execute(null);
        world.Pass(5);
        That(!world.Desktop.HasExited && question.IsDisconnecting, "it ends before the connection does");
        world.Pass(30);
        That(!world.Desktop.HasExited && question.HasFailed, "it does not say that the connection may be there");
        question.Quit.Execute(null);
        world.Loop.Settle();
        That(world.Desktop.HasExited, "the user cannot quit at all");
    }

    private static void QuitAtOnce()
    {
        var world = new World();
        world.Add();
        world.Actions.Quit();
        That(world.Desktop.HasExited && !world.App.HasDialog, "it asks");
    }

    private static void QuitWhileWaiting()
    {
        var world = new World();
        var work = world.Add();
        world.Pass(16);
        world.Connect(work);
        world.Actions.Quit();
        ((QuitQuestion)world.App.Dialog!).Quit.Execute(null);
        world.Loop.Settle();
        That(world.Desktop.HasExited && !world.Service.Connects.Any(), "a code was sent");
    }

    private static void NoNetwork()
    {
        // `System.Net.Primitives` only has addresses. What connects is in the others.
        string[] allowed = ["System.Net.Primitives"];
        foreach (var assembly in new[] { typeof(App).Assembly, typeof(PipeClient).Assembly })
        {
            var found = assembly.GetReferencedAssemblies().Select(name => name.Name!).Where(name => name.StartsWith("System.Net") || name.Contains("Telemetry")).Except(allowed);
            Same("", string.Join(", ", found), $"network parts in {assembly.GetName().Name}");
        }
    }

    private static void TextsFit()
    {
        var resources = Texts.ResourceManager.GetResourceSet(System.Globalization.CultureInfo.InvariantCulture, true, true)!;
        foreach (System.Collections.DictionaryEntry entry in resources) _ = string.Format((string)entry.Value!, "a", "b", "c", "d");
        // Each code the service documents has words of its own.
        foreach (var code in new[]
        {
            "sign_in_unavailable", "credentials_missing", "credentials_not_supported", "credentials_not_allowed", "untrusted_path",
            "openvpn_not_supported", "adapter_missing", "adapter_in_use", "address_not_allowed", "mtu_not_allowed", "topology_not_supported", "route_conflict",
            "route_not_allowed", "dns_not_allowed", "dns_not_supported", "dns_not_reachable", "dns_conflict", "unidentified_client", "cleanup_failed", "busy", "internal_error"
        }) That(Failures.Explain(new(code), false, false).Reason != string.Format(Texts.ReasonUnknown, code) + ".", $"no words for {code}");
    }
}
