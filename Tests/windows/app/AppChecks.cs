using System.Reflection.Emit;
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
        ("a code is cleared later when the clipboard is in use at its time", ClearedLater),
        ("a copy that does not work leaves the one before its time", OldCopyKeepsTime),
        ("quitting waits a little for the clipboard", QuitClears),
        ("details do not name the user, and stay out of the history", DetailsNameNobody),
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
        ("the app asks GitHub for updates, and a time server only for a command", OwnConnections),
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

    private static void ClearedLater()
    {
        var world = new World();
        world.Actions.CopyPasswordAndCode(world.Add());
        world.Pass(59);
        world.Clipboard.IsLocked = true;
        world.Pass(300);
        That(world.Clipboard.Text != null, "a clipboard in use was cleared");
        world.Clipboard.IsLocked = false;
        world.Pass(1.5);
        That(world.Clipboard.Text == null, "it stays for good");
    }

    private static void OldCopyKeepsTime()
    {
        var world = new World();
        var work = world.Add();
        world.Actions.CopyCode(work);
        world.Pass(30);
        world.Clipboard.IsLocked = true;
        world.Actions.CopyCode(work);
        world.Clipboard.IsLocked = false;
        world.Pass(31);
        That(world.Clipboard.Text == null, "the first one stays for good");
    }

    private static void QuitClears()
    {
        var world = new World();
        var work = world.Add();
        world.Actions.CopyCode(work);
        world.Clipboard.IsLocked = true;
        world.Actions.Quit();
        world.Pass(3);
        That(!world.Desktop.HasExited, "it ends with the code on the clipboard");
        world.Connect(work);
        That(!work.IsActive, "it still connects");
        world.Clipboard.IsLocked = false;
        world.Pass(0.5);
        That(world.Desktop.HasExited && world.Clipboard.Text == null, "it does not go on");

        world = new World();
        world.Actions.CopyCode(world.Add());
        world.Clipboard.IsLocked = true;
        world.Actions.Quit();
        world.Pass(11);
        That(world.Desktop.HasExited, "another program can keep it from ending");
    }

    private static void DetailsNameNobody()
    {
        foreach (var (user, said, shown) in new[]
        {
            ("alice", "AUTH_FAILED,user Alice is locked", "AUTH_FAILED,user ••• is locked"), (@"ACME\alice", "no alice in ACME", "no ••• in ACME"),
            ("alice@corp.example", "user=alice@corp.example (alice)", "user=••• (•••)"), ("a", "AUTH_FAILED,a bad account: a", "AUTH_FAILED,••• bad account: •••")
        })
        {
            var world = new World();
            var review = world.Review();
            (review.Name, review.UserName, review.Password) = ("Work", user, Password);
            review.Add.Execute(null);
            var work = world.Find("Work");
            world.Service.AnswerConnect(new("sign_in_refused", said, true));
            world.Connect(work);
            world.Actions.CopyDetails(work);
            That(world.Clipboard.Text!.Contains(shown) && !world.Clipboard.Text.Contains(said), $"{user}: {world.Clipboard.Text}");
            That(world.Clipboard.IsSecret, "they are for the history and the cloud");
            world.Pass(300);
            That(world.Clipboard.Text != null, "they are cleared like a code");
        }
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
            world.Service.Status = new("disconnected", "ping-exit", Reason: Reasons.ServerLost);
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
        world.Service.AnswerConnect(new("connect_failed", Reason: Reasons.Timeout));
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
        That(setup.Steps.Count == 1, "there is more to do than to be added");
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

    private static void OwnConnections()
    {
        // `System.Net.Primitives` only has addresses, and `NetworkInformation` tells about the adapters. What connects is in the others.
        string[] harmless = ["System.Net.Primitives", "System.Net.NetworkInformation"], connecting = ["System.Net.Http", "System.Net.Sockets", "System.Net.NameResolution"];
        const System.Reflection.BindingFlags all = (System.Reflection.BindingFlags)(-1) & ~System.Reflection.BindingFlags.IgnoreReturn;
        // The compiler makes a class of its own for an asynchronous method, and perhaps one in that.
        static Type Written(Type type) => type.DeclaringType is { } outer ? Written(outer) : type;
        var codes = typeof(OpCodes).GetFields().Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => code.Value);
        // Step by step, because any other four bytes of the code can look like the number of a member.
        IEnumerable<int> TokensIn(byte[] code)
        {
            for (var at = 0; at < code.Length;)
            {
                var step = codes[code[at] == 0xFE ? (short)(0xFE00 | code[at + 1]) : code[at]];
                at += step.Size;
                if (step.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok) yield return BitConverter.ToInt32(code, at);
                at += step.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(code, at),
                    _ => 4
                };
            }
        }
        foreach (var assembly in new[] { typeof(App).Assembly, typeof(PipeClient).Assembly })
        {
            var found = assembly.GetReferencedAssemblies().Select(name => name.Name!).Where(name => name.StartsWith("System.Net") || name.Contains("Telemetry")).Except([.. harmless, .. assembly == typeof(App).Assembly ? connecting : []]);
            Same("", string.Join(", ", found), $"network parts in {assembly.GetName().Name}");
            using var file = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(assembly.Location));
            var data = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(file);
            That(!data.TypeReferences.Any(type => data.GetString(data.GetTypeReference(type).Name) == "Ping"), "it can ask servers whether they are there");
            if (assembly != typeof(App).Assembly) continue;
            // Everything that is called there, and who calls it.
            var calls = data.MemberReferences.Where(member => data.GetMemberReference(member).Parent is { Kind: System.Reflection.Metadata.HandleKind.TypeReference } parent
                && data.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)parent).ResolutionScope is { Kind: System.Reflection.Metadata.HandleKind.AssemblyReference } scope
                && connecting.Contains(data.GetString(data.GetAssemblyReference((System.Reflection.Metadata.AssemblyReferenceHandle)scope).Name)))
                .Select(member => System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(member)).ToHashSet();
            That(calls.Count > 0, "nothing was found");
            var callers = assembly.GetTypes().Where(type => type.GetMethods(all).Cast<System.Reflection.MethodBase>().Concat(type.GetConstructors(all)).Where(method => method.DeclaringType == type)
                .Any(method => method.GetMethodBody()?.GetILAsByteArray() is { } code && TokensIn(code).Any(calls.Contains)));
            Same("Computer GitHubReleases", string.Join(' ', callers.Select(type => Written(type).Name).Distinct().Order()), "what connects");
        }
        Same("https://api.github.com/repos/PassTunnel/passtunnel/releases", GitHubReleases.Address, "address");
    }

    private static void TextsFit()
    {
        var resources = Texts.ResourceManager.GetResourceSet(System.Globalization.CultureInfo.InvariantCulture, true, true)!;
        foreach (System.Collections.DictionaryEntry entry in resources) _ = string.Format((string)entry.Value!, "a", "b", "c", "d");
        // Each code the service documents has words of its own.
        foreach (var code in new[]
        {
            "sign_in_unavailable", "credentials_missing", "credentials_not_supported", "credentials_not_allowed", "untrusted_path",
            "openvpn_not_supported", "adapter_missing", "adapter_in_use", "adapter_not_usable", "driver_not_supported", "address_not_allowed", "mtu_not_allowed", "topology_not_supported", "route_conflict",
            "route_not_allowed", "dns_not_allowed", "dns_not_supported", "dns_not_reachable", "dns_conflict", "unidentified_client", "restricted_client", "membership_unknown", "no_pipe_for_new_members", "cleanup_failed", "busy", "internal_error"
        }) That(Failures.Explain(new(code), false, false).Reason != string.Format(Texts.ReasonUnknown, code) + ".", $"no words for {code}");
    }
}
