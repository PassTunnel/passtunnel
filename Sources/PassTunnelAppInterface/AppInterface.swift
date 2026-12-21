import Foundation
import PassTunnelCBoundary
import PassTunnelKit
import PassTunnelVPNConfig

// The C functions of PassTunnelAppCore, for the app. docs/WINDOWS_C_INTERFACE.md describes them; the operations
// are in Operations.swift.

@_cdecl("passtunnel_interface_version")
public func passtunnelInterfaceVersion() -> Int32 { CBoundary.version }

@_cdecl("passtunnel_free")
public func passtunnelFree(_ buffer: UnsafeMutablePointer<UInt8>?, _ length: Int) { CBoundary.free(buffer, length) }

/// `FileIO.maxReadSize`, the largest file the Mac app reads.
private let maxRequestBytes = 8 << 20

@_cdecl("passtunnel_call")
public func passtunnelCall(
    _ operation: UnsafePointer<UInt8>?, _ operationLength: Int,
    _ request: UnsafePointer<UInt8>?, _ requestLength: Int,
    _ result: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>?, _ resultLength: UnsafeMutablePointer<Int>?
) -> Int32 {
    CBoundary.reply(result, resultLength) {
        guard let run = Operations.all[try CBoundary.text(operation, operationLength, limit: 64)] else {
            throw CBoundary.Status.unknownOperation
        }
        let request = Data(try CBoundary.text(request, requestLength, limit: maxRequestBytes).utf8)
        var reply: [String: Output]
        do {
            reply = try run(request)
        } catch let error as PTError {
            reply = ["error": try Output.error(error)]
        } catch let error as RouteEntry.ListError {
            reply = ["error": Output.error(error)]
        }
        let encoder = JSONCoding.encoder()
        encoder.outputFormatting = [.withoutEscapingSlashes]
        return try encoder.encode(reply)
    }
}

/// A value in a reply. Unlike a struct's nil properties, `null` is written.
enum Output: Encodable {
    case null
    case bool(Bool)
    case integer(Int)
    case string(String)
    case list([Output])
    case object([String: Output])
    case profile(Profile)

    static func optional(_ string: String?) -> Output { string.map { .string($0) } ?? .null }

    func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        switch self {
        case .null: try c.encodeNil()
        case .bool(let v): try c.encode(v)
        case .integer(let v): try c.encode(v)
        case .string(let v): try c.encode(v)
        case .list(let v): try c.encode(v)
        case .object(let v): try c.encode(v)
        case .profile(let v): try c.encode(v)
        }
    }

    /// The `error` of fixtures/README.md.
    static func error(_ error: PTError) throws -> Output {
        func kind(_ kind: String, _ detail: String? = nil) -> Output {
            .object(["kind": .string(kind)].merging(detail.map { ["detail": .string($0)] } ?? [:]) { a, _ in a })
        }
        switch error {
        case .invalidSecret: return kind("invalid_secret")
        case .invalidOTPAuthURI(let reason): return kind("invalid_otpauth_uri", reason)
        case .hotpNotSupported: return kind("hotp_not_supported")
        case .invalidTemplate(let reason): return kind("invalid_template", reason)
        case .unsupportedShareFile: return kind("unsupported_share_file")
        case .ovpnReferencedFile(let path): return kind("ovpn_referenced_file", path)
        case .ovpnNotAllowed(let violations):
            return .object(["kind": .string("ovpn_not_allowed"), "violations": .list(violations.map { .string($0) })])
        case .fileTooLarge(let name): return kind("file_too_large", name)
        case .fileError(let path): return kind("file_error", path)
        case .invalidFile(let name): return kind("invalid_file", name)
        case .invalidField(let field): return kind("invalid_field", field)
        case .emptyName: return kind("empty_name")
        case .wrongProfileType(let id): return kind("wrong_profile_type", id)
        case .unsupportedProfileType(let type): return kind("unsupported_profile_type", type)
        default: throw CBoundary.Status.failed
        }
    }

    static func error(_ error: RouteEntry.ListError) -> Output {
        let detail: String
        switch error {
        case .invalid(let line): detail = "line \(line): not an address, network or host name"
        case .notRoutable(let line): detail = "line \(line): not a routable address"
        case .outsideIPv6(let line): detail = "line \(line): IPv6 bypass routes are not supported"
        case .tooMany(let line): detail = "line \(line): use at most \(RouteEntry.maxEntries) entries"
        }
        return .object(["kind": .string("invalid_route"), "detail": .string(detail)])
    }
}
