using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Whether there is a newer version, and how it gets installed: when the app asks, what it believes, what it sends, and what it starts.
internal static class UpdateChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a newer version is shown, and its page is the project's", NewerShown),
        ("it asks once a day, also over restarts and when nobody answers", OnceADay),
        ("the daily look also reads what the newest release has signed", DailyProof),
        ("it does not ask when that is turned off, unless the user does", TurnedOff),
        ("a clock that was set back does not stop it", ClockSetBack),
        ("what was found stays until it is installed", FoundStays),
        ("an answer that was tampered with is not believed", Tampered),
        ("a release for the Mac alone hides no installer for Windows", MacReleases),
        ("a beta is only shown to whoever has one or wants it", Betas),
        ("turning betas off holds for an answer and a download that are on their way", BetasOffMeanwhile),
        ("many releases for others hide none for Windows, and it does not look for ever", Pages),
        ("a list can be cancelled, and one that comes drop by drop has an end", ListEnds),
        ("the request says nothing about the user, and follows no redirect", Request),
        ("a download follows one redirect, to GitHub's storage", Redirects),
        ("a download that is cut, too long or refused is none", Cut),
        ("one click downloads, checks and starts the update", Clicked),
        ("another version than the clicked one is shown first, and needs a click of its own", OnlyWhatWasClicked),
        ("the version that is shown is the one that is being installed", ShownIsInstalled),
        ("without a valid signature nothing is started", NotSigned),
        ("a signed older version is no update", Downgrade),
        ("another file than the signed one is not started", OtherFile),
        ("what goes wrong is said, and the page is still there", Problems),
        ("a build or a release without a signature only has the page", OnlyPage),
        ("a download can be cancelled", Cancelled),
        ("a yes does not count for a connection that comes later", OldYes),
        ("it does not begin while another user is connected or has the app open, and asks nobody about it", NotForOthers),
        ("an update runs as long as its own programs do", LastRead),
        ("it asks before it ends a connection", AsksFirst),
        ("it asks about a connection that came up meanwhile, and waits for a form", AsksAgain),
        ("with automatic updates turned off, nothing is downloaded or installed without a click", NeverAlone),
        ("an installer that ends without replacing the app is noticed", InstallerEnds),
        ("a click while the command hands over the same update goes on with that one", CommandWasQuicker),
        ("a form that is open keeps an update waiting, which says so and can be cancelled", WaitsForForm),
        ("a click gives the update to the service, and the app leaves when nobody types", ByService),
        ("after a click the app stays and says that it installs, until the setup waits for nothing else", StaysUntilAsked),
        ("the user's own connection ends only when the service wants nothing else", ByServiceConnected),
        ("a yes to the end of a connection is for that one and for no later one", OneYes),
        ("that there is nothing newer is still known after a restart", NothingNewerStays),
        ("only the service installs it, and what it says is said in the app", SaysWhy),
        ("a failure after the app has gone is said when it is back", SaidAfterwards),
        ("after an installation that was cut off the same version is offered again", AfterPowerCut),
        ("the folder of the download is one app's at a time, and is emptied", Folders)
    ];

    internal const double Day = 24 * 60 * 60;

    /// One release, with everything in it that must not be used.
    private static string One(string tag, string? asset = null, string more = "", int id = 5) =>
        $$"""{"tag_name":"{{tag}}","html_url":"https://evil.example.com/","name":"evil",{{more}}"assets":[{"name":"PassTunnel.zip","id":1},{"name":"{{asset ?? $"PassTunnel-{tag.TrimStart('v')}-Windows-x64.exe"}}","id":{{id}},"browser_download_url":"https://evil.example.com/x.exe"},{"name":"PassTunnel-{{tag.TrimStart('v')}}-Windows-x64.update","id":{{id + 1}}}]}""";

    internal static string Answer(string tag, string? asset = null, string more = "") => $"[{One(tag, asset, more)}]";

    internal static readonly byte[] Installer = RandomNumberGenerator.GetBytes(300_000);

    internal static byte[] Signed(string version, byte[] file, ECDsa? signer = null)
    {
        var text = $"PassTunnel update 1\nversion {version}\nplatform windows-x64\nfile PassTunnel-{version}-Windows-x64.exe\nsize {file.Length}\nsha256 {Convert.ToHexStringLower(SHA256.HashData(file))}\n";
        var signature = (signer ?? UpdateSigner).SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Encoding.ASCII.GetBytes($"{text}signature {Convert.ToBase64String(signature)}\n");
    }

    /// GitHub has `Newer`, signed as it should be.
    internal static World Offer(World? world = null)
    {
        world ??= new World();
        world.Releases.Answer = Answer($"v{Newer}");
        (world.Releases.Assets[5], world.Releases.Assets[6]) = (Installer, Signed(Newer.ToString(), Installer));
        return world;
    }

    internal static World OfferBeta()
    {
        var world = Offer();
        world.Releases.Answer = Answer("v9.9.0-beta.2", more: "\"prerelease\":true,");
        world.Releases.Assets[6] = Signed("9.9.0-beta.2", Installer);
        return world;
    }

    private static void Check(World world)
    {
        world.App.Settings.CheckNow.Execute(null);
        world.Loop.Settle();
    }

    private static void NewerShown()
    {
        var world = new World();
        var settings = world.App.Settings;
        That(!settings.HasNewVersion && settings.LastUpdateCheckText.Contains(Texts.Never), "it knows something already");
        world.Releases.Answer = Answer("v9.8.7");
        Check(world);
        Same((UpdateState.Available, Newer), (settings.Update, settings.NewVersion), "update");
        That(settings.UpdateText.Contains("9.8.7") && settings.LastUpdateCheck == Start, "what it says");
        settings.OpenDownload.Execute(null);
        Same("https://github.com/PassTunnel/passtunnel/releases/tag/v9.8.7", world.Desktop.Opened.Single(), "page");

        foreach (var (tag, asset) in new[] { ($"v{world.Own}", (string?)null), ("v0.0.1", null), ("v9.8.8", "PassTunnel-9.8.8.zip") })
        {
            world.Releases.Answer = Answer(tag, asset);
            Check(world);
            Same((UpdateState.UpToDate, false), (settings.Update, settings.HasNewVersion), $"update with {tag}");
        }
    }

    private static void OnceADay()
    {
        foreach (var answer in new[] { Answer("v0.0.1"), null })
        {
            var world = new World { Releases = { Answer = answer } };
            world.Pass(30);
            Same(0, world.Releases.Asked, "asked at once after the start");
            world.Pass(60);
            Same(1, world.Releases.Asked, "asked after the start");
            world.Pass(60 * 60);
            for (var i = 0; i < 5; i++)
            {
                world.Restart();
                world.Pass(120);
            }
            Same(1, world.Releases.Asked, "asked on the first day");
            world.Time.Set(Start.AddSeconds(Day + 120));
            world.Pass(1);
            Same(2, world.Releases.Asked, "asked on the second day");
            Same(answer == null ? UpdateState.Failed : UpdateState.UpToDate, world.App.Settings.Update, "update");
        }
    }

    private static void DailyProof()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (what, statement, installs) in new (string, byte[]?, bool)[]
        {
            ("signed", Signed("9.8.7", Installer), true), ("no answer", null, true), ("another key", Signed("9.8.7", Installer, other), false), ("another version", Signed("9.8.6", Installer), false)
        })
        {
            var world = Offer();
            world.App.Settings.InstallsAutomatically = false;
            if (statement == null) world.Releases.Assets.Remove(6);
            else world.Releases.Assets[6] = statement;
            world.Pass(120);
            Same((true, installs, UpdateState.Available), (world.App.Settings.HasNewVersion, world.App.Settings.ShowsInstall, world.App.Settings.Update), what);
            Same("6", string.Join(' ', world.Releases.Downloaded), $"{what}: downloads");
        }

        // Also when the newest is the installed one. Not when the user asks, and never more than once a day.
        var newest = new World();
        newest.Releases.Answer = Answer($"v{newest.Own}");
        newest.Releases.Assets[6] = Signed(newest.Own.ToString(), Installer);
        Check(newest);
        Same(0, newest.Releases.Downloaded.Count, "downloads when the user asks");
        for (var day = 1; day <= 2; day++)
        {
            newest.Time.Set(Start.AddSeconds(day * (Day + 120)));
            newest.Pass(120);
            Same((day, UpdateState.UpToDate), (newest.Releases.Downloaded.Count, newest.App.Settings.Update), $"day {day}");
        }
        newest.App.Settings.CheckForUpdates = false;
        newest.Time.Set(Start.AddSeconds(5 * Day));
        newest.Pass(120);
        Same(2, newest.Releases.Downloaded.Count, "downloads when it is turned off");
    }

    private static void TurnedOff()
    {
        var world = new World();
        That(world.App.Settings.CheckForUpdates, "it is not on for a new user");
        world.App.Settings.CheckForUpdates = false;
        world.Restart();
        That(!world.App.Settings.CheckForUpdates, "the setting is lost");
        world.Pass(120);
        world.Time.Set(Start.AddSeconds(3 * Day));
        world.Pass(1);
        Same(0, world.Releases.Asked, "asked by itself");
        Check(world);
        Same(1, world.Releases.Asked, "asked by the user");

        // A second click while it waits.
        world.Releases.Waits = new();
        Check(world);
        Check(world);
        Same((2, UpdateState.Checking, false), (world.Releases.Asked, world.App.Settings.Update, world.App.Settings.CanCheckForUpdates), "a second click");
        world.Releases.Waits.SetResult(null);
        world.Loop.Until(() => world.App.Settings.Update == UpdateState.Failed, "the end");
    }

    private static void ClockSetBack()
    {
        var world = new World();
        world.Time.Set(Start.AddYears(5));
        Check(world);
        world.Time.Set(Start);
        world.Restart();
        world.Pass(61);
        Same(2, world.Releases.Asked, "asked");
    }

    private static void FoundStays()
    {
        var world = new World { Releases = { Answer = Answer("v9.8.7") } };
        Check(world);
        world.Restart();
        Same((UpdateState.Available, Newer, true), (world.App.Settings.Update, world.App.Settings.NewVersion, world.App.Settings.ShowsInstall), "after a restart");
        world.Releases.Answer = null;
        Check(world);
        Same((UpdateState.Failed, true), (world.App.Settings.Update, world.App.Settings.HasNewVersion), "without an answer");

        // Installed by now, or the file is not what the app has written.
        foreach (var seen in new[] { "v0.0.1", "v9.8.7/../../../evil", "evil", "" })
        {
            world.Files.Write("updates.json", Encoding.UTF8.GetBytes($$"""{"At":"2026-12-21T09:41:10+00:00","Newer":"{{seen}}"}"""));
            world.Restart();
            That(!world.App.Settings.HasNewVersion, $"\"{seen}\" is shown");
        }
        world.Files.Write("updates.json", "{"u8);
        world.Restart();
        That(world.App.Settings.LastUpdateCheck == null, "a damaged file is believed");
    }

    private static void Tampered()
    {
        var world = new World();
        foreach (var answer in new[]
        {
            "", "null", "\"v9.8.7\"", "{", "{}", "<html>", "[1]", "[null]", "[[]]", new string('[', 5000), One("v9.8.7"), """[{"tag_name":"\ud800","assets":[]}]"""
        })
        {
            world.Releases.Answer = answer;
            Check(world);
            Same((UpdateState.Failed, false), (world.App.Settings.Update, world.App.Settings.HasNewVersion), $"update with {answer}");
        }
        foreach (var answer in new[]
        {
            "[]", "[{}]", """[{"tag_name":9,"assets":[]}]""", """[{"tag_name":"v9.8.7"}]""", """[{"tag_name":"v9.8.7","assets":{}}]""", Answer("9.8.7"), Answer("v9.8"), Answer("v9.8.7.6"), Answer("v9.8.7-beta"), Answer("V9.8.7"), Answer("v9.8.7\\n"), Answer(" v9.8.7"), Answer("v٩.8.7"),
            Answer("v9.8.7/../../../../evil"), Answer("v9.8.7?x=1"), Answer("v999999.0.0"), Answer("v09.8.7"), Answer("https://evil.example.com"),
            Answer("v9.8.7", "PassTunnel-9.8.6-Windows-x64.exe"), Answer("v9.8.7", more: "\"draft\":true,"), Answer("v9.8.7", more: "\"prerelease\":true,"),
            """[{"tag_name":"v9.8.7","assets":[1,null,{},{"name":2},{"name":"evil.exe"}]}]""",
            """[{"tag_name":"v9.8.7","assets":[{"name":"PassTunnel-9.8.7-Windows-x64.exe","id":"5/../evil"}]}]""", """[{"tag_name":"v9.8.7","assets":[{"name":"PassTunnel-9.8.7-Windows-x64.exe","id":-1}]}]"""
        })
        {
            world.Releases.Answer = answer;
            Check(world);
            Same((UpdateState.UpToDate, false), (world.App.Settings.Update, world.App.Settings.HasNewVersion), $"update with {answer}");
        }
        That(world.Desktop.Opened.Count == 0, "a page was opened");
    }

    private static void MacReleases()
    {
        var world = new World();
        world.Releases.Answer = $"[{One("v9.9.1", "PassTunnel-9.9.1.zip")},{One("v9.9.0", "PassTunnel-9.9.0.zip")},{One("v9.8.7")},{One("v9.8.6")}]";
        Check(world);
        Same(Newer, world.App.Settings.NewVersion, "the newest for Windows");
        // The order is GitHub's, and is not believed.
        world.Releases.Answer = $"[{One("v9.8.6")},{One("v9.8.7")},{One("v9.7.0")}]";
        Check(world);
        Same(Newer, world.App.Settings.NewVersion, "the newest of three");
    }

    private static void Betas()
    {
        const string beta = "\"prerelease\":true,";
        var list = $"[{One("v9.9.0-beta.2", more: beta)},{One("v9.9.0-beta.1", more: beta)},{One("v9.8.7")}]";
        var world = new World { Releases = { Answer = list } };
        That(!world.App.Settings.GetsBetas, "betas are on for a stable version");
        Check(world);
        Same(Newer, world.App.Settings.NewVersion, "with a stable version");
        // The user wants them. It asks again without waiting for the next day.
        world.Pass(61);
        var asked = world.Releases.Asked;
        world.App.Settings.GetsBetas = true;
        world.Pass(1);
        Same((asked + 1, new ReleaseVersion(9, 9, 0, 2)), (world.Releases.Asked, world.App.Settings.NewVersion!), "with betas");
        world.Restart();
        That(world.App.Settings.GetsBetas && world.App.Settings.NewVersion is { IsBeta: true }, "the setting is lost");
        world.App.Settings.GetsBetas = false;
        world.Pass(1);
        That(!world.App.Settings.HasNewVersion, "a beta stays although it is not wanted");
        world.Restart();
        That(!world.App.Settings.GetsBetas && !world.App.Settings.HasNewVersion, "a beta is back after a restart");

        // Whoever has a beta hears of the next, and of the version itself.
        world = new World { Own = new(9, 9, 0, 1), Releases = { Answer = list } };
        world.Restart();
        That(world.App.Settings.GetsBetas, "betas are off for a beta");
        Check(world);
        Same(new ReleaseVersion(9, 9, 0, 2), world.App.Settings.NewVersion, "with a beta");
        world.Releases.Answer = $"[{One("v9.9.0")},{list[1..]}";
        Check(world);
        Same(new ReleaseVersion(9, 9, 0), world.App.Settings.NewVersion, "the version after its betas");
        // Not chosen, only taken from the version.
        world.Own = new(9, 9, 0);
        world.App.Settings.NotifyOnDrop = false;
        world.Restart();
        That(!world.App.Settings.GetsBetas, "betas stay on after the beta");
    }

    private static void BetasOffMeanwhile()
    {
        const string beta = "\"prerelease\":true,";
        var list = $"[{One("v9.9.0-beta.2", more: beta)},{One("v9.8.7")}]";
        // While the list is on its way, once with the button "Check now" and once with "Update".
        foreach (var installs in new[] { false, true })
        {
            var world = Offer();
            var settings = world.App.Settings;
            settings.GetsBetas = true;
            world.Releases.Answer = list;
            if (installs) Check(world);
            var waits = world.Releases.Waits = new();
            if (installs) settings.Install.Execute(null);
            else settings.CheckNow.Execute(null);
            world.Loop.Settle();
            settings.GetsBetas = false;
            world.Pass(1);
            world.Releases.Waits = null;
            waits.SetResult(Encoding.UTF8.GetBytes(list));
            world.Loop.Settle();
            Same((UpdateState.Available, Newer), (settings.Update, settings.NewVersion), "the version for everybody");
            // Whoever has clicked has seen the beta.
            Same(0, world.Installer.Handed.Count, "handed over");
            Click(world);
            That(world.Installer.Handed.Single().Statement.SequenceEqual(world.Releases.Assets[6]), "after another click");
        }
        // And nobody answers.
        var silent = Offer();
        silent.App.Settings.GetsBetas = true;
        silent.Releases.Answer = list;
        Check(silent);
        That(silent.App.Settings.NewVersion is { IsBeta: true }, "no beta");
        var none = silent.Releases.Waits = new();
        silent.App.Settings.CheckNow.Execute(null);
        silent.App.Settings.GetsBetas = false;
        none.SetResult(null);
        silent.Loop.Settle();
        Same((UpdateState.Failed, false), (silent.App.Settings.Update, silent.App.Settings.HasNewVersion), "a beta without an answer");
        // While the beta itself is.
        var second = OfferBeta();
        second.App.Settings.GetsBetas = true;
        Check(second);
        second.Releases.Holds = new();
        Click(second);
        Same(UpdateStep.Downloading, second.App.Settings.Step, "the beta");
        second.App.Settings.GetsBetas = false;
        second.Pass(1);
        Same((UpdateStep.None, 0, 0), (second.App.Settings.Step, second.UpdateFolder.Files.Count, second.Installer.Handed.Count), "after betas were turned off");
    }

    private static void Pages()
    {
        string Others(int from) => string.Join(',', Enumerable.Range(from, 100).Select(number => One($"v9.9.{number}", $"PassTunnel-9.9.{number}.zip")));
        var world = new World { Releases = { Answer = $"[{Others(0)}]" } };
        world.Releases.MorePages.Add(Answer("v9.8.7"));
        Check(world);
        Same((Newer, 2), (world.App.Settings.NewVersion, world.Releases.Asked), "on the second page");
        world.Releases.MorePages.Clear();
        for (var page = 1; page < 50; page++) world.Releases.MorePages.Add($"[{Others(page * 100)}]");
        Check(world);
        Same((UpdateState.UpToDate, 7), (world.App.Settings.Update, world.Releases.Asked), "pages without an end");
        // The usual case is one request.
        world.Releases.Answer = Answer("v9.8.7");
        Check(world);
        Same(8, world.Releases.Asked, "requests for a short list");
    }

    private static void ListEnds()
    {
        using var stop = new CancellationTokenSource(200);
        try
        {
            Serve(server => new GitHubReleases(server).List(1, stop.Token), "");
            throw new CheckFailed("it cannot be stopped");
        }
        catch (OperationCanceledException) { }
        // Each byte is in time, but all of them would take minutes.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var drops = "HTTP/1.1 200 OK\r\nContent-Length: 2000\r\n\r\n" + new string(' ', 2000);
        Same(null, Serve(server => new GitHubReleases(server) { LongestAnswer = TimeSpan.FromSeconds(1) }.List(1, CancellationToken.None), isSlow: true, drops).Answer, "drop by drop");
        That(clock.Elapsed < TimeSpan.FromSeconds(20), "it waits for every drop");
        Same(false, Serve(server => new GitHubReleases(server) { LongestFile = TimeSpan.FromSeconds(1) }.Download(7, 50_000_000, new MemoryStream(), _ => { }, CancellationToken.None), isSlow: true, drops).Answer, "a file");
    }

    private static void Request()
    {
        var (requests, answer) = Serve(server => new GitHubReleases(server).List(1, CancellationToken.None), "HTTP/1.1 200 OK\r\nSet-Cookie: id=1\r\nContent-Length: 2\r\n\r\n[]");
        Same("[]", Encoding.UTF8.GetString(answer!), "answer");
        var lines = requests.Single().TrimEnd().Split("\r\n");
        Same("GET /repos/PassTunnel/passtunnel/releases?per_page=100&page=1 HTTP/1.1", lines[0], "request");
        Same("Accept: application/vnd.github+json, Host: *, User-Agent: PassTunnel", Headers(requests.Single()), "headers");
        Same("https://api.github.com/repos/PassTunnel/passtunnel/releases", GitHubReleases.Address, "address");

        foreach (var (what, response) in new[]
        {
            ("a redirect", "HTTP/1.1 302 Found\r\nLocation: /other\r\nContent-Length: 2\r\n\r\n[]"), ("no release", "HTTP/1.1 404 Not Found\r\nContent-Length: 2\r\n\r\n[]"),
            ("too many requests", "HTTP/1.1 403 rate limit exceeded\r\nContent-Length: 2\r\n\r\n[]"), ("a proxy that wants a password", "HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 2\r\n\r\n[]"),
            ("nonsense", "nonsense\r\n\r\n"), ("an answer that is cut", "HTTP/1.1 200 OK\r\nContent-Length: 200\r\n\r\n["),
            ("an answer that is too long", $"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n{new string(' ', 5 * 1024 * 1024)}")
        })
        {
            (requests, answer) = Serve(server => new GitHubReleases(server).List(1, CancellationToken.None), response);
            Same((null, 1), (answer, requests.Count), what);
        }
        Same(null, new GitHubReleases(new Uri("http://127.0.0.1:9/")).List(1, CancellationToken.None).GetAwaiter().GetResult(), "nobody there");
    }

    private static string Headers(string request) => string.Join(", ", request.TrimEnd().Split("\r\n")[1..].Order(StringComparer.Ordinal)
        .Select(line => line.StartsWith("Host: ") ? "Host: *" : line));

    private static (List<string> Requests, bool IsWhole, string Text) Download(long limit, params string[] responses)
    {
        var target = new MemoryStream();
        var (requests, isWhole) = Serve(server => new GitHubReleases(server).Download(7, limit, target, _ => { }, CancellationToken.None), responses);
        return (requests, isWhole, Encoding.UTF8.GetString(target.ToArray()));
    }

    private const string File3 = "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc";

    private static void Redirects()
    {
        var (requests, isWhole, text) = Download(3, "HTTP/1.1 302 Found\r\nLocation: /storage?sig=1\r\nContent-Length: 0\r\n\r\n", File3);
        Same((true, "abc"), (isWhole, text), "a download");
        Same("GET /repos/PassTunnel/passtunnel/releases/assets/7 HTTP/1.1", requests[0].Split("\r\n")[0], "first request");
        Same("GET /storage?sig=1 HTTP/1.1", requests[1].Split("\r\n")[0], "second request");
        foreach (var request in requests) Same("Accept: application/octet-stream, Host: *, User-Agent: PassTunnel", Headers(request), "headers");
        Same((true, "abc"), (Download(3, File3).IsWhole, Download(3, File3).Text), "without a redirect");
        foreach (var other in new[] { "http://127.0.0.1:9/x", "https://evil.example.com/", "file:///etc/hosts", "" })
            Same((false, 1), (Download(3, $"HTTP/1.1 302 Found\r\nLocation: {other}\r\nContent-Length: 0\r\n\r\n", File3) is var one ? one.IsWhole : true, one.Requests.Count), $"to \"{other}\"");
        Same(false, Download(3, "HTTP/1.1 302 Found\r\nLocation: /a\r\nContent-Length: 0\r\n\r\n", "HTTP/1.1 302 Found\r\nLocation: /b\r\nContent-Length: 0\r\n\r\n", File3).IsWhole, "twice");

        That(GitHubReleases.MayFollow(null, new("https://release-assets.githubusercontent.com/github-production-release-asset/1?sig=2")), "GitHub's storage is refused");
        foreach (var other in new[]
        {
            "http://release-assets.githubusercontent.com/", "https://release-assets.githubusercontent.com:444/", "https://evil.example.com/", "https://evilgithubusercontent.com/",
            "https://release-assets.githubusercontent.com.evil.example.com/", "https://a@release-assets.githubusercontent.com/", "https://evil.example.com/.githubusercontent.com", "file://a.githubusercontent.com/x"
        }) That(!GitHubReleases.MayFollow(null, new(other)), $"it follows to {other}");
        That(!GitHubReleases.MayFollow(null, new("/other", UriKind.Relative)), "it follows to nowhere");
    }

    private static void Cut()
    {
        Same(false, Download(9, "HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nabc").IsWhole, "cut");
        Same(false, Download(2, File3).IsWhole, "too long");
        Same(false, Download(2, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nabc").IsWhole, "too long without saying so");
        Same(false, Download(9, "HTTP/1.1 404 Not Found\r\nContent-Length: 3\r\n\r\nabc").IsWhole, "not there");
        // What the disk says is not mistaken for the network.
        try
        {
            Serve(server => new GitHubReleases(server).Download(7, 9, new MemoryStream(new byte[1]), _ => { }, CancellationToken.None), File3);
            throw new CheckFailed("a full disk is not told");
        }
        catch (NotSupportedException) { /* What a MemoryStream says that cannot grow. */ }
        using var stop = new CancellationTokenSource(200);
        try
        {
            Serve(server => new GitHubReleases(server).Download(7, 9, new MemoryStream(), _ => { }, stop.Token), "");
            throw new CheckFailed("it cannot be stopped");
        }
        catch (OperationCanceledException) { }
    }

    /// A server on this computer that gives one of the responses to each request, the last one again and again. An empty one never comes.
    private static (List<string> Requests, T Answer) Serve<T>(Func<Uri, Task<T>> ask, params string[] responses) => Serve(ask, isSlow: false, responses);

    /// <param name="isSlow">What comes after the headers comes byte by byte.</param>
    private static (List<string> Requests, T Answer) Serve<T>(Func<Uri, Task<T>> ask, bool isSlow, params string[] responses)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var requests = new List<string>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        while (true)
                        {
                            var buffer = new byte[64 * 1024];
                            var length = 0;
                            while (!Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n"))
                            {
                                var read = await stream.ReadAsync(buffer.AsMemory(length));
                                if (read == 0) return;
                                length += read;
                            }
                            string response;
                            lock (requests)
                            {
                                requests.Add(Encoding.ASCII.GetString(buffer, 0, length));
                                response = responses[Math.Min(requests.Count, responses.Length) - 1];
                            }
                            if (response == "") await Task.Delay(Timeout.Infinite);
                            var bytes = Encoding.ASCII.GetBytes(response);
                            var atOnce = isSlow ? response.IndexOf("\r\n\r\n") + 4 : bytes.Length;
                            await stream.WriteAsync(bytes.AsMemory(0, atOnce));
                            for (var at = atOnce; at < bytes.Length; at++)
                            {
                                await Task.Delay(50);
                                await stream.WriteAsync(bytes.AsMemory(at, 1));
                            }
                            // Another connection for the next request, and the end of a body without a length.
                            return;
                        }
                    }
                });
            }
        });
        var answer = ask(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/")).GetAwaiter().GetResult();
        lock (requests) return ([.. requests], answer);
    }

    // MARK: installing

    internal static void Click(World world)
    {
        world.App.Settings.Install.Execute(null);
        world.Loop.Settle();
    }

    internal static World Found(World? world = null)
    {
        world = Offer(world);
        Check(world);
        That(world.App.Settings.ShowsInstall && !world.App.Settings.ShowsCheck, "there is no button to update");
        return world;
    }

    private static void Refused(World world, UpdateProblem problem, string what, bool wasHanded = false)
    {
        var settings = world.App.Settings;
        Same((UpdateStep.None, problem, true), (settings.Step, settings.Problem, settings.HasNewVersion), what);
        That(settings.HasProblem && settings.ProblemText!.Length > 10 && settings.ShowsInstall && settings.CanCheckForUpdates, $"{what}: it does not go on");
        Same(wasHanded ? 1 : 0, world.Installer.Handed.Count, $"{what}: handed over");
        That(settings.ShowsUpdate && settings.OffersInstall && !settings.ShowsWork && !settings.ShowsProgress, $"{what}: it is not seen beside every page");
        That(world.UpdateFolder.Files.Count == 0 && !world.UpdateFolder.IsHeld, $"{what}: something is left in the folder");
        settings.OpenDownload.Execute(null);
        Same("https://github.com/PassTunnel/passtunnel/releases/tag/v9.8.7", world.Desktop.Opened.Last(), $"{what}: page");
    }

    private static void Clicked()
    {
        var world = Found();
        Click(world);
        Same((UpdateStep.Installing, null), (world.App.Settings.Step, world.App.Settings.Problem), "step");
        var (statement, installer, inBackground) = world.Installer.Handed.Single();
        That(installer.SequenceEqual(Installer) && statement.SequenceEqual(world.Releases.Assets[6]) && !inBackground, "what the service got");
        // The list anew, then the small file, then the large one.
        Same((2, "6 5"), (world.Releases.Asked, string.Join(' ', world.Releases.Downloaded)), "requests");
        That(!world.App.Settings.CanCheckForUpdates && !world.Desktop.HasExited, "it can be clicked again, or the app has ended itself");
        Click(world);
        Same(1, world.Installer.Handed.Count, "handed over");
    }

    private static void OnlyWhatWasClicked()
    {
        foreach (var other in new[] { "9.8.6", "9.8.8" })
        {
            var world = Found();
            world.Releases.Answer = Answer($"v{other}");
            world.Releases.Assets[6] = Signed(other, Installer);
            Click(world);
            Same((other, UpdateStep.None, 0, 0), (world.App.Settings.NewVersion!.ToString(), world.App.Settings.Step, world.Releases.Downloaded.Count, world.Installer.Handed.Count), "the first click");
            That(world.App.Settings.ShowsInstall && world.App.Settings.UpdateText.Contains(other), "it is not shown");
            Click(world);
            That(world.Installer.Handed.Single().Statement.SequenceEqual(world.Releases.Assets[6]), "the second click");
        }
        // It changes while the app asks about the connection.
        var asked = new World();
        asked.App.Settings.InstallsAutomatically = false;
        asked.Connect(asked.Add());
        Found(asked);
        Click(asked);
        asked.Releases.Answer = Answer("v9.8.8");
        asked.Releases.Assets[6] = Signed("9.8.8", Installer);
        asked.Pass(120);
        asked.Time.Set(Start.AddSeconds(2 * Day));
        asked.Pass(1);
        Same("9.8.8", asked.App.Settings.NewVersion!.ToString(), "looked meanwhile");
        ((UpdateQuestion)asked.App.Dialog!).Update.Execute(null);
        asked.Loop.Settle();
        // Of the daily look, and not of the click.
        Same(("6", 0), (string.Join(' ', asked.Releases.Downloaded), asked.Installer.Handed.Count), "after the answer");
    }

    private static void ShownIsInstalled()
    {
        var world = Found();
        world.Pass(61);
        world.Releases.Holds = new();
        Click(world);
        var asked = world.Releases.Asked;
        world.Releases.Answer = $"[{One("v9.9.0-beta.2", more: "\"prerelease\":true,")},{One("v9.9.0")}]";
        world.App.Settings.GetsBetas = true;
        world.Time.Set(Start.AddSeconds(2 * Day));
        world.Pass(5);
        Same((UpdateStep.Downloading, Newer, asked), (world.App.Settings.Step, world.App.Settings.NewVersion, world.Releases.Asked), "while it downloads");
        world.App.Settings.CancelInstall.Execute(null);
        world.Pass(5);
        Same((UpdateStep.None, new ReleaseVersion(9, 9, 0)), (world.App.Settings.Step, world.App.Settings.NewVersion!), "afterwards");
    }

    private static void NotSigned()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (what, statement) in new (string, byte[])[]
        {
            ("another key", Signed("9.8.7", Installer, other)), ("nothing", []), ("a page of a proxy", "<html>Sign in</html>"u8.ToArray()), ("another version", Signed("9.8.8", Installer)),
            ("too long", new byte[UpdateStatement.MaxBytes + 1])
        })
        {
            var world = Found();
            world.Releases.Assets[6] = statement;
            Click(world);
            Refused(world, what == "too long" ? UpdateProblem.NoAnswer : UpdateProblem.NotGenuine, what);
            Same("6", string.Join(' ', world.Releases.Downloaded), "downloads");
        }
    }

    private static void Downgrade()
    {
        // The list says 9.8.7, but the files are those of the version before, with their true signature.
        var world = Found();
        world.Releases.Assets[6] = Signed("1.7.0", Installer);
        Click(world);
        Refused(world, UpdateProblem.NotGenuine, "an older version");
        // The app does not get as far with a list that has only old ones.
        world.Releases.Answer = Answer("v1.7.0");
        Click(world);
        Same((UpdateState.UpToDate, false, 0), (world.App.Settings.Update, world.App.Settings.HasNewVersion, world.Installer.Handed.Count), "a list with an old one");
    }

    private static void OtherFile()
    {
        var changed = Installer.ToArray();
        changed[^1] ^= 1;
        foreach (var (what, file, problem) in new (string, byte[], UpdateProblem)[]
        {
            ("one byte changed", changed, UpdateProblem.NotGenuine), ("cut", Installer[..^1], UpdateProblem.NoAnswer), ("too long", [.. Installer, 0], UpdateProblem.NotGenuine),
            ("without an end", new byte[5_000_000], UpdateProblem.NotGenuine), ("empty", [], UpdateProblem.NoAnswer)
        })
        {
            var world = Found();
            world.Releases.Assets[5] = file;
            Click(world);
            Refused(world, problem, what);
        }
    }

    private static void Problems()
    {
        var world = Found();
        world.Releases.Assets.Remove(5);
        Click(world);
        Refused(world, UpdateProblem.NoAnswer, "no answer for the file");
        // The next try takes the words away.
        world = Offer(world);
        world.Installer.HasDesktop = false;
        Click(world);
        Refused(world, UpdateProblem.NoDesktop, "no desktop");

        foreach (var (code, problem) in new[] { (0x80070070, UpdateProblem.NoRoom), (0x80070027, UpdateProblem.NoRoom), (0x80070020, UpdateProblem.Failed) })
        {
            world = Found();
            world.UpdateFolder.Error = unchecked((int)code);
            Click(world);
            Refused(world, problem, $"the disk says {code:x}");
        }
        // Before anything is downloaded for nothing.
        foreach (var (problem, change) in new (UpdateProblem, Action<World>)[]
        {
            (UpdateProblem.NoService, w => w.Service.Fail(ServiceState.NotRunning)), (UpdateProblem.NoService, w => w.Service.Fail(ServiceState.NotInstalled)), (UpdateProblem.NoAccess, w => w.Service.Fail(ServiceState.NoAccess)),
            (UpdateProblem.OtherUser, w => w.Installer.IsOpenElsewhere = true), (UpdateProblem.OtherUser, w => w.Installer.HasConnection = true)
        })
        {
            world = Found();
            change(world);
            Click(world);
            Refused(world, problem, $"{problem}");
            Same((0, false), (world.Releases.Downloaded.Count, world.App.HasDialog), $"{problem}: downloads, and a question");
        }
        world = Found();
        world.UpdateFolder.IsHeld = true;
        Click(world);
        Same((UpdateStep.None, UpdateProblem.Busy, 0), (world.App.Settings.Step, world.App.Settings.Problem, world.Releases.Downloaded.Count), "another one downloads");
        world.App.Settings.CheckNow.Execute(null);
        That(!world.App.Settings.HasProblem, "the words stay after another question");
        // Nothing is wrong when its installer runs already: the click has what it wants.
        world = Found();
        world.Installer.Last = new(Newer, null, Start);
        Click(world);
        Same((UpdateStep.Installing, null, 0, 0), (world.App.Settings.Step, world.App.Settings.Problem, world.Releases.Downloaded.Count, world.Installer.Handed.Count), "an installer runs");

        // Nobody answers when the list is asked for again.
        world = Found();
        world.Releases.Answer = null;
        Click(world);
        Same((UpdateState.Failed, UpdateStep.None, true, 0), (world.App.Settings.Update, world.App.Settings.Step, world.App.Settings.HasNewVersion, world.Releases.Downloaded.Count), "no list");
        Same((UpdateProblem.NoAnswer, world.App.Settings.NewVersionText), (world.App.Settings.Problem, world.App.Settings.UpdateLine), "what is said of it");
        world.App.Settings.HideProblem.Execute(null);
        That(world.App.Settings is { HasProblem: false, ShowsUpdate: true, OffersInstall: true }, "it cannot be put away");
        foreach (var problem in Enum.GetValues<UpdateProblem>())
        {
            world.App.Settings.Problem = problem;
            That(world.App.Settings.ProblemText!.EndsWith('.'), $"no words for {problem}");
        }
    }

    private static void OnlyPage()
    {
        foreach (var isInstalled in new[] { true, false })
        {
            var world = Offer();
            if (isInstalled) world.UpdateKey = null;
            else world.Installer.IsInstalled = false;
            world.Restart();
            Check(world);
            That(world.App.Settings is { HasNewVersion: true, ShowsInstall: false, ShowsCheck: true }, "there is a button to update");
            Click(world);
            Refuses(world);
        }
        var unsigned = Offer();
        unsigned.Releases.Answer = unsigned.Releases.Answer!.Replace(".update", ".other");
        Check(unsigned);
        That(unsigned.App.Settings is { HasNewVersion: true, ShowsInstall: false, ShowsCheck: true }, "a release without a signature has a button to update");
        Click(unsigned);
        Refuses(unsigned);
        unsigned.Restart();
        That(unsigned.App.Settings is { HasNewVersion: true, ShowsInstall: false, ShowsCheck: true }, "it has the button after a restart");
        // The next one has it again.
        Check(Offer(unsigned));
        That(unsigned.App.Settings.ShowsInstall, "there is no button any more");

        static void Refuses(World world) =>
            Same((UpdateProblem.NotFromHere, 0, 0), (world.App.Settings.Problem, world.Releases.Downloaded.Count, world.Installer.Handed.Count), "a click that cannot be");
    }

    private static void Cancelled()
    {
        var world = Found();
        world.Releases.Holds = new();
        Click(world);
        var settings = world.App.Settings;
        Same((UpdateStep.Downloading, true, true, false, false), (settings.Step, settings.Downloaded is > 0.4 and < 0.6, settings.IsDownloading, settings.ShowsInstall, settings.ShowsCheck), "while it downloads");
        world.Pass(5);
        settings.CancelInstall.Execute(null);
        world.Loop.Settle();
        Same((UpdateStep.None, null, 0, 0), (settings.Step, settings.Problem, world.UpdateFolder.Files.Count, world.Installer.Handed.Count), "after it was cancelled");
        That(!world.UpdateFolder.IsHeld && settings.ShowsInstall, "it cannot be tried again");
        world.Releases.Holds = null;
        Click(world);
        Same(UpdateStep.Installing, settings.Step, "the second try");
        settings.CancelInstall.Execute(null);
        Same(UpdateStep.Installing, settings.Step, "cancelled too late");
    }

    private static void AsksFirst()
    {
        var world = new World();
        world.Connect(world.Add());
        Found(world);
        Click(world);
        var question = world.App.Dialog as UpdateQuestion ?? throw new CheckFailed("it does not ask");
        That(question.Text.Contains("Work") && world.Releases.Downloaded.Count == 0, "the question");
        question.Close.Execute(null);
        world.Loop.Settle();
        Same((0, 0, UpdateStep.None, true), (world.Releases.Downloaded.Count, world.Installer.Handed.Count, world.App.Settings.Step, world.Find("Work").IsUp), "after a no");

        Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        // Not ended before the service has looked at the update, and then the service says that it is up.
        Same((1, UpdateStep.Installing, true, false), (world.Installer.Handed.Count, world.App.Settings.Step, world.Find("Work").IsUp, world.App.HasDialog), "after a yes");
    }

    private static void OldYes()
    {
        // It ended by itself while the update was loaded. Whoever connects now was not meant.
        var world = new World();
        world.Connect(world.Add());
        Found(world);
        Answers(world, "already_connected");
        world.Releases.Holds = new();
        Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        world.Find("Work").Act.Execute(null);
        world.Loop.Settle();
        That(!world.Find("Work").IsUp, "it is still connected");
        var ends = world.Service.Ops.Count(op => op == "disconnect");
        world.Releases.Holds.SetResult(true);
        world.Loop.Settle();
        Same((1, UpdateProblem.Connected, ends), (world.Installer.Handed.Count, world.App.Settings.Problem, world.Service.Ops.Count(op => op == "disconnect")), "a yes stays for a later connection");
    }

    private static void NotForOthers()
    {
        // Somebody else connects, or opens the app, while it downloads.
        foreach (var change in new Action<World>[] { w => w.Installer.HasConnection = true, w => w.Installer.IsOpenElsewhere = true })
        {
            var world = Found();
            world.Releases.Holds = new();
            Click(world);
            change(world);
            world.Releases.Holds.SetResult(true);
            world.Loop.Settle();
            Refused(world, UpdateProblem.OtherUser, "somebody else came");
            That(!world.App.HasDialog, "it asks this user about somebody else");
        }
        // Of this user, by another program and without a profile here: the button for it is in the list.
        var strange = Found();
        strange.Service.Put(FakeService.Connected with { ProfileId = "other" });
        Click(strange);
        Refused(strange, UpdateProblem.Connected, "a connection that is no profile here");
        That(strange.App.HasStrangers && strange.Releases.Downloaded.Count == 0, "it is not shown, or it downloads for nothing");
    }

    private static void LastRead()
    {
        LastUpdate? Read(string? text, bool runs = true) => LastUpdate.Read(() => text, () => runs);
        var began = $"9.8.7 - {Start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}";
        Same(new LastUpdate(Newer, null, Start), Read(began), "while it works");
        Same(new LastUpdate(Newer, 1, Start), Read(began, runs: false), "without a process");
        Same(new LastUpdate(Newer, 27, Start), Read(began.Replace('-', '#').Replace(" # ", " 27 ").Replace('#', '-')), "its end");
        var record = began;
        Same(new LastUpdate(Newer, 27, Start), LastUpdate.Read(() => record, () =>
        {
            record = record.Replace(" - ", " 27 ");
            return false;
        }), "an end that comes between the two looks");
        foreach (var text in new[] { null, "", "9.8.7", "9.8 0 2026-12-23T10:00:00Z", "9.8.7 0 yesterday", began + " more" }) Same(null, Read(text), $"\"{text}\"");
    }

    private static void AsksAgain()
    {
        foreach (var says in new[] { true, false })
        {
            var world = new World();
            var profile = world.Add();
            Found(world);
            world.Releases.Holds = new();
            Click(world);
            world.Desktop.IsWindowVisible = false;
            world.Connect(profile);
            world.App.StartEdit(profile);
            var edit = world.App.Dialog;
            world.Releases.Holds.SetResult(true);
            world.Loop.Settle();
            world.Pass(5);
            That(world.App.Dialog == edit && world.Installer.Handed.Count == 0, "a form is lost");
            world.App.Dialog = null;
            world.Pass(1);
            var question = world.App.Dialog as UpdateQuestion ?? throw new CheckFailed("it does not ask about the new connection");
            That(world.Desktop.IsWindowVisible, "nobody sees the question");
            (says ? question.Update : question.Close).Execute(null);
            world.Loop.Settle();
            Same((says ? 1 : 0, says ? UpdateStep.Installing : UpdateStep.None), (world.Installer.Handed.Count, world.App.Settings.Step), "after the answer");
        }
    }

    private static void CommandWasQuicker()
    {
        // While the app looks once more, with an answer or without one, and while it downloads.
        foreach (var when in new[] { "answer", "no answer", "download" })
        {
            var world = Found();
            var answer = Encoding.UTF8.GetBytes(world.Releases.Answer!);
            Answers(world, "update_in_progress");
            if (when == "download") world.Releases.Holds = new();
            else world.Releases.Waits = new();
            Click(world);
            world.Installer.WaitsForApp = false;
            world.Installer.Last = new(Newer, null, Start);
            ((LiveActions)world.App.Actions).LeaveForUpdate();
            world.Releases.Waits?.SetResult(when == "answer" ? answer : null);
            world.Releases.Holds?.SetResult(true);
            world.Loop.Settle();
            world.Pass(5);
            Same((UpdateStep.Installing, null, false), (world.App.Settings.Step, world.App.Settings.Problem, world.Desktop.HasExited), $"{when}: while the setup is at work");
            world.Installer.WaitsForApp = true;
            world.Pass(5);
            That(world.Desktop.HasExited, $"{when}: the app stays, and the setup waits for it");
        }
    }

    private static void WaitsForForm()
    {
        foreach (var isCancelled in new[] { false, true })
        {
            var world = Found();
            world.Releases.Holds = new();
            Click(world);
            world.App.StartAccount();
            world.Releases.Holds.SetResult(true);
            world.Loop.Settle();
            world.Pass(5);
            Same((UpdateStep.Waiting, true, false, false), (world.App.Settings.Step, world.App.Settings.CanCancel, world.App.Settings.ShowsWork, world.App.Settings.ShowsInstall), "with a form");
            if (isCancelled) world.App.Settings.CancelInstall.Execute(null);
            else world.App.Dialog = null;
            world.Loop.Settle();
            world.Pass(2);
            Same((isCancelled ? UpdateStep.None : UpdateStep.Installing, isCancelled ? 0 : 1), (world.App.Settings.Step, world.Installer.Handed.Count), $"cancelled {isCancelled}");
        }
    }

    private static void NeverAlone()
    {
        var world = Offer();
        world.App.Settings.InstallsAutomatically = false;
        world.Desktop.IsWindowVisible = false;
        world.Pass(120);
        world.Time.Set(Start.AddSeconds(5 * Day));
        world.Pass(1);
        world.Restart();
        That(!world.App.Settings.InstallsAutomatically, "the setting is lost");
        world.Desktop.IsWindowVisible = false;
        world.Pass(120);
        That(world.App.Settings.HasNewVersion, "it was not found");
        // The small file of each day, never the installer.
        Same(("6 6", 0), (string.Join(' ', world.Releases.Downloaded), world.Installer.Handed.Count), "downloads and starts without a click");
    }

    internal static void Answers(World world, params string[] codes)
    {
        world.Installer.Replies.Clear();
        foreach (var code in codes) world.Installer.Replies.Enqueue(code.Split(' ') is [var name, var detail] ? new(name, detail) : new(code));
    }

    private static void ByService()
    {
        var world = Found();
        Answers(world, "update_started");
        world.Installer.Works = new();
        Click(world);
        Same(UpdateStep.Starting, world.App.Settings.Step, "while the service checks it");
        world.Installer.Works.SetResult();
        world.Loop.Settle();
        Same((UpdateStep.Installing, 1), (world.App.Settings.Step, world.Installer.Handed.Count), "after a click");
        var (statement, installer, inBackground) = world.Installer.Handed[0];
        That(statement.SequenceEqual(world.Releases.Assets[6]) && installer.SequenceEqual(Installer) && !inBackground, "what the service got");
        world.App.StartAccount();
        world.Pass(5);
        That(world.App.Dialog != null && !world.Desktop.HasExited, "a form is lost");
        world.App.Dialog = null;
        world.Pass(5);
        That(world.Desktop.HasExited, "the app stays, and the setup waits for it");
    }

    private static void StaysUntilAsked()
    {
        foreach (var isCommand in new[] { false, true })
        {
            World Handed()
            {
                var world = Found();
                Answers(world, "update_started");
                world.Installer.WaitsForApp = false;
                if (isCommand)
                {
                    world.Installer.Last = new(Newer, null, Start);
                    ((LiveActions)world.App.Actions).LeaveForUpdate();
                }
                else Click(world);
                // It unpacks, and asks Windows who has the files open.
                world.Pass(180);
                Same((false, UpdateStep.Installing), (world.Desktop.HasExited, world.App.Settings.Step), $"command {isCommand}: while the setup is at work");
                return world;
            }
            var good = Handed();
            good.Installer.WaitsForApp = true;
            good.Pass(2);
            That(good.Desktop.HasExited, $"command {isCommand}: the app stays, and the setup waits for it");
            Same((1, true), (good.Desktop.UpdatesShown, good.Desktop.ShowsUpdate), $"command {isCommand}: what is left in the place of the window");
            // Nobody sees the app, so nobody misses it.
            var closed = Handed();
            closed.Desktop.IsWindowVisible = false;
            closed.Installer.WaitsForApp = true;
            closed.Pass(2);
            Same((true, 0), (closed.Desktop.HasExited, closed.Desktop.UpdatesShown), $"command {isCommand}: with the window closed");
            // The app does not end before there is something else to see, nor for a setup that has given up until then.
            var slow = Handed();
            slow.Desktop.DrawsUpdate = new();
            slow.Installer.WaitsForApp = true;
            slow.Pass(5);
            Same((false, 1), (slow.Desktop.HasExited, slow.Desktop.UpdatesShown), $"command {isCommand}: while the other window is not drawn");
            That(((LiveActions)slow.App.Actions).IsLeavingForUpdate, "whoever starts the app again closes that window");
            (slow.Installer.WaitsForApp, slow.Installer.Last) = (false, new(Newer, 28, Start));
            slow.Desktop.DrawsUpdate.SetResult();
            slow.Loop.Settle();
            slow.Pass(2);
            Same((false, false, UpdateStep.None), (slow.Desktop.HasExited, slow.Desktop.ShowsUpdate, slow.App.Settings.Step), $"command {isCommand}: after the setup has not waited so long");
            // Somebody opens a form while the other window is drawn. The app stays for it, and leaves afterwards.
            var busy = Handed();
            busy.Desktop.DrawsUpdate = new();
            busy.Installer.WaitsForApp = true;
            busy.Pass(5);
            busy.App.Dialog = new UpdateQuestion([], busy.App);
            busy.Desktop.DrawsUpdate.SetResult();
            busy.Loop.Settle();
            busy.Pass(5);
            Same((false, false), (busy.Desktop.HasExited, busy.Desktop.ShowsUpdate), $"command {isCommand}: with a form that was opened meanwhile");
            busy.App.Dialog = null;
            busy.Pass(2);
            Same((true, 2), (busy.Desktop.HasExited, busy.Desktop.UpdatesShown), $"command {isCommand}: after the form");
            // Another program has a file open, for example. Nobody has missed the app then.
            var bad = Handed();
            bad.Installer.Last = new(Newer, 25, Start);
            bad.Pass(2);
            Same((false, UpdateStep.None, UpdateProblem.Failed), (bad.Desktop.HasExited, bad.App.Settings.Step, bad.App.Settings.Problem), $"command {isCommand}: after the setup has given up");
            // Left by a setup that was ended, long ago.
            bad.Installer.WaitsForApp = true;
            bad.Pass(60);
            That(!bad.Desktop.HasExited, $"command {isCommand}: it leaves for nothing");
        }
    }

    private static void ByServiceConnected()
    {
        var world = new World();
        world.Connect(world.Add());
        Found(world);
        Answers(world, "update_not_genuine");
        Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        Same((true, UpdateProblem.NotGenuine), (world.Find("Work").IsUp, world.App.Settings.Problem), "when the service refuses it for another reason");
        Answers(world, "already_connected", "update_started");
        Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        Same((false, 2 + 1, UpdateStep.Installing), (world.Find("Work").IsUp, world.Installer.Handed.Count, world.App.Settings.Step), "after a yes");
        That(!world.Desktop.Notices.Any(notice => notice.Title.Contains("lost", StringComparison.OrdinalIgnoreCase)), "it says that a connection was lost");
        // Nobody was asked: it was made in the last moment.
        world = Found();
        Answers(world, "already_connected");
        Click(world);
        Same((1, UpdateProblem.Connected), (world.Installer.Handed.Count, world.App.Settings.Problem), "without a yes");
    }

    private static void OneYes()
    {
        // The service says each time that this user is connected.
        static World Agreed(Action<World> meanwhile, params string[] codes)
        {
            var world = new World();
            world.Connect(world.Add());
            Found(world);
            Answers(world, codes.Length == 0 ? ["already_connected"] : codes);
            world.Installer.Meanwhile = () => meanwhile(world);
            Click(world);
            ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
            world.Loop.Settle();
            return world;
        }
        static void Again(World world)
        {
            world.Disconnect(world.Find("Work"));
            world.Pass(5);
            world.Connect(world.Find("Work"));
            // Until there is a fresh code.
            world.Pass(40);
        }
        // The same profile, connected again.
        var world = Agreed(Again);
        Same((true, 1, UpdateProblem.Connected), (world.Find("Work").IsUp, world.Installer.Handed.Count, world.App.Settings.Problem), "a later connection of the profile");
        // Made by `passtunnel` just before the service is told to end the first, which the app has not seen yet.
        world = Agreed(world => world.Service.AnswersStatus = () => Task.FromResult(FakeService.Connected with { ProfileId = "other", Since = Start.AddMinutes(9) }));
        Same((true, "connected", UpdateProblem.Connected), (world.Service.Ops.Contains("disconnect"), world.Service.Status.Code, world.App.Settings.Problem), "a connection of another program");
        // The same while the first is still being made, and the reply to its connect is lost.
        world = new World();
        var reply = new TaskCompletionSource<Reply>();
        var work = world.Add();
        (world.Service.Connect, world.Service.Status) = (_ => reply.Task, new("connecting", ProfileId: work.Id));
        world.Connect(work);
        Found(world);
        Answers(world, "already_connected");
        Click(world);
        world.Installer.Meanwhile = () => world.Service.Status = FakeService.Connected with { ProfileId = "other", Since = Start.AddMinutes(9) };
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        reply.SetException(new ServiceFailure(null, mayHaveSent: true));
        world.Pass(1);
        That(world.Service.Of("other") != null, "a connection of another program was ended after a reply that was lost");
        // A service that does not say which one it is.
        world = new World();
        world.Connect(world.Add());
        Found(world);
        Answers(world, "already_connected");
        world.Service.AnswersStatus = () => Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: true));
        Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        Same((false, UpdateProblem.Connected), (world.Service.Ops.Contains("disconnect"), world.App.Settings.Problem), "without a name");
        // After the one that was meant has ended, somebody connects again.
        world = Agreed(world => world.Installer.Meanwhile = () =>
        {
            world.Connect(world.Find("Work"));
            world.Pass(40);
        });
        Same((true, 2, UpdateProblem.Connected), (world.Find("Work").IsUp, world.Installer.Handed.Count, world.App.Settings.Problem), "one that came after it");
        Same(1, world.Service.Ops.Count(op => op == "disconnect"), "how many were ended");
    }

    private static void NothingNewerStays()
    {
        var world = new World();
        world.Releases.Answer = "[]";
        Check(world);
        Same(UpdateState.UpToDate, world.App.Settings.Update, "after the answer");
        world.Restart();
        Same(UpdateState.UpToDate, world.App.Settings.Update, "after a restart");
        // An answer about another version says nothing about this one.
        world.Own = new(1, 7, 0);
        world.Restart();
        Same(UpdateState.Unknown, world.App.Settings.Update, "with another version");
        world.Own = new(1, 8, 0);
        world.Releases.Answer = null;
        Check(world);
        world.Restart();
        Same(UpdateState.Unknown, world.App.Settings.Update, "without an answer");
    }

    private static void SaysWhy()
    {
        foreach (var (code, problem) in new[]
        {
            ("in_use", UpdateProblem.OtherUser), ("app_open", UpdateProblem.OtherUser), ("already_connected", UpdateProblem.Connected), ("update_later", UpdateProblem.Later), ("update_failed 1", UpdateProblem.Failed),
            ("service_stopping", UpdateProblem.NoService), ("busy", UpdateProblem.NoService), ("not_a_member", UpdateProblem.NoAccess), ("bad_request", UpdateProblem.Failed),
            ("update_not_genuine", UpdateProblem.NotGenuine), ("update_not_newer", UpdateProblem.NotGenuine), ("update_in_progress", UpdateProblem.Busy), ("updating", UpdateProblem.Busy)
        })
        {
            var world = Found();
            Answers(world, code);
            Click(world);
            Refused(world, problem, code, wasHanded: true);
            world.Pass(5);
            That(!world.Desktop.HasExited, $"{code}: the app leaves");
        }
        var none = Found();
        none.Installer.Replies.Clear();
        none.Installer.Replies.Enqueue(null);
        Click(none);
        Refused(none, UpdateProblem.NoService, "without a reply");
    }

    private static void SaidAfterwards()
    {
        foreach (var (code, problem) in new (int, UpdateProblem?)[] { (0, null), (27, UpdateProblem.Failed), (30, UpdateProblem.Failed) })
        {
            var world = Found();
            Answers(world, "update_started");
            Click(world);
            world.Installer.Last = new(Newer, code, Start);
            if (code == 0) world.Own = Newer;
            world.Restart();
            Same(problem, world.App.Settings.Problem, $"after {code}");
            world.Restart();
            Same(null, world.App.Settings.Problem, $"after {code}, and once more");
        }
    }

    private static void AfterPowerCut()
    {
        var world = Offer();
        world.Own = Newer;
        world.Restart();
        Check(world);
        That(!world.App.Settings.HasNewVersion, "the installed version is offered");
        world.Installer.Unfinished = new(1, 8, 0);
        Check(world);
        Same(Newer, world.App.Settings.NewVersion, "after a power cut");
        Click(world);
        Same(1, world.Installer.Handed.Count, "handed over");
    }

    private static void InstallerEnds()
    {
        var world = Found();
        world.Installer.WaitsForApp = false;
        Click(world);
        world.Pass(20);
        Same(UpdateStep.Installing, world.App.Settings.Step, "while it works");
        world.Installer.Last = new(Newer, 25, Start);
        world.Pass(2);
        Refused(world, UpdateProblem.Failed, "after it has ended", wasHanded: true);
    }

    private static void Folders()
    {
        var root = Directory.CreateDirectory(Path.Combine(World.Folder, "update-root")).FullName;
        var folder = new UpdateFolder(root);
        folder.Clear();
        That(!Directory.Exists(Path.Combine(root, "update")), "it makes a folder to empty it");
        using (var held = folder.Open())
        {
            using (var file = folder.Create(UpdateFolder.Installer)) file.Write("x"u8);
            Same(null, new UpdateFolder(root).Open(), "a second one");
            new UpdateFolder(root).Clear();
            That(File.Exists(Path.Combine(root, "update", "installer.exe")), "another app empties the folder");
        }
        using (new UpdateFolder(root).Open())
        {
            using (var file = folder.Read(UpdateFolder.Installer)) That(file?.Length == 1, "what was there before is gone");
            folder.Empty();
            Same(null, folder.Read(UpdateFolder.Installer), "an emptied folder");
        }
        folder.Clear();
        That(!Directory.Exists(Path.Combine(root, "update")), "the folder stays");
    }
}
