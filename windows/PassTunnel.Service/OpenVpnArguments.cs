namespace PassTunnel.Service;

/// The command line of openvpn.exe. Everything the service relies on is here, not in the config.
internal static class OpenVpnArguments
{
    /// The installer's own copy, which no other program updates or removes (docs/WINDOWS_INSTALLER.md).
    public static string Program { get; } = Path.Combine(AppContext.BaseDirectory, "openvpn", "openvpn.exe");

    /// Pushed options OpenVPN needs, as prefixes. Everything else the server pushes is dropped: IPv6, `verb` and whatever a
    /// later OpenVPN adds. DNS, too, but the service sees what was dropped (`PushedOptions`).
    internal static readonly string[] AcceptedPushes =
    [
        "ifconfig ", "topology ", "route-gateway ",
        // OpenVPN reads them and sets none.
        "route ", "redirect-gateway",
        "ping ", "ping-restart ", "ping-exit ", "inactive ",
        "session-timeout ", "explicit-exit-notify", "peer-id ", "cipher ", "protocol-flags ", "key-derivation ", "tun-mtu ",
        // Large pushes come in parts, and each says whether there is more.
        "push-continuation ",
        // Signs in again after an hour in place of the password or code.
        "auth-token ", "auth-token-user ",
        // Not supported by the driver. OpenVPN has to know, or it would connect and garble everything.
        "compress", "comp-lzo"
    ];

    /// `adapter` is null only in the checks that run without Windows.
    public static string[] For(CheckedConfig config, string? adapter, int managementPort, bool signsIn)
    {
        List<string> arguments = [];
        void Add(params string[] some) => arguments.AddRange(some);

        // The profile's own filters are among these and no longer in the config.
        foreach (var filter in PullFilters.Merge(config.PullFilters, AcceptedPushes)) Add("--pull-filter", filter.Action, filter.Text);
        // A default that the config may change, as on the Mac.
        Add("--server-poll-timeout", "10");

        // Through a pipe: the config holds the private key and is never written to disk.
        Add("--config", "stdin");

        // After the config, so that these win.
        if (adapter != null) Add("--dev-node", adapter);
        // OpenVPN changes no network setting and starts no program.
        Add("--ifconfig-noexec", "--route-noexec", "--script-security", "0");
        Add("--management", "127.0.0.1", managementPort.ToString());
        Add("--management-client", "--management-hold", "--management-query-passwords", "--management-up-down");
        // Forgets the sign-in once it is sent, and tries each server of the profile once. Between two servers OpenVPN waits
        // for the service (`OpenVpnControl.Hold`).
        Add("--auth-nocache", "--auth-retry", "none", "--connect-retry-max", "1");
        // Without an answer for one or two seconds OpenVPN asks again. A server from 2.6 on answers each time with a session id that changes every 30
        // seconds, so two late answers can have two. OpenVPN would go over to the second one, the server stays with the first, and neither
        // understands the other until the time is up. With this, the first answer counts.
        Add("--single-session");
        // The service reads the server's DNS settings from what OpenVPN prints at level 3, every line of it. From 4 on, the log has
        // the server's session token.
        Add("--verb", "3", "--mute", "0");
        Add(["--tls-version-min", .. config.TlsVersionMin]);
        // Without a file name, OpenVPN asks on the management interface.
        if (signsIn) Add("--auth-user-pass");
        return [.. arguments];
    }
}
