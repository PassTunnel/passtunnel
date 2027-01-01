using System.Security.Cryptography;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.Shared;

namespace PassTunnel.App.Checks;

internal sealed class CheckFailed(string text) : Exception(text);

/// One app with everything around it. `Restart` ends it and starts another with the same files, clock and service.
internal sealed class World
{
    /// A code of 30 s has 20 s left then.
    public static readonly DateTimeOffset Start = new(2026, 12, 21, 9, 41, 10, TimeSpan.Zero);
    public const string Password = "correct horse \"battery\"", Secret = "JBSWY3DPEHPK3PXP", KeyText = "MIIExampleKeyOfAlice";
    public static readonly string Folder = Directory.CreateTempSubdirectory("passtunnel-checks-").FullName;

    /// Set by `Program`.
    public static Library Library { get; set; } = null!;

    /// With \n on every machine: in a """ text the lines end as in this file, and Git gives it CRLF on Windows.
    public const string Profile =
        "client\n" +
        "dev tun\n" +
        "proto udp\n" +
        "remote vpn.example.com 1194\n" +
        "auth-user-pass\n" +
        "script-security 2\n" +
        "up /etc/openvpn/update-dns\n" +
        "<ca>\n" +
        "-----BEGIN CERTIFICATE-----\n" +
        "MIIExampleCertificateOfAcme\n" +
        "-----END CERTIFICATE-----\n" +
        "</ca>\n" +
        "<key>\n" +
        "-----BEGIN PRIVATE KEY-----\n" +
        $"{KeyText}\n" +
        "-----END PRIVATE KEY-----\n" +
        "</key>\n";

    /// Takes the network that `FakeService.Connected` has.
    public const string Overlapping = Profile + "route 10.8.0.0 255.255.255.0\n";

    public Loop Loop { get; private set; } = new();
    public FakeTime Time { get; }
    public FakeService Service { get; }
    public FakeFiles Files { get; set; } = new();
    public Secrets Secrets { get; } = new();
    public FakeProtector Protector { get; set; } = new();
    public FakeHello Hello { get; } = new();
    public FakeClipboard Clipboard { get; } = new();
    public FakeReleases Releases { get; } = new();
    public FakeNetwork Network { get; } = new();
    public FakeComputer Computer { get; } = new();
    public FakeUpdateFolder UpdateFolder { get; } = new();
    public FakeInstaller Installer { get; }

    /// The version of this app, and the one that `Offer` in `UpdateChecks` has.
    public ReleaseVersion Own { get; set; } = new(1, 8, 0);
    public static readonly ReleaseVersion Newer = new(9, 8, 7);
    public static readonly ECDsa UpdateSigner = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// Null: a build without one.
    public string? UpdateKey { get; set; } = UpdateSigner.ExportSubjectPublicKeyInfoPem();
    public Updater Updater => new(Releases, UpdateFolder, Installer, UpdateKey, Own);
    public FakeDesktop Desktop { get; private set; } = new();
    public AppState App { get; private set; } = null!;
    public LiveActions Actions => (LiveActions)App.Actions;

    public World(FakeFiles? files = null, FakeProtector? protector = null)
    {
        Time = new(() => Loop, Start);
        Service = new(Time);
        Installer = new(UpdateFolder);
        Files = files ?? Files;
        Protector = protector ?? Protector;
        Restart();
    }

    /// The old app is simply gone, as after a crash: nobody turns its loop any more.
    public void Restart()
    {
        Close();
        IsOpen = true;
        Desktop = new();
        App = LiveActions.Start(new(Files, Protector, Library, Service, Desktop, Clipboard, Time, Updater, Network, Hello));
        Loop.Settle();
    }

    /// Whether an app runs. `Close` ends it, and what commands do goes on.
    public bool IsOpen { get; private set; }

    public void Close()
    {
        IsOpen = false;
        Loop = new() { Beside = Loop.Beside };
        SynchronizationContext.SetSynchronizationContext(Loop);
    }

    /// The PC sleeps: time goes on, and the app does not.
    public void Sleep(double seconds)
    {
        Time.Set(Time.GetUtcNow().AddSeconds(seconds));
        Pass(0.25);
    }

    public void Pass(double seconds) => Time.Pass(seconds, IsOpen ? Actions.Tick : null);

    public static string Write(string name, string text) => Write(name, Encoding.UTF8.GetBytes(text));

    public static string Write(string name, byte[] content)
    {
        var path = Path.Combine(Folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    public ReviewState Review(string text = Profile, string name = "Work.ovpn")
    {
        var before = App.Page;
        Actions.OpenFile(Write(name, text));
        Loop.Until(() => App.Page is ReviewState && App.Page != before || App.Page is AddState { HasError: true }, "the review");
        return App.Page as ReviewState ?? throw new CheckFailed($"refused: {((AddState)App.Page).ErrorText}");
    }

    /// Why a file is not taken.
    public string? Refusal(string path)
    {
        App.StartAdd();
        Actions.OpenFile(path);
        Loop.Until(() => App.Page is ReviewState or AddState { HasError: true }, "the refusal");
        return (App.Page as AddState)?.ErrorText;
    }

    public ProfileState Add(string name = "Work", string? secret = Secret, string text = Profile, string password = Password)
    {
        var review = Review(text);
        (review.Name, review.UserName, review.Password) = (name, "alice", password);
        if (secret != null) review.Secret.Text = secret;
        review.Add.Execute(null);
        Loop.Settle();
        return App.Page as ProfileState ?? throw new CheckFailed($"not added: {review.NextStep}");
    }

    public void Connect(ProfileState profile)
    {
        App.Connect(profile);
        Loop.Settle();
    }

    public void Disconnect(ProfileState profile)
    {
        Actions.Disconnect(profile);
        Loop.Settle();
    }

    public ProfileState Find(string name) => App.Profiles.Single(profile => profile.Name == name);

    /// The code at a moment, as an authenticator app has it.
    public static string Code(DateTimeOffset at, string secret = Secret)
    {
        var key = Library.ReadSecret(secret);
        return Library.Codes(key.Hex, key.Settings ?? new(), at).Current;
    }

    // MARK: what a check says

    public static void That(bool isTrue, string what)
    {
        if (!isTrue) throw new CheckFailed(what);
    }

    public static void Same<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new CheckFailed($"{what}: expected {expected}, found {actual}");
    }

    public static Failure Failed(ProfileState profile) =>
        (profile.Connection as Connection.Failed)?.Failure ?? throw new CheckFailed($"did not fail, but is {profile.Connection}");
}
