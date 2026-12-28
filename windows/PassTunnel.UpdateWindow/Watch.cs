using System.Globalization;
using PassTunnel.Shared;

namespace PassTunnel.UpdateWindow;

public enum Stage
{
    Installing,

    /// The setup is done, or has gone back, and opens the app.
    Opening,

    /// This program opens the app, because the user wanted to see it. One that runs without its window shows it then.
    OpensApp,

    /// Nobody has opened the app. The user can.
    Installed, NotInstalled,

    /// The setup was ended in the middle.
    CutOff,

    /// There is nothing to show any more.
    Over
}

/// Where the update is, from what the setup writes down for everybody and whether the app runs. The app that opens closes this program itself as soon as it
/// can be seen, so the times here are only for when it does not.
/// <param name="opensApp">The user has opened the app while the setup was at work. The setup does not know of that one, which had to end.</param>
public sealed class Watch(bool opensApp)
{
    /// Setup looks for ten seconds whether the app is there, and Windows can take its time with a new program.
    public static readonly TimeSpan UntilOpen = TimeSpan.FromSeconds(40);

    /// The setup has opened the app by then if it is going to.
    public static readonly TimeSpan UntilOpenedBySetup = TimeSpan.FromSeconds(12);

    /// For an app that runs and has not closed this program.
    public static readonly TimeSpan UntilSeen = TimeSpan.FromSeconds(30);

    /// For a setup that does not run any more and has not written down how it ended. Between two of its programs there can be a moment without one.
    public static readonly TimeSpan UntilGone = TimeSpan.FromSeconds(15);

    /// The setup ends an installer after 30 minutes, and goes back.
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(40);

    private TimeSpan? endedAt, runsSince, goneSince;
    private bool hasOpened;

    /// <param name="last">`UpdateResult.Last` of the registry: `1.9.0 0 2026-12-23T10:00:00Z`, with `-` in the middle while it works.</param>
    /// <param name="appRuns">In this Windows session.</param>
    /// <param name="setupRuns">Any program of it.</param>
    /// <param name="now">Since this program has started.</param>
    public Stage Look(string? last, bool appRuns, bool setupRuns, TimeSpan now)
    {
        if (now > Limit) return Stage.Over;
        if (CodeOf(last) is not { } code)
        {
            endedAt = runsSince = null;
            hasOpened = false;
            goneSince = setupRuns ? null : goneSince ?? now;
            // An app that is there says itself what has happened.
            return now - goneSince > UntilGone ? appRuns ? Stage.Over : Stage.CutOff : Stage.Installing;
        }
        endedAt ??= now;
        // Also when one runs that has not closed this program: after an update that began by itself the setup opens it without a window.
        if (opensApp && !hasOpened && now - endedAt > UntilOpenedBySetup)
        {
            (hasOpened, endedAt) = (true, now);
            return Stage.OpensApp;
        }
        if (appRuns)
        {
            runsSince ??= now;
            return now - runsSince > UntilSeen ? Stage.Over : Stage.Opening;
        }
        runsSince = null;
        return now - endedAt <= UntilOpen ? Stage.Opening : code == 0 ? Stage.Installed : Stage.NotInstalled;
    }

    public static ReleaseVersion? VersionOf(string? last) => last?.Split(' ') is [var version, _, _] ? ReleaseVersion.Parse(version) : null;

    private static int? CodeOf(string? last) =>
        last?.Split(' ') is [_, var code, _] && int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
}
