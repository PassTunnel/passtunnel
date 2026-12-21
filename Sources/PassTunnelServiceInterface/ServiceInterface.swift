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

        init(_ violation: OVPNSanitizer.Violation) {
            line = violation.line
            directive = violation.directive
            reason = violation.reason
        }
    }
    var output: String?
    var violations: [Violation]?
    var verb: Int?
    var tlsVersionMin: [String]
    var windows: WindowsOptions?
}

/// `OVPNWindowsOptions` as the service reads it.
private struct WindowsOptions: Encodable {
    let withoutEffect: [Int]
    let refused: [Sanitized.Violation]
    let pullFilters: [OVPNWindowsOptions.PullFilter]
    let pullsOptions: Bool
    let ignoresPushedRoutes: Bool
    let dnsOptions: [[String]]

    init(_ config: String) {
        let options = OVPNWindowsOptions(config)
        withoutEffect = options.withoutEffect
        refused = options.refused.map(Sanitized.Violation.init)
        pullFilters = options.pullFilters
        pullsOptions = options.pullsOptions
        ignoresPushedRoutes = options.ignoresPushedRoutes
        dnsOptions = options.dnsOptions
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
            violations = failure.violations.map(Sanitized.Violation.init)
        }
        let encoder = JSONEncoder()
        encoder.keyEncodingStrategy = .convertToSnakeCase
        return try encoder.encode(
            Sanitized(
                output: output, violations: violations, verb: OVPNSanitizer.verbosity(of: output ?? text),
                tlsVersionMin: OVPNSanitizer.tlsVersionFloor(of: output ?? text), windows: output.map(WindowsOptions.init)))
    }
}
