import Foundation
import XCTest

@testable import PassTunnelCLI
@testable import PassTunnelCore
@testable import PassTunnelKit

private let macOS154 = OperatingSystemVersion(majorVersion: 15, minorVersion: 4, patchVersion: 0)
private let secret = "JBSWY3DPEHPK3PXP"

/// Code-only profiles (`VPNType.code`): accounts with optional credentials and codes. They are stored with
/// their type's settings, edited with the keys they have, shared, listed, and refused before anything when
/// connecting, while their code is shown and printed like any other profile's.
final class CodeOnlyProfileTests: CoreTestCase {
    // MARK: model

    @MainActor
    func testTheType() throws {
        XCTAssertEqual(VPNType(rawValue: "code"), .code)
        XCTAssertEqual(VPNType.allCases.filter(\.isCodeOnly), [.code])
        XCTAssertEqual(VPNType.connectable, [.openvpn, .forti, .anyconnect, .globalprotect], "a code-only profile never connects")
        XCTAssertFalse(VPNType.code.isConnectable)
        XCTAssertEqual(ShareFile.version(for: .code), 2, "older readers refuse the type instead of misreading it")
        XCTAssertEqual(CLIRunner.typeName(.code), "Account")
    }

    func testLegacyAccountWithoutModeKeys() throws {
        let data = Data(#"{"id":"personal","name":"Personal","type":"code"}"#.utf8)
        let account = try JSONCoding.decode(Profile.self, from: data)
        XCTAssertEqual(account.type, .code)
        XCTAssertEqual(account.passwordMode, .none)
        XCTAssertEqual(account.otpMode, .totp)
    }

    func testANewProfileHasOnlyItsCode() throws {
        let p = try store.create(name: "Personal", type: .code)
        XCTAssertEqual(p.type, .code)
        XCTAssertEqual(p.otpMode, .totp)
        XCTAssertEqual(p.passwordMode, .none)
        XCTAssertEqual(p.needs, [], "nothing to ask")
        XCTAssertTrue(p.usesStoredSecrets, "its TOTP secret")
        XCTAssertEqual(try store.get(p.id), p)
    }

    /// An account keeps credentials while discarding connection settings.
    func testSaveKeepsTheTypesSettings() throws {
        var p = try store.create(name: "Personal", type: .code)
        p.username = "user-1"
        p.passwordMode = .keychain
        p.otpMode = .ask
        p.autoReconnect = true
        p.connectAtLogin = true
        p.sessionLimitMin = 60
        p.healthHost = "10.0.0.5"
        p.requireAuth = .connect
        try store.save(p)
        let stored = try store.get(p.id)
        XCTAssertEqual(stored.username, "user-1")
        XCTAssertEqual(stored.passwordMode, .keychain)
        XCTAssertEqual(stored.otpMode, .totp)
        XCTAssertFalse(stored.autoReconnect)
        XCTAssertFalse(stored.connectAtLogin)
        XCTAssertEqual(stored.sessionLimitMin, 0)
        XCTAssertEqual(stored.healthHost, "")
        XCTAssertEqual(stored.requireAuth, .off)

        let updated = try store.update(p.id) {
            $0.requireAuth = .always; $0.passwordMode = .ask
        }
        XCTAssertEqual(updated.requireAuth, .always)
        XCTAssertEqual(updated.passwordMode, .none, "what update returns is what was saved")
        XCTAssertEqual(try store.get(p.id), updated)
    }

    /// Other types are not touched by it.
    func testOtherTypesKeepTheirSettings() throws {
        var p = try store.create(name: "Lab", type: .forti)
        p.username = "user-1"
        p.requireAuth = .connect
        p.autoReconnect = true
        try store.save(p)
        let stored = try store.get(p.id)
        XCTAssertEqual(stored.username, "user-1")
        XCTAssertEqual(stored.requireAuth, .connect)
        XCTAssertTrue(stored.autoReconnect)
        XCTAssertEqual(stored.passwordMode, .keychain)
    }

    // MARK: fields

    func testOnlyItsKeysCanBeSet() throws {
        var p = try store.create(name: "Personal", type: .code)
        XCTAssertEqual(
            ProfileFields.keys(for: .code),
            [
                "name", "badge", "icon", "badge_style", "pinned", "group", "order", "username", "password_mode", "otp_mode",
                "digits", "period", "algorithm", "require_auth"
            ])
        for key in ["password_mode", "otp_mode"] {
            XCTAssertThrowsError(try ProfileFields.set(&p, key: key, value: "ask"))
            try ProfileFields.set(&p, key: key, value: "none")
        }
        try ProfileFields.set(&p, key: "password_mode", value: "keychain")
        XCTAssertEqual(p.needs, [])
        try ProfileFields.set(&p, key: "digits", value: "8")
        try ProfileFields.set(&p, key: "totp.period", value: "60")
        try ProfileFields.set(&p, key: "algorithm", value: "SHA-256")
        try ProfileFields.set(&p, key: "require_auth", value: "always")
        try ProfileFields.set(&p, key: "require_auth", value: "off")
        XCTAssertEqual(p.totp, TOTPParams(digits: 8, period: 60, algorithm: .sha256))
        for key in [
            "otp_delivery", "otp_template", "session_limit_min", "auto_reconnect",
            "connect_at_login", "health_host", "host", "port", "trusted_cert", "server_cert", "gateway", "set_dns"
        ] {
            XCTAssertThrowsError(try ProfileFields.set(&p, key: key, value: "1"), key) {
                XCTAssertEqual($0 as? PTError, .wrongProfileType(p.id), key)
            }
        }
        XCTAssertThrowsError(try ProfileFields.set(&p, key: "require_auth", value: "connect")) {
            XCTAssertEqual($0 as? PTError, .invalidField("require_auth"), "nothing to confirm before connecting")
        }
    }

    // MARK: share files

    func testItIsSharedAndImportedWithoutItsSecret() throws {
        var p = try store.create(name: "Personal", type: .code)
        p.username = "private-user"
        p.passwordMode = .keychain
        try Secrets.set(p.id, .password, "private-value")
        p.totp = TOTPParams(digits: 8, period: 30, algorithm: .sha1)
        try store.save(p)
        try Secrets.set(p.id, .totp, secret)
        let file = home.appendingPathComponent("personal.passtunnel")
        try store.exportShare(p.id, to: file)
        let text = String(decoding: try Data(contentsOf: file), as: UTF8.self)
        XCTAssertFalse(text.contains("private-user"))
        XCTAssertFalse(text.contains("private-value"))
        XCTAssertFalse(text.contains(secret), "never the secret")
        XCTAssertEqual(try ShareFile.read(from: file).passtunnelProfile, 2)

        let imported = try store.importShare(file, name: nil)
        XCTAssertNotEqual(imported.id, p.id)
        XCTAssertEqual(imported.type, .code)
        XCTAssertEqual(imported.totp.digits, 8)
        XCTAssertEqual(imported.otpMode, .totp)
        XCTAssertEqual(imported.username, "")
        XCTAssertEqual(imported.passwordMode, .keychain)
        XCTAssertFalse(Secrets.has(imported.id, .password))
        XCTAssertFalse(Secrets.has(imported.id, .totp))
    }

    // MARK: connecting

    func testItIsRefusedAsCodeOnly() throws {
        let p = try store.create(name: "Personal", type: .code)
        for macOS: OperatingSystemVersion? in [macOS154, nil] {
            XCTAssertNil(ConnectionManager.connectRefusal(.code, macOS: macOS), "its code is shown as any other profile's")
            XCTAssertThrowsError(try ConnectionManager.checkConnectable(p, macOS: macOS)) {
                XCTAssertEqual($0 as? PTError, .codeOnlyProfile(p.id))
            }
        }
        let error = PTError.codeOnlyProfile(p.id)
        XCTAssertEqual(AutomationErrorCode.of(error), .invalidArgument)
        XCTAssertEqual(error.localizedDescription, "Profile “\(p.id)” has no VPN to connect.")
        XCTAssertNil(error.unavailableNote, "not a type this system lacks")
    }

    func testDestinationAndClaimsAreEmpty() throws {
        let p = try store.create(name: "Personal", type: .code)
        XCTAssertEqual(ProfileDestination.of(p, store: store).host, "")
        XCTAssertTrue(ProfileNetwork.claims(for: p, store: store, live: true, tunnelRoutes: { _ in [] }).isEmpty)
        XCTAssertNil(ProfileNetwork.observedOptions(p, store: store, tunnelRoutes: { _ in [] }))
    }

    // MARK: status

    func testItShowsAsCodeOnly() throws {
        let p = try store.create(name: "Personal", type: .code)
        let status = DisplayStatus(DisplayStatus.Facts(p, state: .disconnected, lastError: "old", droppedUnseen: true))
        XCTAssertEqual(status, .codeOnly)
        XCTAssertFalse(status.allowsAction, "no Connect")
        XCTAssertEqual(status.summary(at: Date()), "Account")
        XCTAssertEqual(status.line(at: Date()), "Account")
        // Other profiles are as before.
        let forti = try store.create(name: "Lab", type: .forti)
        XCTAssertEqual(DisplayStatus(DisplayStatus.Facts(forti, state: .disconnected)), .off)
    }
}

extension ConnectionManagerTests {
    /// Nothing is asked, read, run or sent for a code-only profile: it has no VPN.
    func testCodeOnlyIsRefusedBeforeAnything() async throws {
        var p = try store.create(name: "Personal", type: .code)
        p.requireAuth = .always
        try store.save(p)
        p = try store.get(p.id)
        try Secrets.set(p.id, .totp, totpSecret)
        let m = makeManager()
        let requestsBefore = helper.requests.count
        let attempts: [() async throws -> Void] = [
            { try await m.connect(p.id) },
            { try await m.connect(p.id, followOnly: true) },
            { try await m.connect(p.id, interactive: false) },
            { _ = try await m.checkCanStart(p.id) },
            { try await m.toggle(p.id) }
        ]
        for (n, attempt) in attempts.enumerated() {
            do {
                try await attempt()
                XCTFail("attempt \(n) went ahead")
            } catch {
                XCTAssertEqual(error as? PTError, .codeOnlyProfile(p.id), "attempt \(n)")
            }
        }
        XCTAssertEqual(authenticator.calls, 0, "no Touch ID")
        XCTAssertFalse(m.vault.isUnlocked(p.id, .totp))
        XCTAssertEqual(helper.requests.count, requestsBefore, "the helper was not asked anything")
        XCTAssertEqual(m.state(p.id), .disconnected)
    }
}

extension AnyConnectCLITests {
    /// `add --type code`, `code`, `list`, `show` and `connect` of a code-only profile.
    func testCodeOnlyInTheCommand() async throws {
        XCTAssertEqual(try CLICommand.parse(["add", "Personal", "--type", "code"]), .add(name: "Personal", type: .code))
        XCTAssertThrowsError(try CLICommand.parse(["add", "Personal", "--type", "code", "--server", "https://vpn.example.com"])) {
            XCTAssertEqual(($0 as? CLIUsageError)?.command, "add")
        }
        XCTAssertThrowsError(try CLICommand.parse(["add", "Personal", "--type", "authenticator"])) {
            XCTAssertTrue(($0 as? CLIUsageError)?.message.contains("globalprotect or code") == true)
        }

        let added = try await run(.add(name: "Personal", type: .code), macOS: macOS154)
        XCTAssertEqual(added.code, 0, added.err)
        XCTAssertTrue(added.err.contains("passtunnel secret personal totp"), added.err)
        let p = try store.get("personal")
        XCTAssertEqual(p.type, .code)
        try Secrets.set(p.id, .totp, secret)

        let code = try await run(.code(id: p.id, copy: false, json: true), macOS: macOS154)
        XCTAssertEqual(code.code, 0, code.err)
        let printed = try XCTUnwrap(code.json?["code"] as? String)
        XCTAssertEqual(printed.count, 6)
        XCTAssertTrue(printed.allSatisfy(\.isNumber))

        let list = try await run(.list(json: true, quiet: false), macOS: macOS154)
        let entry = try XCTUnwrap(list.jsonArray?.first { $0["id"] as? String == p.id })
        XCTAssertEqual(entry["type"] as? String, "code")
        XCTAssertNil(entry["connect_refusal"], "its code works: nothing to refuse")

        let show = try await run(.show(id: p.id, json: false), macOS: macOS154)
        XCTAssertEqual(show.code, 0, show.err)
        XCTAssertTrue(show.out.contains("password_mode"), show.out)
        XCTAssertTrue(show.out.contains("totp_secret"), show.out)

        let connect = try await run(.connect(id: p.id), macOS: macOS154)
        XCTAssertEqual(connect.code, AutomationExit.usage)
        XCTAssertTrue(connect.err.contains("has no VPN"), connect.err)
    }
}

extension AnyConnectCLITests {
    func testCopyFieldErrors() async throws {
        XCTAssertThrowsError(try CLICommand.parse(["copy", "personal", "bogus"])) {
            XCTAssertEqual(($0 as? CLIUsageError)?.command, "copy")
        }
        let account = try store.create(name: "Personal", type: .code)
        let client = runner(macOS: macOS154)
        client.copyToClipboard = { _ in XCTFail("Unexpected clipboard write") }
        let empty = await client.run(.copy(id: account.id, field: .username))
        XCTAssertEqual(empty, AutomationExit.usage)
        let missing = try await run(.code(id: account.id, copy: false, json: true), macOS: macOS154)
        let error = try XCTUnwrap(missing.json?["error"] as? [String: Any])
        XCTAssertEqual(error["code"] as? String, "credentials_missing")
        XCTAssertEqual(error["message"] as? String, PTError.missingTOTPSecret(account.id).localizedDescription)
        let missingCopy = await client.run(.copy(id: account.id, field: .code))
        XCTAssertEqual(missingCopy, AutomationErrorCode.credentialsMissing.exitCode)
    }

