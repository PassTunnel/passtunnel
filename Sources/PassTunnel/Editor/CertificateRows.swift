import AppKit
import PassTunnelCore
import PassTunnelKit
import SwiftUI
import UniformTypeIdentifiers

/// The client certificate in the editor's sign-in card: one quiet row while there is none, else who the certificate is
/// issued to and until when it is valid. A chosen file adds the private key's row (a PEM certificate without its key)
/// and the passphrase's (a locked file) until it is open.
struct CertificateRows: View {
    @ObservedObject var model: EditorModel
    let focus: FocusState<EditorModel.Field?>.Binding

    private var input: CertificateInput { model.certificate }
    private var now: Date { model.previewNow ?? Date() }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            EditorRow(Text("Client certificate")) {
                HStack(alignment: .firstTextBaseline, spacing: Spacing.xs) {
                    summary
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .accessibilityElement(children: .combine)
                        .accessibilityLabel(Text("Client certificate"))
                        .accessibilityValue(Text(verbatim: spoken))
                    buttons
                }
                // Under the field it is about: the passphrase's error has its own row.
                if !input.asksPassphrase && !input.needsKeyFile { EditorInlineError(message: model.error(.certificate)) }
                hints
            }
            if input.isPending && (input.needsKeyFile || input.keyFile != nil) { keyRow }
            if input.asksPassphrase { passphraseRow }
        }
    }

    // MARK: what there is

    @ViewBuilder private var summary: some View {
        if let opened = input.opened {
            CertificateSummary(details: opened.details, now: now)
        } else if let file = input.file {
            HStack(spacing: Spacing.xs) {
                Text(verbatim: file.lastPathComponent)
                    .typography(.body)
                    .foregroundStyle(Palette.fg)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .help(Text(verbatim: file.lastPathComponent))
                if input.checking { ProgressView().controlSize(.small) }
            }
        } else {
            switch model.shownStoredCertificate {
            case .none: Text("None").typography(.body).foregroundStyle(Palette.fg2)
            case .details(let details): CertificateSummary(details: details, now: now)
            case .locked: Text("Saved in Keychain").typography(.body).foregroundStyle(Palette.fg)
            case .missing:
                Label("The saved certificate is missing. Choose its file again.", systemImage: "exclamationmark.triangle")
                    .typography(.hint)
                    .foregroundStyle(Palette.amber)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var spoken: String {
        if let opened = input.opened { return CertificateSummary.spoken(opened.details, now: now) }
        if let file = input.file { return file.lastPathComponent }
        switch model.shownStoredCertificate {
        case .none: return String(localized: "None")
        case .details(let details): return CertificateSummary.spoken(details, now: now)
        case .locked: return String(localized: "Saved in Keychain")
        case .missing: return String(localized: "The saved certificate is missing. Choose its file again.")
        }
    }

    private var hasSomething: Bool { input.hasFile || (model.hasStoredCertificate && !input.removesStored) }

    @ViewBuilder private var buttons: some View {
        if input.removesStored {
            Button("Undo") { model.keepStoredCertificate() }
                .buttonStyle(.secondaryCapsule(.compact))
                .accessibilityLabel(Text("Keep the client certificate"))
                .accessibilityIdentifier("editor.certificate.undo")
        } else if hasSomething {
            Button("Remove") { model.removeCertificate() }
                .buttonStyle(.secondaryCapsule(.compact))
                .accessibilityLabel(Text("Remove the client certificate"))
                .accessibilityIdentifier("editor.certificate.remove")
        }
        Button(hasSomething ? LocalizedStringKey("Replace…") : LocalizedStringKey("Choose…")) { choose() }
            .buttonStyle(.secondaryCapsule(.compact))
            .accessibilityLabel(hasSomething ? Text("Replace the client certificate") : Text("Choose a client certificate"))
            .accessibilityIdentifier("editor.certificate.choose")
    }

    @ViewBuilder private var hints: some View {
        if input.removesStored {
            EditorHint("The saved certificate is removed when you save.")
        } else if input.opened != nil {
            EditorHint("Saved in the Keychain when you save. The passphrase is not kept.")
        } else if !hasSomething {
            EditorHint("Only if your IT team gave you a certificate file (.p12, .pfx or PEM).")
        } else if model.shownStoredCertificate == .locked {
            lockedHint
        }
        if model.draft.type == .globalprotect && hasSomething {
            EditorHint("Used for the sign-in only. Gateways that ask for it again while the tunnel is set up are not supported.")
        }
    }

    /// The confirmation that shows the code opens the certificate too, as they share one key. Without a saved code there
    /// is nothing to ask for here.
    @ViewBuilder private var lockedHint: some View {
        if let original = model.original, original.otpMode == .totp, model.storedCodeNeedsConfirmation {
            EditorHint("To see its name and expiry date, click Show under One-time code.")
        } else {
            EditorHint("Its name and expiry date are protected like the password.")
        }
    }

    // MARK: opening the file

    private var keyRow: some View {
        EditorRow(Text("Private key")) {
            HStack(alignment: .firstTextBaseline, spacing: Spacing.xs) {
                Group {
                    if let key = input.keyFile {
                        Text(verbatim: key.lastPathComponent).foregroundStyle(Palette.fg).help(Text(verbatim: key.lastPathComponent))
                    } else {
                        Text("Not chosen").foregroundStyle(Palette.fg2)
                    }
                }
                .typography(.body)
                .lineLimit(1)
                .truncationMode(.middle)
                .frame(maxWidth: .infinity, alignment: .leading)
                .accessibilityLabel(Text("Private key"))
                .accessibilityValue(input.keyFile.map { Text(verbatim: $0.lastPathComponent) } ?? Text("Not chosen"))
                Button(input.keyFile == nil ? LocalizedStringKey("Choose…") : LocalizedStringKey("Replace…")) { chooseKey() }
                    .buttonStyle(.secondaryCapsule(.compact))
                    .accessibilityLabel(Text("Choose the private key"))
                    .accessibilityIdentifier("editor.certificate.key")
            }
            if input.needsKeyFile {
                EditorInlineError(message: model.error(.certificate))
                EditorHint("This file has no private key. Choose the key file that came with it.")
            }
        }
    }

    private var passphraseRow: some View {
        EditorRow(Text("Passphrase")) {
            HStack(spacing: Spacing.xs) {
                SecureField("Passphrase", text: $model.certificate.passphrase, prompt: Text("Required"))
                    .focused(focus, equals: .certificate)
                    .editorField(focused: focus.wrappedValue == .certificate)
                    .onChange(of: input.passphrase) { _ in model.certificate.error = nil }
                    .accessibilityIdentifier("editor.certificate.passphrase")
                Button("Unlock") { Task { await model.openCertificate() } }
                    .buttonStyle(.secondaryCapsule(.compact))
                    .disabled(input.passphrase.isEmpty || input.checking)
                    .accessibilityLabel(Text("Unlock the certificate file"))
                    .accessibilityIdentifier("editor.certificate.unlock")
            }
            EditorInlineError(message: model.error(.certificate))
            EditorHint("The passphrase that came with the file.")
        }
        .onAppear { if !model.isPreview { focus.wrappedValue = .certificate } }
    }

    // MARK: files

    private static let certificateTypes = types(["p12", "pfx", "pem", "crt", "cer"])
    private static let keyTypes = types(["pem", "key"])

    private static func types(_ extensions: [String]) -> [UTType] {
        extensions.flatMap { UTType.types(tag: $0, tagClass: .filenameExtension, conformingTo: nil) }
    }

    private func choose() {
        if let url = open(
            String(localized: "Choose Client Certificate"),
            message: String(localized: "Choose the .p12, .pfx or PEM file your IT team gave you."), types: Self.certificateTypes)
        {
            model.chooseCertificate(url)
        }
    }

    private func chooseKey() {
        if let url = open(
            String(localized: "Choose Private Key"),
            message: String(localized: "Choose the PEM file with the private key of this certificate."), types: Self.keyTypes)
        {
            model.chooseCertificateKey(url)
        }
    }

    private func open(_ title: String, message: String, types: [UTType]) -> URL? {
        let panel = NSOpenPanel()
        panel.title = title
        panel.message = message
        panel.allowedContentTypes = types
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        return panel.runModal() == .OK ? panel.url : nil
    }
}

/// "alice" over "Valid until 3 Oct 2027", or the warning that it ends soon or has ended.
struct CertificateSummary: View {
    let details: ClientCertificateDetails
    let now: Date

    var body: some View {
        VStack(alignment: .leading, spacing: 1) {
            Text(verbatim: Self.name(details))
                .typography(.body)
                .foregroundStyle(Palette.fg)
                .lineLimit(1)
                .truncationMode(.middle)
                .help(Text(verbatim: Self.name(details)))
            switch details.validity(at: now) {
            case .valid:
                Text(verbatim: Self.validity(details, now: now)).typography(.hint).foregroundStyle(Palette.fg2)
            case .expiresSoon: warning(Palette.amber)
            case .expired: warning(Palette.red)
            }
        }
    }

    private func warning(_ color: Color) -> some View {
        Label(Self.validity(details, now: now), systemImage: "exclamationmark.triangle")
            .typography(.hint)
            .foregroundStyle(color)
            .fixedSize(horizontal: false, vertical: true)
    }

    static func name(_ details: ClientCertificateDetails) -> String {
        details.subject.isEmpty ? String(localized: "Certificate without a name") : details.subject
    }

    static func validity(_ details: ClientCertificateDetails, now: Date) -> String {
        let date = details.expires.formatted(.dateTime.day().month(.abbreviated).year())
        switch details.validity(at: now) {
        case .valid: return String(localized: "Valid until \(date)")
        case .expiresSoon(let days):
            switch days {
            case 0: return String(localized: "Expires today")
            case 1: return String(localized: "Expires tomorrow")
            default: return String(localized: "Expires in \(days) days, on \(date)")
            }
        case .expired: return String(localized: "Expired on \(date)")
        }
    }

    static func spoken(_ details: ClientCertificateDetails, now: Date) -> String {
        name(details) + ", " + validity(details, now: now)
    }
}
