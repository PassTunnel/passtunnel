using PassTunnel.App.State;

namespace PassTunnel.App.Example;

/// Profiles, codes and answers to look at the views with. Nothing here connects, and no secret is real.
public static class ExampleData
{
    /// A code for each period, made up from the name.
    public static CodeState Code(string name, DateTimeOffset now, CodeSettings? settings = null)
    {
        settings ??= new();
        if (settings.Algorithm != "sha1") name += settings.Algorithm;
        var milliseconds = now.ToUnixTimeMilliseconds();
        var length = settings.Period * 1000L;
        var period = milliseconds / length;
        return new CodeState(
            Digits(name, period, settings.Digits), Digits(name, period + 1, settings.Digits), (length - milliseconds % length) / 1000.0, settings.Period);
    }

    private static string Digits(string name, long period, int count)
    {
        var hash = 2166136261u;
        foreach (var letter in $"{name} {period}") hash = (hash ^ letter) * 16777619u;
        return (hash % (uint)Math.Pow(10, count)).ToString($"D{count}");
    }

    public static AppState App(DateTimeOffset now, bool isEmpty = false)
    {
        var app = new AppState(state => new ExampleActions(state));
        if (isEmpty) return app;
        Add(app, "Work", "vpn.example.com:1194", now);
        Add(app, "Lab", "203.0.113.10:443", now, transport: "TCP");
        Add(app, "Data Center", "vpn2.example.com:1194", now);
        Add(app, "Staging", "staging.example.com:1194", now, hasCode: false);
        app.ShowProfile();
        return app;
    }

    public static ProfileState Add(
        AppState app, string name, string server, DateTimeOffset now, string transport = "UDP", bool hasCode = true)
    {
        var profile = new ProfileState(app, app.Actions)
        {
            Name = name, Server = server, Transport = transport, FileName = name.ToLowerInvariant().Replace(' ', '-') + ".ovpn",
            UserName = "alice", Now = now, Code = hasCode ? Code(name, now) : null
        };
        app.Insert(profile);
        return profile;
    }

    public static ProfileState AddAccount(
        AppState app, string name, DateTimeOffset now, string userName = "", bool hasPassword = false, bool hasCode = false)
    {
        var account = new ProfileState(app, app.Actions)
        {
            IsAccount = true, Name = name, SignsIn = false, UserName = userName, HasPassword = hasPassword, Now = now, Code = hasCode ? Code(name, now) : null
        };
        app.Insert(account);
        return account;
    }

    public static ProfileState AddAnyConnect(AppState app, string name, DateTimeOffset now, string server = "vpn.example.com:443", bool hasCode = true)
    {
        var profile = new ProfileState(app, app.Actions)
        {
            IsAnyConnect = true, Name = name, Server = server, Transport = "TLS", UserName = "alice", Now = now, SendsCodeSeparately = true, HasSecret = hasCode,
            Code = hasCode ? Code(name, now) : null, Target = new(server.Split(':')[0], 443, "engineering", "", "alice", "")
        };
        app.Insert(profile);
        return profile;
    }

    public static Connection.Up Up(DateTimeOffset since) => new(
        since, since.AddSeconds(-2), "10.8.0.6", ["10.8.0.0/24", "10.20.0.0/16"], ["10.8.0.1"], ["corp.example.com"], 1340);

    public static Overlap Overlap(ProfileState other) =>
        new(other, ["10.20.0.0/16", "10.8.4.0/24"], ["corp.example.com"], DnsServer: "10.40.0.53", OtherDnsServer: "10.8.0.1");

    public static IReadOnlyList<ActivityEntry> ConnectedActivity(ProfileState profile, DateTimeOffset since) =>
    [
        new(since.AddSeconds(-3), string.Format(Texts.ActivityConnecting, profile.Server, profile.Transport)),
        new(since.AddSeconds(-2), Sending(profile, since.AddSeconds(-2))),
        new(since, string.Format(Texts.ActivityConnected, "10.8.0.6"), Tone.Good)
    ];

    public static string Sending(ProfileState profile, DateTimeOffset at) => profile.IsAnyConnect ? string.Format(Texts.ActivitySending, profile.UserName, "••••••••") : profile.HasCode && Code(profile.Name, at) is var code
        ? string.Format(Texts.ActivitySendingCode, profile.UserName, "••••••••+" + CodeState.Half(code.Current), code.Seconds)
        : string.Format(Texts.ActivitySending, profile.UserName, profile.AsksCode ? "••••••••+••• •••" : "••••••••");

    public static ReviewState Review(AppState app, string fileName = "work.ovpn", string folder = "Downloads", string? outside = null)
    {
        var review = new ReviewState(app, app.Actions)
        {
            FileName = fileName, Folder = folder, Server = "vpn.example.com:1194", Transport = "UDP",
            Certificates = string.Format(outside == null ? Texts.CertificatesInside : Texts.CertificatesOutside, "CA, client certificate and key"),
            Outside = outside == null ? null : new([outside]),
            Skipped = [new(9, "script-security 2"), new(10, "up /etc/openvpn/update-dns"), new(14, "block-outside-dns")],
            SkipsScripts = true, SkipsWindowsOptions = true,
            Name = "Work", UserName = "alice", Password = "password"
        };
        review.Secret.IsRequired = true;
        return review;
    }
}