    func testVPNCanCopyOnlyCode() async throws {
        let client = runner(macOS: macOS154)
        for type in VPNType.connectable {
            var p = try store.create(name: type.rawValue, type: type)
            p.username = "user-1"
            p.otpMode = .totp
            try store.save(p)
            try Secrets.set(p.id, .password, "sample-value")
            try Secrets.set(p.id, .totp, secret)
            client.copyToClipboard = { _ in XCTFail("Unexpected clipboard write") }
            for field in [CLICommand.CopyField.username, .password] {
                let status = await client.run(.copy(id: p.id, field: field))
                XCTAssertEqual(status, AutomationExit.usage)
            }
            var copied = ""
            client.copyToClipboard = { copied = $0 }
            let status = await client.run(.copy(id: p.id, field: .code))
            XCTAssertEqual(status, 0)
            XCTAssertEqual(copied.count, 6)
        }
    }

    func testClearingAccountPasswordDeletesOnlyPassword() async throws {
        var p = try store.create(name: "Personal", type: .code)
        p.passwordMode = .keychain
        try store.save(p)
        try Secrets.set(p.id, .totp, secret)
        // Repeat with a leftover item after the mode has already been cleared.
        for _ in 0..<2 {
            try Secrets.set(p.id, .password, "sample-value")
            let result = try await run(try CLICommand.parse(["set", p.id, "password_mode=none"]), macOS: macOS154)
            XCTAssertEqual(result.code, 0, result.err)
            XCTAssertEqual(try store.get(p.id).passwordMode, .none)
            XCTAssertFalse(try Secrets.exists(p.id, .password))
            XCTAssertEqual(Secrets.get(p.id, .totp), secret)
        }
    }

