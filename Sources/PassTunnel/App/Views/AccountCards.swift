import PassTunnelCore
import PassTunnelKit
import SwiftUI

// The detail of an account (`VPNType.code`, docs/APP.md, Accounts): in the code cards' place, a sign-in card with the
// user name and the password, and the current code card, in the same two columns. An account without a code gets a
// card that says so in the code card's place; one without a user name or password shows the code card alone.

/// What an account copied last: the sign-in card says "Copied ✓" on that row for `CodeCard.copiedDuration`.
struct AccountCopy: Equatable {
    enum Field { case username, password }

    var profileID: String
    var field: Field
    var at: Date

    func shows(_ field: Field, for id: String, at now: Date) -> Bool {
        guard profileID == id, self.field == field else { return false }
        let elapsed = now.timeIntervalSince(at)
        return elapsed >= 0 && elapsed < CodeCard.copiedDuration
    }
}

extension Profile {
    /// An account keeps a user name or a password in the Keychain.
    var hasAccountSignIn: Bool { type.isCodeOnly && (!username.isEmpty || passwordMode == .keychain) }

    /// The second line of an account's row: its user name, else "Account".
    var accountSummary: String { username.isEmpty ? VPNType.code.displayName : username }
}

/// The sign-in card beside the code card, or the code card with nothing beside it.
struct AccountCards: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile

    var body: some View {
        CountdownTimeline(now: model.previewNow) { date in
            let codes = CardCodes(model, profile, at: date)
            CardColumns {
                if profile.hasAccountSignIn || !codes.hasSecret {
                    SignInCard(profile: profile, date: date)
                }
                if codes.hasSecret {
                    CurrentCodeCard(profile: profile, codes: codes, date: date)
                } else {
                    NoCodeCard(profile: profile)
                }
            }
        }
    }
}

/// "SIGN-IN": the user name and the password, one row each with its own Copy button, then where the password is kept.
/// The password is never read for this card: eight bullets stand for it, and Copy goes through the vault (Touch ID
/// when the account asks for it). A field the account does not keep says "Not saved" and has no button.
private struct SignInCard: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile
    let date: Date

    var body: some View {
        let p = profile
        Card {
            SectionLabel(String(localized: "Sign-in"))
            Grid(alignment: .leading, horizontalSpacing: Spacing.s, verticalSpacing: Spacing.xs) {
                row(
                    String(localized: "User name"), field: .username, saved: !p.username.isEmpty,
                    action: String(localized: "Copy user name for \(p.name)")
                ) {
                    Text(verbatim: p.username)
                        .foregroundStyle(Palette.fg)
                        .textSelection(.enabled)
                }
                Rectangle()
                    .fill(Palette.line)
                    .frame(height: Elevation.hairline)
                    .gridCellUnsizedAxes(.horizontal)
                    .accessibilityHidden(true)
                row(
                    String(localized: "Password"), field: .password, saved: p.passwordMode == .keychain,
                    action: String(localized: "Copy password for \(p.name)")
                ) {
                    Text(verbatim: String(repeating: "•", count: 8))
                        .tracking(1)
                        .foregroundStyle(Palette.fg)
                        .accessibilityLabel(String(localized: "hidden password"))
                }
            }
            .typography(.body)
            .padding(.top, Spacing.xxs)
            // The footer sits at the bottom when the code card next to it is taller.
            Spacer(minLength: 0)
            if let footer {
                Text(footer)
                    .typography(.hint)
                    .foregroundStyle(Palette.fg2)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.top, Spacing.xxs)
            }
        }
        .accessibilityIdentifier("profile.\(p.id).signIn")
    }

    /// Where the password is, and whether copying it asks first.
    private var footer: String? {
        guard profile.passwordMode == .keychain else { return nil }
        guard profile.requireAuth == .always else { return String(localized: "The password is kept in the Keychain.") }
        return ConfirmationWording.hasTouchID
            ? String(localized: "The password is encrypted. Copying it asks for Touch ID.")
            : String(localized: "The password is encrypted. Copying it asks for your Mac password.")
    }

    /// A label, the value (or "Not saved") and Copy, which says "Copied ✓" for a moment.
    private func row<Value: View>(
        _ label: String, field: AccountCopy.Field, saved: Bool, action: String,
        @ViewBuilder value: () -> Value
    ) -> some View {
        GridRow(alignment: .center) {
            Text(label)
                .foregroundStyle(Palette.fg2)
                .fixedSize()
            Group {
                if saved {
                    value()
                } else {
                    Text(String(localized: "Not saved")).foregroundStyle(Palette.fg3)
                }
            }
            .lineLimit(1)
            .truncationMode(.middle)
            .frame(maxWidth: .infinity, alignment: .leading)
            if saved {
                AccountCopyButton(
                    copied: model.lastAccountCopy?.shows(field, for: profile.id, at: date) == true, label: action,
                    identifier: "profile.\(profile.id).\(field == .username ? "copyUsername" : "copyPassword")"
                ) {
                    switch field {
                    case .username: model.copyUsername(profile)
                    case .password: model.copyPassword(profile)
                    }
                }
            } else {
                // Keeps the row as tall as one with a button.
                Color.clear.frame(width: 0, height: CapsuleButtonStyle.Size.small.height)
            }
        }
    }
}

/// A small secondary capsule, "Copy" or "Copied ✓", as wide as the wider of the two in any language.
private struct AccountCopyButton: View {
    let copied: Bool
    let label: String
    let identifier: String
    let action: () -> Void

    var body: some View {
        let title = String(localized: "Copy")
        let done = String(localized: "Copied ✓")
        Button(action: action) {
            ZStack {
                Group {
                    Text(verbatim: title)
                    Text(verbatim: done)
                }
                .hidden()
                .accessibilityHidden(true)
                Text(verbatim: copied ? done : title)
            }
        }
        .buttonStyle(.smallCapsule)
        .help(label)
        .accessibilityLabel(Text(verbatim: label))
        .accessibilityIdentifier(identifier)
    }
}

/// In the code card's place when the account has no TOTP secret: says so, and Add Code… opens the editor.
private struct NoCodeCard: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile

    var body: some View {
        Card {
            SectionLabel(String(localized: "One-time code"))
            VStack(alignment: .leading, spacing: 2) {
                Text(String(localized: "No one-time code"))
                    .typography(.body)
                    .foregroundStyle(Palette.fg)
                Text(String(localized: "Add the QR code or the secret the service gave you to see its codes here."))
                    .typography(.hint)
                    .foregroundStyle(Palette.fg2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(.top, Spacing.xxs)
            .accessibilityElement(children: .combine)
            Spacer(minLength: Spacing.xs)
            Button(String(localized: "Add code…")) { model.edit(profile) }
                .buttonStyle(.secondaryCapsule(.compact))
                .disabled(model.editRefusal(profile) != nil)
                .accessibilityIdentifier("profile.\(profile.id).addCode")
        }
        .accessibilityIdentifier("profile.\(profile.id).noCode")
    }
}
