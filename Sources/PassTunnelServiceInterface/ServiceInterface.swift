import PassTunnelCBoundary
import PassTunnelVPNConfig

#if os(Windows)
import FoundationEssentials
#else
import Foundation
#endif

// The C functions of PassTunnelServiceCore, for the privileged service: the OpenVPN sanitizer and nothing else.
// docs/WINDOWS_C_INTERFACE.md describes them.

@_cdecl("passtunnel_interface_version")
public func passtunnelInterfaceVersion() -> Int32 { CBoundary.version }

@_cdecl("passtunnel_free")
public func passtunnelFree(_ buffer: UnsafeMutablePointer<UInt8>?, _ length: Int) { CBoundary.free(buffer, length) }

/// `HelperCore.maxConfigBytes`, the macOS helper's limit.
private let maxConfigBytes = 1 << 20

private struct Sanitized: Encodable {
    struct Violation: Encodable {
        let line: Int
        let directive: String
        let reason: String
    }
    var output: String?
    var violations: [Violation]?
    var verb: Int?
    var tlsVersionMin: [String]
    var windows: WindowsOptions?
}

/// What the sanitizer lets through because it means nothing on the Mac and Linux.
private struct WindowsOptions: Encodable {
    /// Options that change something outside the tunnel, or choose how OpenVPN sets what the service sets itself. They
    /// are common in profiles for Windows, above all `block-outside-dns`, so the service leaves them out instead of
    /// refusing the profile. `show-net-up` is one too, but the sanitizer refuses it.
    static let ignored: Set<String> = [
        "block-outside-dns", "register-dns", "dhcp-renew", "dhcp-release", "dhcp-pre-release", "dhcp-internal",
        "rdns-internal", "ip-win32", "route-method", "tap-sleep", "pause-exit", "windows-driver", "disable-dco",
        // The service reads what OpenVPN prints, so its form is not the profile's to choose.
        "suppress-timestamps", "machine-readable-output", "errors-to-stderr"
    ]

    struct PullFilter: Encodable {
        let action: String
        let text: String
    }

    /// Lines of `output` that must not reach OpenVPN.
    var withoutEffect: [Int] = []
    var refused: [Sanitized.Violation] = []

    /// `pull-filter` in the order of the profile. The service's own filters come first on the command line, so it has to
    /// put these before them.
    var pullFilters: [PullFilter] = []
    /// `client` or `pull`: the server sends options, and OpenVPN's log has to show them.
    var pullsOptions = false
    /// `route-nopull`: neither routes nor DNS from the server.
    var ignoresPushedRoutes = false
    /// The words of each `dns` and `dhcp-option`: the service sets DNS, not OpenVPN.
    var dnsOptions: [[String]] = []

    init(_ config: String) {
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

@_cdecl("passtunnel_sanitize")
public func passtunnelSanitize(
    _ config: UnsafePointer<UInt8>?, _ length: Int,
    _ result: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>?, _ resultLength: UnsafeMutablePointer<Int>?
) -> Int32 {
    CBoundary.reply(result, resultLength) {
        let text = try CBoundary.text(config, length, limit: maxConfigBytes)
        var output: String?
        var violations: [Sanitized.Violation]?
        do {
            output = try OVPNSanitizer.sanitize(text)
        } catch let failure as OVPNSanitizer.Failure {
            violations = failure.violations.map { .init(line: $0.line, directive: $0.directive, reason: $0.reason) }
        }
        let encoder = JSONEncoder()
        encoder.keyEncodingStrategy = .convertToSnakeCase
        return try encoder.encode(
            Sanitized(
                output: output, violations: violations, verb: OVPNSanitizer.verbosity(of: output ?? text),
                tlsVersionMin: OVPNSanitizer.tlsVersionFloor(of: output ?? text), windows: output.map(WindowsOptions.init)))
    }
}
