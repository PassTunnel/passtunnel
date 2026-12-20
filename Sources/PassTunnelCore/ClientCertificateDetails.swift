#if os(macOS)
import Foundation
import PassTunnelKit
import PassTunnelVPNConfig
import Security

// What the app shows about a client certificate and how its editor stores one with the profile's other secrets. The
// import and its checks are in ClientCertificate.swift.

/// Who a client certificate is issued to and until when it is valid: nothing secret, and never the key.
public struct ClientCertificateDetails: Equatable, Sendable {
    /// Days before the end from which the app warns.
    public static let warningDays = 30

    public var subject: String
    public var expires: Date

    public init(subject: String, expires: Date) {
        self.subject = subject
        self.expires = expires
    }

    /// Reads the first certificate, the one the key belongs to.
    public init?(_ identity: ClientIdentity) {
        let lines = identity.certificates.components(separatedBy: "\n")
        guard let end = lines.firstIndex(of: "-----END CERTIFICATE-----"), end > 1,
            let der = Data(base64Encoded: lines[1..<end].joined()),
            let certificate = SecCertificateCreateWithData(nil, der as CFData),
            let values = SecCertificateCopyValues(certificate, [kSecOIDX509V1ValidityNotAfter] as CFArray, nil) as? [String: [String: Any]],
            let seconds = values[kSecOIDX509V1ValidityNotAfter as String]?[kSecPropertyKeyValue as String] as? NSNumber
        else { return nil }
        // The name comes from a file: shown on one line, without control characters, and not endless.
        let name = (SecCertificateCopySubjectSummary(certificate) as String? ?? "")
            .components(separatedBy: .controlCharacters).joined(separator: " ").trimmingCharacters(in: .whitespaces)
        subject = String(name.prefix(128))
        expires = Date(timeIntervalSinceReferenceDate: seconds.doubleValue)
    }

    public enum Validity: Equatable, Sendable {
        case valid
        /// Ends within `warningDays`; 0 is today.
        case expiresSoon(days: Int)
        case expired
    }

    public func validity(at now: Date, calendar: Calendar = .current) -> Validity {
        guard expires > now else { return .expired }
        let days = calendar.dateComponents([.day], from: calendar.startOfDay(for: now), to: calendar.startOfDay(for: expires)).day ?? 0
        return days <= Self.warningDays ? .expiresSoon(days: days) : .valid
    }
}

/// What the app can tell about the certificate a profile has.
public enum StoredClientCertificate: Equatable, Sendable {
    case none
    case details(ClientCertificateDetails)
    /// Encrypted ("Confirm with Touch ID") and not unlocked.
    case locked
    /// The profile names a certificate the secret store does not have, or has another one.
    case missing
}

extension ClientCertificate {
    /// What a chosen file holds, told from its form alone, so the app knows what to ask for next.
    public enum FileKind: Equatable, Sendable {
        /// PKCS #12: the key is inside, and a passphrase usually locks it.
        case bundle
        case certificateAndKey
        /// PEM without a private key, which is then in a file of its own.
        case certificateOnly
        case other
    }

    public static func kind(of file: URL) -> FileKind {
        guard let handle = try? FileHandle(forReadingFrom: file) else { return .other }
        defer { try? handle.close() }
        guard let data = try? handle.read(upToCount: 256 * 1024), let first = data.first else { return .other }
        if first == 0x30 { return .bundle }
        let text = String(decoding: data, as: UTF8.self)
        guard text.contains("-----BEGIN CERTIFICATE-----") else { return .other }
        return text.contains("PRIVATE KEY-----") ? .certificateAndKey : .certificateOnly
    }

    /// The certificate of `p`, without asking: only what is stored plain or unlocked already.
    @MainActor
    public static func stored(_ p: Profile, vault: SecretVault) -> StoredClientCertificate {
        guard let revision = p.clientIdentity else { return .none }
        if let value = vault.available(p.id, .identity) {
            let prefix = revision.uuidString + "\n"
            guard value.hasPrefix(prefix),
                let identity = try? JSONDecoder().decode(ClientIdentity.self, from: Data(value.dropFirst(prefix.count).utf8)),
                let details = ClientCertificateDetails(identity)
            else { return .missing }
            return .details(details)
        }
        return Secrets.has(p.id, .identity) ? .locked : .missing
    }

    /// The value `resolve` reads for `revision`, for an editor that stores all of a profile's new secrets together
    /// (`SecretVault.store(_:_:)`: that is what gives a profile from another Mac a new key).
    public static func storedValue(_ identity: ClientIdentity, revision: UUID) throws -> String {
        revision.uuidString + "\n" + String(decoding: try JSONEncoder().encode(identity), as: UTF8.self)
    }
}

extension SecretVault {
    /// Deletes the certificate of a profile that no longer names one.
    package func removeIdentity(_ id: String) throws {
        try Secrets.deleteChecked(id, .identity)
        reset(id)
    }
}

/// A failed connect that is about the client certificate, for the app's wording and its way to the certificate field.
public enum ClientCertificateProblem: CaseIterable, Sendable {
    /// The server wants one and got none.
    case required
    case refused
    /// The gateway asked for it once more for the tunnel, which only the sign-in supports.
    case askedAgain
    case expired
    /// Not in the secret store, or not the one the profile names.
    case missing
    /// Stored, but it cannot be decrypted or its key does not match.
    case unusable

    /// Compared with the errors Core reports, so nothing but those fixed texts counts. `error`: the last error's words.
    public init?(_ failure: ConnectionFailure?, error: String?) {
        if let error, error == PTError.protectedSecretUnreadable(.identity).localizedDescription {
            self = .unusable
            return
        }
        guard let reason = failure?.reason else { return nil }
        if let known = Self.reasons.first(where: { $0.value == reason }) {
            self = known.key
        } else if reason == Self.sentence("client certificate missing or incorrect") {
            self = .refused
        } else if [ClientIdentity.Failure.malformed, .passphrase].contains(where: { $0.description == reason }) {
            self = .unusable
        } else {
            return nil
        }
    }

    private static func sentence(_ log: String) -> String? {
        guard case .signInUnusable(let text)? = VPNLog.clientCertificateError(log) else { return nil }
        return text
    }

    /// The reason Core gives for each (`ConnectionFailure.reason`).
    public static let reasons: [ClientCertificateProblem: String] = {
        var all: [ClientCertificateProblem: String] = [
            // `ConnectionManager.anyConnectEnded`
            .askedAgain: "The gateway requested or refused a client certificate during tunnel setup. Only sign-in supports client certificates.",
            .expired: ClientIdentity.Failure.expired.description,
            .missing: ClientIdentity.Failure.missing.description,
            .unusable: ClientIdentity.Failure.mismatch.description
        ]
        all[.required] = sentence("client certificate required")
        all[.refused] = sentence("client certificate rejected")
        return all
    }()
}
#endif
