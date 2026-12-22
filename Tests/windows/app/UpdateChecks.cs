using System.Net;
using System.Net.Sockets;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Whether there is a newer version: when the app asks, what it believes, and what it sends.
internal static class UpdateChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a newer version is shown, and its page is the project's", NewerShown),
        ("it asks once a day, also over restarts and when nobody answers", OnceADay),
        ("it does not ask when that is turned off, unless the user does", TurnedOff),
        ("a clock that was set back does not stop it", ClockSetBack),
        ("what was found stays until it is installed", FoundStays),
        ("an answer that was tampered with is not believed", Tampered),
        ("the request says nothing about the user, and follows no redirect", Request)
    ];

    private const double Day = 24 * 60 * 60;

    private static string Answer(string tag, string? asset = null, string more = "") =>
        $$"""{"tag_name":"{{tag}}","html_url":"https://evil.example.com/","name":"evil",{{more}}"assets":[{"name":"PassTunnel.zip"},{"name":"{{asset ?? $"PassTunnel-{tag.TrimStart('v')}-Windows-x64.exe"}}","browser_download_url":"https://evil.example.com/x.exe"}]}""";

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
        Same((UpdateState.Available, new Version(9, 8, 7)), (settings.Update, settings.NewVersion), "update");
        That(settings.UpdateText.Contains("9.8.7") && settings.LastUpdateCheck == Start, "what it says");
        settings.OpenDownload.Execute(null);
        Same("https://github.com/PassTunnel/passtunnel/releases/tag/v9.8.7", world.Desktop.Opened.Single(), "page");

        foreach (var (tag, asset) in new[] { ($"v{settings.AppVersion}", (string?)null), ("v0.0.1", null), ("v9.8.8", "PassTunnel-9.8.8.zip") })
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
        Same((UpdateState.Available, new Version(9, 8, 7)), (world.App.Settings.Update, world.App.Settings.NewVersion), "after a restart");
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
            "", "null", "[]", "\"v9.8.7\"", "{", "{}", "<html>", new string('[', 5000), """{"tag_name":9,"assets":[]}""", """{"tag_name":"v9.8.7"}""", """{"tag_name":"v9.8.7","assets":{}}""",
            """{"tag_name":"\ud800","assets":[]}""", Answer("9.8.7"), Answer("v9.8"), Answer("v9.8.7.6"), Answer("v9.8.7-beta"), Answer("V9.8.7"), Answer("v9.8.7\\n"), Answer(" v9.8.7"), Answer("v٩.8.7"),
            Answer("v9.8.7/../../../../evil"), Answer("v9.8.7?x=1"), Answer("v999999.0.0"), Answer("v09.8.7"), Answer("https://evil.example.com")
        })
        {
            world.Releases.Answer = answer;
            Check(world);
            Same((UpdateState.Failed, false), (world.App.Settings.Update, world.App.Settings.HasNewVersion), $"update with {answer}");
        }
        foreach (var answer in new[]
        {
            Answer("v9.8.7", "PassTunnel-9.8.6-Windows-x64.exe"), Answer("v9.8.7", more: "\"draft\":true,"), Answer("v9.8.7", more: "\"prerelease\":true,"),
            """{"tag_name":"v9.8.7","assets":[1,null,{},{"name":2},{"name":"evil.exe"}]}"""
        })
        {
            world.Releases.Answer = answer;
            Check(world);
            Same((UpdateState.UpToDate, false), (world.App.Settings.Update, world.App.Settings.HasNewVersion), $"update with {answer}");
        }
        That(world.Desktop.Opened.Count == 0, "a page was opened");
    }

    private static void Request()
    {
        var (request, answer) = Ask("HTTP/1.1 200 OK\r\nSet-Cookie: id=1\r\nContent-Length: 2\r\n\r\n{}");
        Same("{}", Encoding.UTF8.GetString(answer!), "answer");
        var lines = request.TrimEnd().Split("\r\n");
        Same("GET /latest HTTP/1.1", lines[0], "request");
        Same("Accept: application/vnd.github+json, Host: *, User-Agent: PassTunnel",
            string.Join(", ", lines[1..].Order(StringComparer.Ordinal).Select(line => line.StartsWith("Host: ") ? "Host: *" : line)), "headers");

        Same(null, Ask("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:9/\r\nContent-Length: 2\r\n\r\n{}").Answer, "a redirect");
        Same(null, Ask("HTTP/1.1 404 Not Found\r\nContent-Length: 2\r\n\r\n{}").Answer, "no release");
        Same(null, Ask($"HTTP/1.1 200 OK\r\nContent-Length: {5 * 1024 * 1024}\r\n\r\n{{}}").Answer, "an answer that is too long");
        Same(null, Ask("nonsense\r\n\r\n").Answer, "nonsense");
        Same(null, new GitHubReleases(new Uri("http://127.0.0.1:9/")).Latest().GetAwaiter().GetResult(), "nobody there");
    }

    /// A server on this computer that answers once.
    private static (string Request, byte[]? Answer) Ask(string response)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var request = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[64 * 1024];
            var length = 0;
            while (!Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n"))
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length));
                if (read == 0) break;
                length += read;
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            return Encoding.ASCII.GetString(buffer, 0, length);
        });
        var answer = new GitHubReleases(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/latest")).Latest().GetAwaiter().GetResult();
        return (request.GetAwaiter().GetResult(), answer);
    }
}
