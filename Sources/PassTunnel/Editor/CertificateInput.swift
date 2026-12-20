import Foundation
import PassTunnelCore
import PassTunnelVPNConfig

/// The client certificate in the editor (FortiGate, Cisco AnyConnect, Palo Alto GlobalProtect): the file chosen, what
/// is still needed to open it, and the certificate it holds once it is open. Nothing is stored before Save, and the
/// passphrase is dropped as soon as the file is open.
struct CertificateInput: Equatable {
    /// A certificate that is open and checked, ready to be stored. `revision` ties it to the profile.
    struct Opened: Equatable {
        let identity: ClientIdentity
        let revision: UUID
        let details: ClientCertificateDetails
    }

    private(set) var file: URL?
    private(set) var keyFile: URL?
    private(set) var kind = ClientCertificate.FileKind.other
    var passphrase = ""
    /// The file does not open without a passphrase.
    private(set) var locked = false
    private(set) var checking = false
    private(set) var opened: Opened?
    var error: String?
    /// The saved certificate goes away on Save.
    var removesStored = false

    var hasFile: Bool { file != nil }
    var needsKeyFile: Bool { hasFile && opened == nil && kind == .certificateOnly && keyFile == nil }
    /// A file was chosen and is not open yet, so it cannot be saved.
    var isPending: Bool { hasFile && opened == nil }
    var asksPassphrase: Bool { isPending && locked }

    /// What stops Save, when no attempt has said so already.
    var missingStep: String? {
        guard isPending else { return nil }
        return needsKeyFile
            ? String(localized: "Choose the private key that belongs to this certificate.")
            : String(localized: "Enter the passphrase of this file.")
    }

    mutating func choose(_ url: URL) {
        self = CertificateInput()
        file = url
        kind = ClientCertificate.kind(of: url)
        if kind == .other { error = Self.message(for: ClientIdentity.Failure.malformed) }
    }

    mutating func chooseKey(_ url: URL) {
        keyFile = url
        checking = false
        passphrase = ""
        locked = false
        error = nil
    }

    /// Starts opening the file; nil when there is nothing to try yet.
    mutating func begin() -> (file: URL, keyFile: URL?, passphrase: String)? {
        guard let file, isPending, !needsKeyFile, kind != .other, !checking else { return nil }
        if locked && passphrase.isEmpty {
            error = missingStep
            return nil
        }
        checking = true
        error = nil
        return (file, keyFile, passphrase)
    }

    /// The result of `begin`. The first try has no passphrase: that a file needs one is not an error.
    mutating func finish(_ result: Result<ClientIdentity, Error>) {
        checking = false
        switch result {
        case .success(let identity):
            guard let details = ClientCertificateDetails(identity) else {
                error = Self.message(for: ClientIdentity.Failure.malformed)
                return
            }
            opened = Opened(identity: identity, revision: UUID(), details: details)
            passphrase = ""
            locked = false
        case .failure(let failure):
            if case ClientIdentity.Failure.passphrase = failure, !locked {
                locked = true
            } else {
                error = Self.message(for: failure)
            }
        }
    }

    static func message(for error: Error) -> String {
        guard let failure = error as? ClientIdentity.Failure else { return error.localizedDescription }
        switch failure {
        case .malformed:
            return String(localized: "This file can’t be used. Choose a .p12 or .pfx file, or a PEM file with one certificate and its private key.")
        case .missing: return String(localized: "The saved certificate is missing. Choose its file again.")
        case .passphrase: return String(localized: "The file didn’t open. Check the passphrase.")
        case .mismatch: return String(localized: "The private key doesn’t belong to this certificate.")
        case .expired: return String(localized: "This certificate has expired. Ask your IT team for a new one.")
        case .unavailable: return String(localized: "The certificate couldn’t be checked on this Mac. Try again.")
        }
    }

    /// For `EditorPreviewRenderer`: an open file. The identity only has the form of one.
    static func preview(file: String, opened details: ClientCertificateDetails) -> CertificateInput {
        var input = preview(file: file)
        func pem(_ label: String, _ body: [UInt8]) -> String {
            let text = Data([0x30, UInt8(body.count)] + body).base64EncodedString(options: [.lineLength64Characters, .endLineWithLineFeed])
            return "-----BEGIN \(label)-----\n\(text)\n-----END \(label)-----\n"
        }
        let filler = [UInt8](repeating: 0, count: 40)
        if let identity = try? ClientIdentity(
            certificates: pem("CERTIFICATE", [0x30] + filler), key: pem("PRIVATE KEY", [2, 1, 0, 0x30] + filler))
        {
            input.opened = Opened(identity: identity, revision: UUID(), details: details)
        }
        return input
    }

    /// For `EditorPreviewRenderer`: a fixed state, without reading a file.
    static func preview(
        file: String, locked: Bool = false, passphrase: String = "", needsKeyFile: Bool = false, error: String? = nil
    ) -> CertificateInput {
        var input = CertificateInput()
        input.file = URL(fileURLWithPath: "/" + file)
        input.kind = needsKeyFile ? .certificateOnly : .bundle
        input.locked = locked
        input.passphrase = passphrase
        input.error = error
        return input
    }
}

extension EditorModel {
    /// The types whose certificate is a secret of the profile; OpenVPN's is in its configuration.
    var takesCertificate: Bool { draft.type == .forti || draft.type.usesOpenConnect }

    /// The certificate saved with the profile, unless it is being replaced or removed.
    var shownStoredCertificate: StoredClientCertificate {
        guard !certificate.hasFile, !certificate.removesStored else { return .none }
        return isPreview ? previewCertificate : original.map { ClientCertificate.stored($0, vault: vault) } ?? .none
    }

    var hasStoredCertificate: Bool { original?.clientIdentity != nil }

    /// The profile has a certificate, or a file for one is chosen.
    var usesCertificate: Bool { takesCertificate && (certificate.hasFile || (hasStoredCertificate && !certificate.removesStored)) }

    func chooseCertificate(_ url: URL) {
        saveErrors[.certificate] = nil
        certificate.choose(url)
        Task { await openCertificate() }
    }

    func chooseCertificateKey(_ url: URL) {
        saveErrors[.certificate] = nil
        certificate.chooseKey(url)
        Task { await openCertificate() }
    }

    /// Drops a chosen file, which brings the saved certificate back; without one, removes the saved one on Save.
    func removeCertificate() {
        saveErrors[.certificate] = nil
        let hadFile = certificate.hasFile
        certificate = CertificateInput()
        certificate.removesStored = !hadFile && hasStoredCertificate
    }

    func keepStoredCertificate() { certificate = CertificateInput() }

    /// Opens the chosen file with the passphrase typed so far, off the main thread. A result for a file that was
    /// replaced meanwhile is dropped.
    func openCertificate() async {
        // Save while a try still runs: its result decides what is left to do.
        while certificate.checking { try? await Task.sleep(for: .milliseconds(50)) }
        guard !isPreview, let attempt = certificate.begin() else { return }
        saveErrors[.certificate] = nil
        let result = await Task.detached(priority: .userInitiated) {
            Result { try ClientCertificate.load(attempt.file, keyFile: attempt.keyFile, passphrase: attempt.passphrase) }
        }.value
        guard certificate.file == attempt.file, certificate.keyFile == attempt.keyFile, certificate.checking else { return }
        certificate.finish(result)
    }
}
