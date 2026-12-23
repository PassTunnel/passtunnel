/// What the sanitizer lets through because it means nothing on the Mac and Linux, for Windows only: the privileged service there
/// carries it out, and the app shows it when a profile is imported (docs/WINDOWS_PRIVILEGED_SERVICE.md, "Config").
public struct OVPNWindowsOptions {
    /// Options that change something outside the tunnel, or choose how OpenVPN sets what the service sets itself. They
    /// are common in profiles for Windows, above all `block-outside-dns`, so the service leaves them out instead of
    /// refusing the profile. `show-net-up` is one too, but the sanitizer refuses it.
    static let ignored: Set<String> = [
        "block-outside-dns", "register-dns", "dhcp-renew", "dhcp-release", "dhcp-pre-release", "dhcp-internal",
        "rdns-internal", "ip-win32", "route-method", "tap-sleep", "pause-exit", "windows-driver", "disable-dco",
        // With it OpenVPN waits for its address before it tells the service which one that is, so both wait for each other.
        "route-delay",
        // The service reads what OpenVPN prints, so its form is not the profile's to choose.
        "suppress-timestamps", "machine-readable-output", "errors-to-stderr"
    ]

    public struct PullFilter: Encodable {
        public let action: String
        public let text: String
    }

    /// Lines that must not reach OpenVPN: those of `leftOut`, and those that the service follows itself.
    public private(set) var withoutEffect: [Int] = []

    /// Lines without any effect on Windows.
    public private(set) var leftOut: [OVPNSanitizer.Directive] = []
    public private(set) var refused: [OVPNSanitizer.Violation] = []

    /// `pull-filter` in the order of the profile. The service's own filters come first on the command line, so it has to
    /// put these before them.
    public private(set) var pullFilters: [PullFilter] = []
    /// `client` or `pull`: the server sends options, and OpenVPN's log has to show them.
    public private(set) var pullsOptions = false
    /// `route-nopull`: neither routes nor DNS from the server.
    public private(set) var ignoresPushedRoutes = false
    /// The words of each `dns` and `dhcp-option`: the service sets DNS, not OpenVPN.
    public private(set) var dnsOptions: [[String]] = []

    public init(_ config: String) {
        OVPNSanitizer.forEachDirective(in: config) { directive in
            let isIgnored = Self.ignored.contains(directive.name)
            let isRedirect = directive.name == "redirect-gateway" || directive.name == "redirect-private"
            let isTakenOver = directive.name == "pull-filter" || directive.name == "dns" || directive.name == "dhcp-option"
            var reason: String?
            if directive.name == "cryptoapicert" {
                reason = "the service must not use the machine's certificates"
            } else if directive.isBlock, isIgnored || isRedirect || isTakenOver || directive.name == "route-nopull" {
                reason = "not allowed as a block"
            } else if isRedirect, directive.args.contains("block-local") {
                reason = "block-local is not supported"
            } else if isIgnored {
                leftOut.append(directive)
                withoutEffect.append(directive.line)
            } else if directive.name == "client" || directive.name == "pull" {
                pullsOptions = true
            } else if directive.name == "route-nopull" {
                ignoresPushedRoutes = true
            } else if directive.name == "pull-filter" {
                // As OpenVPN reads it (options.c).
                if directive.args.count == 2, ["accept", "ignore", "reject"].contains(directive.args[0]) {
                    pullFilters.append(.init(action: directive.args[0], text: directive.args[1]))
                    withoutEffect.append(directive.line)
                } else {
                    reason = "wants accept, ignore or reject, and a text"
                }
            } else if isTakenOver {
                dnsOptions.append([directive.name] + directive.args)
                withoutEffect.append(directive.line)
            }
            if let reason { refused.append(.init(line: directive.line, directive: directive.name, reason: reason)) }
        }
    }
}