    func testAccountCopiesWithAndWithoutCode() async throws {
        var p = try store.create(name: "Personal", type: .code)
        let client = runner(macOS: macOS154)
        var clipboard = ""
        client.copyToClipboard = { clipboard = $0 }
        let settings = try CLICommand.parse(["set", p.id, "username=user-1", "password_mode=keychain", "otp_mode=none"])
        let result = try await run(settings, macOS: macOS154)
        XCTAssertEqual(result.code, 0, result.err)
        p = try store.get(p.id)
        XCTAssertEqual(p.otpMode, .none)
        XCTAssertEqual(p.passwordMode, .keychain)
        p.requireAuth = .always
        try store.save(p)
        try client.manager.vault.store(p, .password, "sample-value")
        XCTAssertTrue(Secrets.isProtected(p.id, .password))
        let missing = try await run(.code(id: p.id, copy: false, json: false), macOS: macOS154)
        XCTAssertTrue(missing.err.contains("has no one-time code"), missing.err)
        for (field, expected) in [("username", "user-1"), ("password", "sample-value")] {
            let status = await client.run(try CLICommand.parse(["copy", p.id, field]))
            XCTAssertEqual(status, 0)
            XCTAssertEqual(clipboard, expected)
        }
        p.otpMode = .totp
        try store.save(p)
        try client.manager.vault.store(p, .totp, secret)
        let copied = await client.run(.copy(id: p.id, field: .code))
        XCTAssertEqual(copied, 0)
        XCTAssertEqual(clipboard.count, 6)
    }

