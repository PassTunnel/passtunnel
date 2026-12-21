#if os(Windows)
import FoundationEssentials
#else
import Foundation
#endif

/// The only form accepted across the privilege boundary. No file names, passwords,
/// bag attributes, encryption headers, provider URIs or additional keys.
public struct ClientIdentity: Codable, Equatable, Sendable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    public let certificates: String
    public let key: String
    public var description: String { "ClientIdentity(<redacted>)" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: [:]) }

    public enum Failure: Error, LocalizedError, CustomStringConvertible {
        case malformed, missing, passphrase, mismatch, expired, unavailable

        public var description: String {
            switch self {
            case .malformed: return "Invalid client identity. Import one private key and its certificate in PEM or PKCS #12 format."
            case .missing: return "The saved client certificate is missing or changed. Import it again."
            case .passphrase: return "Cannot unlock the client identity. Check the passphrase and file format."
            case .mismatch: return "The private key does not match the client certificate."
            case .expired: return "The client certificate has expired. Import a renewed certificate."
            case .unavailable: return "The system certificate tool is unavailable."
            }
        }
        public var errorDescription: String? { description }
    }

    public init(certificates: String, key: String) throws {
        self.certificates = certificates
        self.key = key
        guard certificates.utf8.count <= 24576, key.utf8.count <= 8192 else { throw Failure.malformed }
        try Self.check(certificates, label: "CERTIFICATE", limit: 8)
        try Self.check(key, label: "PRIVATE KEY", limit: 1)
    }

    enum CodingKeys: String, CodingKey { case certificates, key }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        try self.init(certificates: c.decode(String.self, forKey: .certificates), key: c.decode(String.self, forKey: .key))
    }

    /// Require canonical PEM and a single definite-length DER object per block.
    /// The TLS library remains responsible for interpreting X.509 and PKCS #8.
    private static func check(_ text: String, label: String, limit: Int) throws {
        let begin = "-----BEGIN \(label)-----\n"
        let end = "-----END \(label)-----\n"
        let blocks = text.components(separatedBy: end)
        guard (1...limit).contains(blocks.count - 1), blocks.last == "" else { throw Failure.malformed }
        for block in blocks.dropLast() {
            guard block.hasPrefix(begin),
                let der = Data(base64Encoded: block.dropFirst(begin.count).filter { $0 != "\n" }),
                der.count >= 32, der.first == 0x30,
                block == begin + der.base64EncodedString(options: [.lineLength64Characters, .endLineWithLineFeed]) + "\n"
            else { throw Failure.malformed }
            let offset: Int
            switch der[1] {
            case 0...127 where Int(der[1]) == der.count - 2: offset = 2
            case 129 where der[2] >= 128 && Int(der[2]) == der.count - 3: offset = 3
            case 130 where der[2] != 0 && Int(der[2]) * 256 + Int(der[3]) == der.count - 4: offset = 4
            default: throw Failure.malformed
            }
            if label == "PRIVATE KEY" {
                guard der.dropFirst(offset).starts(with: [2, 1, 0, 0x30]) else { throw Failure.malformed }
            } else if der[offset] != 0x30 {
                throw Failure.malformed
            }
        }
    }

    public static let certificateFile = "/client.pem"
    public static let keyFile = "/client.key"

    public var logSecrets: [String] {
        (certificates + key).split(separator: "\n").map(String.init)
    }
}
