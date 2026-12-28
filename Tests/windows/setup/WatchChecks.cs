using PassTunnel.UpdateWindow;

namespace PassTunnel.Setup.Checks;

/// When the window that stays during an update says what, and when it closes by itself.
internal static class WatchChecks
{
    private const string AtWork = "1.9.0 - 2026-12-23T10:00:00Z", Done = "1.9.0 0 2026-12-23T10:01:00Z", Failed = "1.9.0 1 2026-12-23T10:01:00Z";

    public static readonly (string, Action)[] All =
    [
        ("window: an update that works", Works),
        ("window: nobody opens the app", NotOpened),
        ("window: an app that does not close it", NotClosed),
        ("window: it does not stay for ever", HasLimit),
        ("window: one that opens the app", OpensApp),
        ("window: a setup that was ended in the middle", CutOff),
        ("window: whatever the registry has", Strange)
    ];

    private static void Works()
    {
        var watch = new Watch(opensApp: false);
        // The app that has opened it is still there for a moment.
        Is(Stage.Installing, watch, AtWork, true, 0);
        Is(Stage.Installing, watch, AtWork, false, 90);
        Is(Stage.Opening, watch, Done, false, 91);
        Is(Stage.Opening, watch, Done, true, 95);
    }

    private static void NotOpened()
    {
        foreach (var (end, stage) in new[] { (Done, Stage.Installed), (Failed, Stage.NotInstalled) })
        {
            var watch = new Watch(opensApp: false);
            Is(Stage.Installing, watch, AtWork, false, 60);
            Is(Stage.Opening, watch, end, false, 61);
            Is(Stage.Opening, watch, end, false, 101);
            Is(stage, watch, end, false, 102);
            // The user does it.
            Is(Stage.Opening, watch, end, true, 200);
            Is(Stage.Over, watch, end, true, 231);
        }
    }

    private static void NotClosed()
    {
        var watch = new Watch(opensApp: false);
        Is(Stage.Opening, watch, Done, true, 10);
        Is(Stage.Opening, watch, Done, true, 40);
        Is(Stage.Over, watch, Done, true, 41);
    }

    private static void OpensApp()
    {
        foreach (var end in new[] { Done, Failed })
        {
            var watch = new Watch(opensApp: true);
            Is(Stage.Installing, watch, AtWork, false, 60);
            Is(Stage.Opening, watch, end, false, 61);
            Is(Stage.Opening, watch, end, false, 73);
            // Once, and if that does not work, the user can.
            Is(Stage.OpensApp, watch, end, false, 74);
            Is(Stage.Opening, watch, end, false, 114);
            Is(end == Done ? Stage.Installed : Stage.NotInstalled, watch, end, false, 115);
        }
        // The setup has done it.
        var known = new Watch(opensApp: true);
        Is(Stage.Opening, known, Done, false, 61);
        Is(Stage.Opening, known, Done, true, 65);
        Is(Stage.Opening, known, Done, true, 73);
        // In the background, so it has to be told to show its window.
        Is(Stage.OpensApp, known, Done, true, 74);
        Is(Stage.Opening, known, Done, true, 90);
        Is(Stage.Over, known, Done, true, 96);
        // Another update.
        Is(Stage.Installing, known, AtWork, false, 97);
        Is(Stage.Opening, known, Done, false, 100);
        Is(Stage.OpensApp, known, Done, false, 113);
    }

    private static void CutOff()
    {
        var watch = new Watch(opensApp: false);
        Is(Stage.Installing, watch, AtWork, false, 60);
        // The next program of it comes.
        Is(Stage.Installing, watch, AtWork, false, 61, setupRuns: false);
        Is(Stage.Installing, watch, AtWork, false, 70);
        Is(Stage.Installing, watch, AtWork, false, 71, setupRuns: false);
        Is(Stage.Installing, watch, AtWork, false, 86, setupRuns: false);
        Is(Stage.CutOff, watch, AtWork, false, 87, setupRuns: false);
        Is(Stage.Over, watch, AtWork, true, 90, setupRuns: false);
    }

    private static void HasLimit()
    {
        var watch = new Watch(opensApp: false);
        Is(Stage.Installing, watch, AtWork, false, 40 * 60);
        Is(Stage.Over, watch, AtWork, false, 40 * 60 + 1);
    }

    private static void Strange()
    {
        foreach (var last in new[] { null, "", "1.9.0", "1.9.0 0", "a b c d" }) Is(Stage.Installing, new(opensApp: false), last, false, 100);
        if (Watch.VersionOf(AtWork)?.ToString() != "1.9.0" || Watch.VersionOf("<b> - x") != null || Watch.VersionOf(null) != null) throw new CheckFailed("the version");
    }

    private static void Is(Stage expected, Watch watch, string? last, bool appRuns, int seconds, bool setupRuns = true)
    {
        var stage = watch.Look(last, appRuns, setupRuns, TimeSpan.FromSeconds(seconds));
        if (stage != expected) throw new CheckFailed($"\"{last}\" after {seconds} s: {stage}, expected {expected}");
    }
}