    func testOlderSaveLeavesPasswordInactive() async throws {
        var p = try store.create(name: "Personal", type: .code)
        let vault = runner(macOS: macOS154).manager.vault
        p.requireAuth = .always
        p.passwordMode = .keychain
        try vault.store(p, [.password: "unused", .totp: secret])
        p.passwordMode = .none
        try store.save(p)
        let value = try await vault.secret(p, .totp, for: .code)
        XCTAssertEqual(value, secret)
        XCTAssertFalse(vault.isUnlocked(p.id, .password))
        let password = try await vault.secret(p, .password, for: .password)
        XCTAssertNil(password)
        let show = try await run(.show(id: p.id, json: true), macOS: macOS154)
        XCTAssertEqual(show.json?["password_saved"] as? Bool, false)
        XCTAssertEqual(show.json?["password_encrypted"] as? Bool, false)
        let copy = try await run(.copy(id: p.id, field: .password), macOS: macOS154)
        XCTAssertNotEqual(copy.code, 0)
        let reactivate = try await run(try CLICommand.parse(["set", p.id, "password_mode=keychain"]), macOS: macOS154)
        XCTAssertNotEqual(reactivate.code, 0)

        let input = Pipe()
        let saved = dup(STDIN_FILENO)
        defer {
            dup2(saved, STDIN_FILENO)
            close(saved)
        }
        input.fileHandleForWriting.write(Data("replacement".utf8))
        try input.fileHandleForWriting.close()
        guard dup2(input.fileHandleForReading.fileDescriptor, STDIN_FILENO) >= 0 else { return XCTFail("stdin") }
        let replaced = try await run(.secret(id: p.id, kind: .password, json: true), macOS: macOS154)
        XCTAssertEqual(replaced.code, 0, replaced.err)
        XCTAssertFalse(replaced.out.contains("replacement"))
        XCTAssertEqual(try store.get(p.id).passwordMode, .keychain)
        XCTAssertTrue(Secrets.isProtected(p.id, .password))
        let updated = try await runner(macOS: macOS154).manager.vault.secret(store.get(p.id), .password, for: .password)
        XCTAssertEqual(updated, "replacement")
    }
}
