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
        ("window: whatever the registry has", Strange)
    ];

    private static void Works()
    {
        var watch = new Watch();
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
            var watch = new Watch();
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
        var watch = new Watch();
        Is(Stage.Opening, watch, Done, true, 10);
        Is(Stage.Opening, watch, Done, true, 40);
        Is(Stage.Over, watch, Done, true, 41);
    }

    private static void HasLimit()
    {
        var watch = new Watch();
        Is(Stage.Installing, watch, AtWork, false, 40 * 60);
        Is(Stage.Over, watch, AtWork, false, 40 * 60 + 1);
    }

    private static void Strange()
    {
        foreach (var last in new[] { null, "", "1.9.0", "1.9.0 0", "a b c d" }) Is(Stage.Installing, new(), last, false, 100);
        if (Watch.VersionOf(AtWork)?.ToString() != "1.9.0" || Watch.VersionOf("<b> - x") != null || Watch.VersionOf(null) != null) throw new CheckFailed("the version");
    }

    private static void Is(Stage expected, Watch watch, string? last, bool appRuns, int seconds)
    {
        var stage = watch.Look(last, appRuns, TimeSpan.FromSeconds(seconds));
        if (stage != expected) throw new CheckFailed($"\"{last}\" after {seconds} s: {stage}, expected {expected}");
    }
}
