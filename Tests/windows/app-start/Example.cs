using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;

namespace PassTunnel.App.Start;

internal static class Example
{
    public const string Name = "Acme";

    /// As the app does it when a user adds a profile: read by the library beside `app`, encrypted for this user.
    public static void Store(string app, string folder)
    {
        var library = new Library(new PassTunnelCore(Path.Combine(Path.GetDirectoryName(app)!, Library.FileName)));
        using var report = library.Review("""
            client
            dev tun
            remote vpn.example.com 1194 udp
            auth-user-pass
            remote-cert-tls server
            block-outside-dns
            <ca>
            -----BEGIN CERTIFICATE-----
            AAAA
            -----END CERTIFICATE-----
            </ca>
            """u8.ToArray(), folder);
        using var key = library.ReadSecret("JBSWY3DPEHPK3PXP");
        new ProfileStore(new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(), library).Add(new ProfileChange
        {
            Name = Name, UserName = "alice", Format = CodeFormat.Append, Report = report, FileName = "acme.ovpn", Password = "example", CodeKey = key
        });
    }
}
