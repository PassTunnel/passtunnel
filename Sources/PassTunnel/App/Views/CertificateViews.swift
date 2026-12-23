import PassTunnelCore
import PassTunnelKit
import SwiftUI

// The client certificate of a FortiGate, Cisco AnyConnect or Palo Alto GlobalProtect profile in the main window: the
// notice that it ends soon or has ended, and the card after a connect that failed because of it. "What the server
// receives" names it (ServerReceivesCard.swift), and the editor changes it (CertificateRows.swift).

extension AppModel {
    /// The certificate of `p` as far as it shows without asking.
    func storedCertificate(_ p: Profile) -> StoredClientCertificate {
        if previewStates != nil { return previewCertificates[p.id] ?? .none }
        guard p.clientIdentity != nil else { return .none }
        return CertificateCache.stored(p, vault: vault)
    }

    /// The last failure of `p` is about its client certificate.
    func certificateProblem(_ p: Profile) -> ClientCertificateProblem? {
        guard p.type == .forti || p.type.usesOpenConnect else { return nil }
        let problem = ClientCertificateProblem(failure(p.id), error: error(p.id))
        // Nothing was there to refuse: the server wants one.
        return problem == .refused && p.clientIdentity == nil ? .required : problem
    }

    /// `status` with short words for a failure about the certificate, which the card under it explains.
    func certificateWords(_ p: Profile, _ status: DisplayStatus) -> DisplayStatus {
        guard case .failed(.message) = status, let problem = certificateProblem(p) else { return status }
        return .failed(.message(problem.title))
    }
}

/// The certificates read from the secret store, kept while the profile names the same one and it stays locked or not.
@MainActor
private enum CertificateCache {
    private struct Stamp: Equatable {
        var revision: UUID?
        var unlocked: Bool
        var setting: AuthRequirement
    }

    private static var cache: [String: (stamp: Stamp, stored: StoredClientCertificate)] = [:]

    static func stored(_ p: Profile, vault: SecretVault) -> StoredClientCertificate {
        let stamp = Stamp(revision: p.clientIdentity, unlocked: vault.isUnlocked(p.id, .identity), setting: p.requireAuth)
        if let entry = cache[p.id], entry.stamp == stamp { return entry.stored }
        let stored = ClientCertificate.stored(p, vault: vault)
        // A store that could not be read is asked again.
        cache[p.id] = stored == .missing ? nil : (stamp, stored)
        return stored
    }
}

extension ClientCertificateProblem {
    /// The status line.
    var title: String {
        switch self {
        case .required: return String(localized: "The server requires a client certificate")
        case .refused: return String(localized: "The server refused the client certificate")
        case .askedAgain: return String(localized: "The gateway asked for the certificate again")
        case .expired: return String(localized: "The client certificate has expired")
        case .missing: return String(localized: "The client certificate is missing")
        case .unusable: return String(localized: "The client certificate can’t be used")
        }
    }
}

/// Under the status line: the certificate ends within `ClientCertificateDetails.warningDays`, or has ended, with the way
/// to its field. Nothing when the failure card says it already.
struct CertificateNotice: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile

    var body: some View {
        if let text, model.certificateProblem(profile) == nil {
            DiagnosisRow(
                symbol: .warning, title: Text(text),
                link: (String(localized: "Change it in PassTunnel"), { model.edit(profile, at: .certificate) })
            )
            .accessibilityIdentifier("profile.\(profile.id).certificateNotice")
        }
    }

    private var text: String? {
        guard case .details(let details) = model.storedCertificate(profile) else { return nil }
        switch details.validity(at: model.now) {
        case .valid: return nil
        case .expired: return ClientCertificateProblem.expired.title
        case .expiresSoon(let days):
            switch days {
            case 0: return String(localized: "The client certificate expires today")
            case 1: return String(localized: "The client certificate expires tomorrow")
            default: return String(localized: "The client certificate expires in \(days) days")
            }
        }
    }
}

/// A connect that failed because of the client certificate: what happened, what helps, and the button to the
/// certificate field.
struct CertificateFailureCard: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile
    let problem: ClientCertificateProblem
    let credentialsSent: Bool

    var body: some View {
        let stored = model.storedCertificate(profile)
        Card(style: .compact) {
            Lead(text: Text(lead + (credentialsSent ? "" : " " + String(localized: "Your password and code were not sent."))))
            if changed(stored) {
                DiagnosisRow(
                    symbol: .check, title: Text(String(localized: "This profile has a valid certificate now")),
                    detail: Text(String(localized: "Connect again to use it.")))
            } else {
                if problem != .askedAgain, case .details(let details) = stored {
                    DiagnosisRow(
                        symbol: details.validity(at: model.now) == .valid ? .info : .warning, title: Text(certificateTitle(details)),
                        detail: Text(verbatim: CertificateSummary.validity(details, now: model.now)))
                }
                DiagnosisRow(symbol: .info, title: Text(String(localized: "Ask your IT team")), detail: Text(advice))
            }
            HStack(spacing: Spacing.xs) {
                // Another certificate would not help a gateway that asks for it twice.
                if problem != .askedAgain {
                    Button {
                        model.edit(profile, at: .certificate)
                    } label: {
                        Text(stored == .none ? String(localized: "Add Certificate…") : String(localized: "Change Certificate…"))
                    }
                    .buttonStyle(.primaryCapsule(.compact))
                    .accessibilityIdentifier("profile.\(profile.id).failure.certificate")
                }
                CopyDetailsButton(profile: profile)
            }
            .padding(.top, 2)
        }
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("profile.\(profile.id).failure")
    }

    private func certificateTitle(_ details: ClientCertificateDetails) -> String {
        details.subject.isEmpty ? CertificateSummary.name(details) : String(localized: "Certificate “\(details.subject)”")
    }

    /// The profile got what was missing since the failure.
    private func changed(_ stored: StoredClientCertificate) -> Bool {
        guard case .details(let details) = stored, details.expires > model.now else { return false }
        return problem == .required || problem == .expired || problem == .missing
    }

    private var lead: String {
        switch problem {
        case .required: return String(localized: "This server accepts the sign-in only with a client certificate.")
        case .refused: return String(localized: "The server didn’t accept the certificate of this profile.")
        case .askedAgain:
            return String(
                localized: "The gateway wanted the certificate once more while the tunnel was set up. PassTunnel can use it only for the sign-in.")
        case .expired: return String(localized: "The certificate of this profile is no longer valid, so PassTunnel didn’t use it.")
        case .missing: return String(localized: "The Keychain doesn’t have the certificate this profile names.")
        case .unusable: return String(localized: "PassTunnel couldn’t open the saved certificate. Choose its file again.")
        }
    }

    private var advice: String {
        switch problem {
        case .required: return String(localized: "They can give you the certificate file (.p12, .pfx or PEM) and its passphrase.")
        case .refused: return String(localized: "The certificate may be revoked, or issued for another server or user.")
        case .askedAgain: return String(localized: "There may be a gateway that asks for the certificate only at the sign-in.")
        case .expired: return String(localized: "They can issue a new certificate.")
        case .missing, .unusable: return String(localized: "They can give you the certificate file again if you no longer have it.")
        }
    }
}
