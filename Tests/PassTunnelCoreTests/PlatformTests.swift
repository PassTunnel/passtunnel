import Foundation
import PassTunnelShared
import XCTest

@testable import PassTunnelCLI
@testable import PassTunnelCore
@testable import PassTunnelKit

#if canImport(AppKit)
import AppKit
#endif

// The seams between the Mac and Linux (docs/LINUX.md): each platform's values and stand-ins, and the
// parts of the other platform's that build everywhere.

// MARK: - JSON values (MCP input)

final class JSONValueTests: XCTestCase {
    func parse(_ text: String) throws -> JSONValue { try JSONValue(parsing: Data(text.utf8)) }

    func testBooleansAreNeverNumbers() throws {
        XCTAssertEqual(try parse("true"), .bool(true))
        XCTAssertEqual(try parse("false"), .bool(false))
        XCTAssertEqual(try parse("1"), .integer(1))
        XCTAssertEqual(try parse("0"), .integer(0))
        XCTAssertEqual(try parse(#"[true, 1, false, 0]"#), .array([.bool(true), .integer(1), .bool(false), .integer(0)]))
    }

    func testNumbers() throws {
        XCTAssertEqual(try parse("5.0"), .integer(5))
        XCTAssertEqual(try parse("-0"), .integer(0))
        XCTAssertEqual(try parse("1e3"), .integer(1000))
        XCTAssertEqual(try parse("9223372036854775807"), .integer(.max))
        XCTAssertEqual(try parse("-9223372036854775808"), .integer(.min))
        XCTAssertEqual(try parse("2.5"), .number(2.5))
        XCTAssertEqual(try parse("9223372036854775808"), .number(9_223_372_036_854_775_808))
        XCTAssertEqual(try parse("1e300"), .number(1e300))
    }

    func testStringsNullsAndContainers() throws {
        XCTAssertEqual(try parse(#""true""#), .string("true"))
        XCTAssertEqual(try parse(#""1""#), .string("1"))
        XCTAssertEqual(try parse("null"), .null)
        XCTAssertEqual(
            try parse(#"{"a":{"b":[null,"x"]},"c":{}}"#),
            .object(["a": .object(["b": .array([.null, .string("x")])]), "c": .object([:])]))
        XCTAssertEqual(try parse(#"{"a":1}"#).objectValue?["a"], .integer(1))
        XCTAssertNil(try parse("[]").objectValue)
        XCTAssertEqual(try parse(#""ç\n""#).stringValue, "ç\n")
    }

    func testInvalidJSONThrows() {
        for text in [
            "", "{", "{not json", "tru", "'a'", "{\"a\" 1}", "NaN", "\u{FF}", "1e999",
            String(repeating: "[", count: 600) + String(repeating: "]", count: 600)
        ] {
            XCTAssertThrowsError(try parse(text), text.debugDescription)
        }
    }

    /// Nested values are decoded once (containers are tried first), so deep nesting stays cheap.
    func testDeepNesting() throws {
        let objects = String(repeating: #"{"a":"#, count: 500) + "true" + String(repeating: "}", count: 500)
        var value = try parse(objects)
        for _ in 0..<500 { value = try XCTUnwrap(value.objectValue?["a"]) }
        XCTAssertEqual(value, .bool(true))
        let arrays = String(repeating: "[", count: 300) + "2.5" + String(repeating: "]", count: 300)
        XCTAssertNotNil(try parse(arrays))
    }

    /// Whatever the decoder does with a key given twice, it does not crash.
    func testDuplicateKeysDoNotCrash() throws {
        let value = try? parse(#"{"id":1,"id":"x","method":"ping"}"#)
        if let value { XCTAssertEqual(value.objectValue?["method"], .string("ping")) }
    }

    func testSerializableRoundTrip() throws {
        let value = try parse(#"{"a":[true,false,null,1,2.5,"s"],"b":{"c":9007199254740993}}"#)
        let data = try JSONSerialization.data(withJSONObject: value.serializable, options: [.sortedKeys])
        XCTAssertEqual(try JSONValue(parsing: data), value)
    }

    func testRequestIDs() {
        for id: JSONValue in [.string("a"), .integer(1), .integer(-5), .number(1e19)] {
            XCTAssertTrue(MCPServer.isValidID(id), "\(id)")
        }
        for id: JSONValue in [
            .null, .bool(true), .bool(false), .number(1.5), .number(.infinity), .number(.nan),
            .array([]), .object([:])
        ] {
            XCTAssertFalse(MCPServer.isValidID(id), "\(id)")
        }
        XCTAssertEqual(MCPServer.key(.integer(7)), "n:7")
        XCTAssertEqual(MCPServer.key(.string("7")), "s:7")
        XCTAssertNotEqual(MCPServer.key(.integer(7)), MCPServer.key(.string("7")))
    }
}

// MARK: - Secret stores

final class SecretStoreTests: CoreTestCase {
    override func tearDownWithError() throws {
        unsetenv("PASSTUNNEL_SECRET_STORE")
        useTestSecrets(service: service)
        try super.tearDownWithError()
    }

    func testMemoryStore() throws {
        let store = MemorySecretStore(service: service)
        XCTAssertNil(store.read("acme/password"))
        store.write("acme/password", Data("first".utf8))
        store.write("acme/password", Data("second".utf8))
        XCTAssertEqual(store.read("acme/password"), Data("second".utf8))
        XCTAssertNil(MemorySecretStore(service: service + "-other").read("acme/password"), "per service")
        store.remove("acme/password")
        store.remove("acme/password")
        XCTAssertNil(store.read("acme/password"))
        store.write("a/totp", Data("x".utf8))
        store.removeAll()
        XCTAssertNil(store.read("a/totp"))
    }

    func testSecretsUseTheMemoryStoreWhenAsked() throws {
        setenv("PASSTUNNEL_SECRET_STORE", "memory", 1)
        XCTAssertTrue(Secrets.store is MemorySecretStore)
        try Secrets.set("acme", .password, "pw")
        XCTAssertEqual(Secrets.get("acme", .password), "pw")
        XCTAssertTrue(try Secrets.exists("acme", .password))
        XCTAssertEqual(MemorySecretStore(service: service).read("acme/password"), Data("pw".utf8))
        Secrets.deleteAllInOverriddenService()
        XCTAssertFalse(Secrets.has("acme", .password))
    }

    /// The in-memory store exists in debug builds only: every mention of `MemorySecretStore` in the
    /// sources is inside `#if DEBUG`. A release build has nothing that `PASSTUNNEL_SECRET_STORE=memory`
    /// could select, so `passtunnel secret` can never report a secret saved that is gone at exit.
    func testTheMemoryStoreIsInDebugBuildsOnly() throws {
        let sources = LocalizationTests.root.appendingPathComponent("Sources")
        let files =
            FileManager.default.enumerator(at: sources, includingPropertiesForKeys: nil)?
            .compactMap { $0 as? URL }.filter { $0.pathExtension == "swift" } ?? []
        var mentions = 0
        var outside: [String] = []
        for file in files {
            var conditions: [String] = []
            let lines = try String(contentsOf: file, encoding: .utf8).split(separator: "\n", omittingEmptySubsequences: false)
            for (number, line) in lines.enumerated() {
                let text = line.trimmingCharacters(in: .whitespaces)
                if text.hasPrefix("#if ") {
                    conditions.append(String(text.dropFirst(4)))
                } else if text.hasPrefix("#elseif ") || text == "#else" {
                    if !conditions.isEmpty { conditions[conditions.count - 1] = "else" }
                } else if text.hasPrefix("#endif") {
                    _ = conditions.popLast()
                } else if !text.hasPrefix("//"), text.contains("MemorySecretStore") {
                    mentions += 1
                    if !conditions.contains(where: { $0 == "DEBUG" || $0.hasPrefix("DEBUG &&") }) {
                        outside.append("\(file.lastPathComponent):\(number + 1)")
                    }
                }
            }
        }
        XCTAssertGreaterThan(mentions, 1, "the source scan found the store")
        XCTAssertEqual(outside, [], "MemorySecretStore outside #if DEBUG")
    }

    @MainActor func testStoreFailuresAreKeychainErrors() throws {
        let error = SecretStoreUnavailable("The keyring did not answer.")
        XCTAssertEqual(error.errorDescription, "The keyring did not answer.")
        XCTAssertEqual(AutomationErrorCode.of(error), .keychainError)
        XCTAssertFalse(ConnectionManager.isRetryable(error))
    }

    #if os(Linux)
    /// Without `PASSTUNNEL_SECRET_STORE=memory` Linux uses its real stores. The file store with no
    /// passphrase to be had (no terminal, no `PASSTUNNEL_PASSPHRASE_FILE`): profiles can still be made
    /// and deleted (there is no file to clean up), saving fails with a clear error, and `diagnose` says
    /// so once per profile and names the store.
    @MainActor func testLinuxFileStoreWithoutAPassphrase() async throws {
        setenv("PASSTUNNEL_SECRET_STORE", "file", 1)
        unsetenv("PASSTUNNEL_PASSPHRASE_FILE")
        XCTAssertTrue(Secrets.store is ChosenSecretStore)
        var p = try store.create(name: "Acme", type: .openvpn)
        p.passwordMode = .keychain
        p.otpMode = .totp
        try store.save(p)
        XCTAssertFalse(Secrets.has(p.id, .password), "no file yet: nothing saved, nothing asked")
        XCTAssertThrowsError(try Secrets.set(p.id, .password, "pw")) {
            XCTAssertEqual($0 as? SecretStoreUnavailable, .noPassphraseForNewFile)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: home.appendingPathComponent("secrets.enc").path))
        XCTAssertNil(Preferences.load().secretStoreUsed, "nothing was saved, nothing recorded")

        let noDaemon = UnixSocketHelperClient(socketPath: "/nonexistent/passtunnel/daemon.sock", expectedBuild: nil)
        let manager = ConnectionManager(store: store, helper: noDaemon, routes: { [] }).withoutTheMachinesRoutes()
        // No installed daemon is asked and no table of this computer read: a fixed helper and network.
        let automation = AutomationService(
            store: store, manager: manager, helperInspector: FixedHelperInspector(),
            network: { NetworkStatus(online: true, interface: .ethernet) }, tools: { _ in nil })
        let report = await automation.diagnose()
        XCTAssertEqual(report.network?.online, true)
        XCTAssertEqual(report.secretStore?.name, "file")
        XCTAssertEqual(report.secretStore?.available, false)
        XCTAssertEqual(report.secretStore?.chosenBy, "environment")
        XCTAssertEqual(report.secretStore?.error, SecretStoreUnavailable.noPassphraseForNewFile.message)
        XCTAssertEqual(
            report.profiles[0].problems.filter { $0.code == AutomationErrorCode.credentialsMissing.rawValue }.count, 2,
            "no file yet: both secrets are simply missing")
        try store.delete(p.id)
    }

    /// The file store end to end through `Secrets`, with the passphrase in a file and the real scrypt
    /// (the standard parameters): saved, read back, recorded as the store in use.
    func testLinuxFileStoreThroughSecrets() throws {
        let passphrase = home.appendingPathComponent("passphrase")
        try Data("correct horse battery staple\n".utf8).write(to: passphrase)
        chmod(passphrase.path, 0o600)
        setenv("PASSTUNNEL_SECRET_STORE", "file", 1)
        setenv("PASSTUNNEL_PASSPHRASE_FILE", passphrase.path, 1)
        defer { unsetenv("PASSTUNNEL_PASSPHRASE_FILE") }
        try Secrets.set("acme", .password, "pw with trailing space ")
        XCTAssertEqual(Secrets.get("acme", .password), "pw with trailing space ")
        XCTAssertEqual(Preferences.load().secretStoreUsed, .file)
        let file = try Data(contentsOf: home.appendingPathComponent("secrets.enc"))
        XCTAssertEqual(Array(file.prefix(9)), Array("PTSF".utf8) + [1, 1, 17, 8, 1], "standard scrypt parameters")
        FileSecretStore.keys.forget()
        XCTAssertEqual(Secrets.get("acme", .password), "pw with trailing space ", "a new process derives the key again")
        Secrets.deleteAllInOverriddenService()
        XCTAssertFalse(FileManager.default.fileExists(atPath: home.appendingPathComponent("secrets.enc").path))
    }
    #endif
}

// MARK: - Combine stand-in

#if !canImport(Combine)
@MainActor
final class CombineStandInTests: XCTestCase {
    final class Model: ObservableObject {
        @Published private(set) var states: [String: Int] = [:]
        @Published var name: String?
        let events = PassthroughSubject<String, Never>()
        var seenWhileSetting: [String: Int]?

        func set(_ id: String, _ value: Int) { states[id] = value }
    }

    func testPublishedSendsTheCurrentValueThenEachNewOneBeforeItIsStored() {
        let m = Model()
        m.set("a", 1)
        var seen: [Int] = []
        var bag: Set<AnyCancellable> = []
        m.$states.compactMap { $0["a"] }.sink { value in
            seen.append(value)
            m.seenWhileSetting = m.states
        }.store(in: &bag)
        XCTAssertEqual(seen, [1], "the current value at once")
        m.set("a", 2)
        XCTAssertEqual(seen, [1, 2])
        XCTAssertEqual(m.seenWhileSetting?["a"], 1, "sent before the value is stored, like Combine")
        XCTAssertEqual(m.states["a"], 2)
        m.set("b", 3)
        XCTAssertEqual(seen, [1, 2, 2], "every change, like Combine (no removeDuplicates)")
        bag.removeAll()
        m.set("a", 4)
        XCTAssertEqual(seen, [1, 2, 2], "released: no more values")
    }

    func testCompactMapDropsNil() {
        let m = Model()
        var names: [String] = []
        let subscription = m.$name.compactMap { $0 }.sink { names.append($0) }
        m.name = "x"
        m.name = nil
        m.name = "y"
        XCTAssertEqual(names, ["x", "y"])
        subscription.cancel()
        m.name = "z"
        XCTAssertEqual(names, ["x", "y"])
    }

    func testSubjectAndCancelling() {
        let m = Model()
        var log: [String] = []
        var first: AnyCancellable?
        first = m.events.sink { value in
            log.append("1" + value)
            first?.cancel()
        }
        let second = m.events.sink { log.append("2" + $0) }
        m.events.send("a")
        m.events.send("b")
        XCTAssertEqual(log, ["1a", "2a", "2b"], "a subscriber may cancel while it is called")
        second.cancel()
        second.cancel()
        m.events.send("c")
        XCTAssertEqual(log, ["1a", "2a", "2b"])
        var bag: Set<AnyCancellable> = []
        m.events.sink { log.append("3" + $0) }.store(in: &bag)
        m.events.sink { log.append("4" + $0) }.store(in: &bag)
        XCTAssertEqual(bag.count, 2)
        m.events.send("d")
        XCTAssertEqual(log.suffix(2), ["3d", "4d"])
    }
}
#endif

// MARK: - Platform values and placeholders

final class PlatformValueTests: XCTestCase {
    func testPaths() {
        #if os(Linux)
        XCTAssertEqual(PT.profilesSubpath, ".local/share/passtunnel/profiles")
        XCTAssertEqual(PT.helperRunRoot, "/run/passtunnel")
        XCTAssertEqual(HelperCore.maxSocketPathBytes, 107)
        XCTAssertEqual(AppPaths.linuxSubpath + "/profiles", PT.profilesSubpath)
        #else
        XCTAssertEqual(PT.profilesSubpath, "Library/Application Support/PassTunnel/profiles")
        XCTAssertEqual(PT.helperRunRoot, "/var/run/passtunnel")
        XCTAssertEqual(HelperCore.maxSocketPathBytes, 103)
        #endif
        XCTAssertEqual(MemoryLayout.size(ofValue: sockaddr_un().sun_path), HelperCore.maxSocketPathBytes + 1)
        XCTAssertEqual(PT.mgmtSocketPath(uid: 501, profileID: "acme"), PT.helperRunRoot + "/501/acme/mgmt.sock")
    }

    func testDefaultSupportDirectory() {
        let saved = getenv("PASSTUNNEL_HOME").map { String(cString: $0) }
        defer { if let saved { setenv("PASSTUNNEL_HOME", saved, 1) } }
        unsetenv("PASSTUNNEL_HOME")
        let home = URL(fileURLWithPath: NSHomeDirectory())
        #if os(Linux)
        XCTAssertEqual(AppPaths.default.root.path, home.appendingPathComponent(".local/share/passtunnel").standardizedFileURL.path)
        #else
        XCTAssertTrue(AppPaths.default.root.path.hasSuffix("/Library/Application Support/PassTunnel"), AppPaths.default.root.path)
        #endif
        XCTAssertEqual(AppPaths.default.profilesDir.path, AppPaths.default.root.appendingPathComponent("profiles").path)
    }

    func testDevelopmentBuildVersion() {
        XCTAssertEqual(BuildVersion.development, "0.0.0-dev")
        XCTAssertEqual(BuildVersion.version, BuildVersion.development, "tests are not release builds")
        XCTAssertNil(BuildVersion.build)
        #if os(Linux)
        XCTAssertEqual(AppInfo.current.version, "0.0.0-dev")
        XCTAssertNil(AppInfo.current.build)
        XCTAssertFalse(AppInfo.current.inApplications)
        #endif
    }

    #if os(Linux)
    /// Without the daemon's socket, the daemon is not installed (the tests never look at /run).
    func testDaemonNotInstalled() async {
        let missing = "/nonexistent/passtunnel/daemon.sock"
        let client = UnixSocketHelperClient(socketPath: missing, timeout: 1, expectedBuild: nil)
        XCTAssertFalse(client.isInstalled)
        do {
            _ = try await client.perform(.status, timeout: 1)
            XCTFail("expected an error")
        } catch {
            XCTAssertEqual(error as? HelperClientError, .notInstalled)
            XCTAssertEqual(AutomationErrorCode.of(error), .helperNotInstalled)
        }
        do {
            try await client.ensureCompatible()
            XCTFail("expected an error")
        } catch {
            XCTAssertEqual(error as? HelperClientError, .notInstalled)
        }
        let defaultClient = ConnectionManager.defaultHelper as? UnixSocketHelperClient
        XCTAssertEqual(defaultClient?.socketPath, "/run/passtunnel/daemon.sock")
        let report = await SystemHelperInspector(socketPath: missing).report()
        XCTAssertEqual(report.state, "not_installed")
        XCTAssertFalse(report.responding)
        XCTAssertTrue(VaultExpiry.systemSources.isEmpty, "nothing is decrypted on Linux yet")
    }
    #endif

    func testUnavailableAuthenticator() async {
        let auth = UnavailableAuthenticator()
        XCTAssertFalse(auth.isAvailable)
        XCTAssertThrowsError(try auth.createKey()) { XCTAssertEqual($0 as? PTError, .protectionUnavailable) }
        do {
            _ = try await auth.unlock(keyData: Data(), reason: "test")
            XCTFail("expected an error")
        } catch {
            XCTAssertEqual(error as? PTError, .protectionUnavailable, "never ProtectionKeyUnusable: the key is not the problem")
            XCTAssertEqual(AutomationErrorCode.of(error), .authUnavailable)
        }
        #if os(Linux)
        XCTAssertFalse(PlatformAuthenticator().isAvailable)
        #endif
    }

    /// Linux cannot ask for a confirmation: a secret the setting protects is refused, never used
    /// without it. On the Mac nothing changes here.
    @MainActor func testProtectedProfilesWithoutAConfirmation() throws {
        let vault = SecretVault(
            authenticator: UnavailableAuthenticator(), reuseWindow: { 60 },
            destination: { _ in ProfileDestination(fingerprint: "f", host: "") })
        var p = Profile(id: "acme", name: "Acme", type: .openvpn)
        p.passwordMode = .keychain
        p.otpMode = .totp
        p.requireAuth = .connect
        XCTAssertNoThrow(try vault.refuseUnconfirmable(p, [.totp]), "connect protects the password only")
        #if os(Linux)
        XCTAssertThrowsError(try vault.refuseUnconfirmable(p, [.password, .totp])) {
            XCTAssertEqual($0 as? PTError, .protectionUnavailable)
        }
        #else
        XCTAssertNoThrow(try vault.refuseUnconfirmable(p, [.password, .totp]))
        #endif
        p.requireAuth = .off
        XCTAssertNoThrow(try vault.refuseUnconfirmable(p, [.password, .totp]))
    }
}

// MARK: - The CLI on Linux

final class CLIPlatformTests: XCTestCase {
    func testEnglishDurations() {
        XCTAssertEqual(CLIDurations.english(0), "0s")
        XCTAssertEqual(CLIDurations.english(59.9), "59s")
        XCTAssertEqual(CLIDurations.english(60), "1m")
        XCTAssertEqual(CLIDurations.english(3600), "1h")
        XCTAssertEqual(CLIDurations.english(4320), "1h 12m")
        XCTAssertEqual(CLIDurations.english(86_400), "1d")
        XCTAssertEqual(CLIDurations.english(2 * 86_400 + 3 * 3600 + 59), "2d 3h")
    }

    func testClipboardTool() {
        let tools: Set = ["/usr/bin/wl-copy", "/usr/bin/xclip"]
        let exists: (String) -> Bool = { tools.contains($0) }
        let path = "relative:/usr/local/bin:/usr/bin"
        XCTAssertEqual(
            CLIClipboard.tool(
                environment: ["PATH": path, "WAYLAND_DISPLAY": "wayland-0", "DISPLAY": ":0"],
                isExecutable: exists),
            CLIClipboard.Tool(path: "/usr/bin/wl-copy", arguments: ["--foreground"]))
        XCTAssertEqual(
            CLIClipboard.tool(environment: ["PATH": path, "DISPLAY": ":0"], isExecutable: exists),
            CLIClipboard.Tool(path: "/usr/bin/xclip", arguments: ["-quiet", "-selection", "clipboard"]))
        XCTAssertNil(CLIClipboard.tool(environment: ["PATH": path], isExecutable: exists), "no display")
        XCTAssertNil(
            CLIClipboard.tool(environment: ["PATH": "relative", "DISPLAY": ":0"], isExecutable: { _ in true }),
            "only absolute PATH entries")
        XCTAssertNil(CLIClipboard.tool(environment: ["DISPLAY": ":0", "WAYLAND_DISPLAY": "w"], isExecutable: exists))
    }

    /// `__clear-clipboard SECONDS [COUNT]`: only the offered times, plain digits, nothing more.
    func testClearOrderArguments() {
        typealias Order = CLIClipboard.ClearOrder
        let arg = PassTunnelCLI.clearClipboardArgument
        XCTAssertEqual(Order(seconds: 60, changeCount: 42).arguments, [arg, "60", "42"])
        XCTAssertEqual(Order(seconds: 120).arguments, [arg, "120"])
        for order in [Order(seconds: 30), Order(seconds: 60, changeCount: 0), Order(seconds: 120, changeCount: 9_000_000)] {
            XCTAssertEqual(Order(arguments: order.arguments), order)
        }
        let bad: [[String]] = [
            [], [arg], [arg, ""], [arg, "45"], [arg, "0"], [arg, "3600"], [arg, "-60"], [arg, "+60"], [arg, " 60"],
            [arg, "60s"], [arg, "６０"], [arg, "0x3c"], [arg, "60", ""], [arg, "60", "-1"], [arg, "60", "1", "2"],
            [arg, "60", "99999999999999999999"], [arg, "60;rm -rf ~"], ["code", "60"], ["60", arg]
        ]
        for arguments in bad {
            XCTAssertNil(Order(arguments: arguments), "\(arguments)")
        }
    }

    /// Never a command, and never a wait or a clear on malformed arguments (well-formed ones are not
    /// run here: they wait and touch the clipboard).
    func testMalformedClearOrderIsAUsageError() {
        let arg = PassTunnelCLI.clearClipboardArgument
        XCTAssertNil(CLIClipboard.runLeftBehind(["passtunnel"]))
        XCTAssertNil(CLIClipboard.runLeftBehind(["passtunnel", "status"]))
        XCTAssertEqual(CLIClipboard.runLeftBehind(["passtunnel", arg]), AutomationExit.usage)
        XCTAssertEqual(CLIClipboard.runLeftBehind(["passtunnel", arg, "45", "1"]), AutomationExit.usage)
        XCTAssertEqual(CLIClipboard.runLeftBehind(["passtunnel", arg, "60", "1", "2"]), AutomationExit.usage)
        #if os(macOS)
        XCTAssertEqual(CLIClipboard.runLeftBehind(["passtunnel", arg, "60"]), AutomationExit.usage, "the change count is needed")
        #else
        XCTAssertEqual(CLIClipboard.runLeftBehind(["passtunnel", arg, "60", "3"]), AutomationExit.usage, "no change count")
        #endif
    }

    /// The code reaches the tool on standard input; a tool still serving the clipboard at the end is
    /// stopped (which empties the clipboard), one that has exited is left alone.
    func testServingStopsOnlyAToolThatStillOwnsTheClipboard() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("pt-clip-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let got = dir.appendingPathComponent("got").path
        let owner = CLIClipboard.Tool(path: "/bin/sh", arguments: ["-c", "cat > '\(got)'; exec sleep 120"])
        // A busy machine can need longer than the first lifetime to start the shell and to write the file.
        for lifetime in [0.5, 5, 50] {
            let start = Date()
            XCTAssertEqual(CLIClipboard.serve(Data("123456".utf8), with: owner, lifetime: lifetime), 0)
            let duration = Date().timeIntervalSince(start)
            XCTAssertGreaterThanOrEqual(duration, lifetime, "not stopped before the end of its lifetime")
            XCTAssertLessThan(duration, 120, "stopped at the end of its lifetime")
            if (try? String(contentsOfFile: got, encoding: .utf8)) == "123456" { break }
        }
        XCTAssertEqual(try String(contentsOfFile: got, encoding: .utf8), "123456")

        let replaced = CLIClipboard.Tool(path: "/bin/sh", arguments: ["-c", "cat > /dev/null"])
        let start = Date()
        XCTAssertEqual(CLIClipboard.serve(Data("123456".utf8), with: replaced, lifetime: 120), 0)
        XCTAssertLessThan(Date().timeIntervalSince(start), 120, "returns as soon as the tool exits")
    }

    #if os(Linux)
    /// `helper install|uninstall` are done by hand from the tarball on Linux, and the message says so
    /// (there is no package until phase 3).
    @MainActor func testHelperInstallIsTheTarballs() async throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("passtunnel-stderr-\(UUID().uuidString)")
        XCTAssertTrue(FileManager.default.createFile(atPath: file.path, contents: nil))
        defer { try? FileManager.default.removeItem(at: file) }
        let output = try FileHandle(forWritingTo: file)
        let saved = dup(STDERR_FILENO)
        dup2(output.fileDescriptor, STDERR_FILENO)
        let runner = CLIRunner()
        let install = await runner.run(.helper(.install))
        let uninstall = await runner.run(.helper(.uninstall))
        dup2(saved, STDERR_FILENO)
        close(saved)
        try output.close()
        XCTAssertEqual(install, AutomationExit.usage)
        XCTAssertEqual(uninstall, AutomationExit.usage)
        let text = try String(contentsOf: file, encoding: .utf8)
        XCTAssertEqual(text.components(separatedBy: "README").count - 1, 2, "once per command: \(text)")
        XCTAssertTrue(text.contains("tarball"), text)
        XCTAssertTrue(text.contains("docs/LINUX.md"), text)
        XCTAssertFalse(text.contains("package"), text)
    }
    #endif

    /// `diagnose` is in the help and every completion script, with `--check-clock`.
    @MainActor
    func testDiagnoseCommandInHelpAndCompletion() {
        XCTAssertTrue(CLIHelp.usage(for: nil).contains("passtunnel diagnose [--check-clock] [--json]"))
        #if os(Linux)
        XCTAssertTrue(CLIHelp.summary("diagnose").contains("NTP server"))
        #else
        XCTAssertTrue(CLIHelp.summary("diagnose").contains("time.apple.com"))
        #endif
        for shell in CLICommand.Shell.allCases {
            let script = CLICompletions.script(for: shell)
            XCTAssertTrue(script.contains("diagnose"), "\(shell)")
            XCTAssertTrue(script.contains("check-clock"), "\(shell)")
        }
        XCTAssertTrue(CLIRunner.wantsJSON(.diagnose(json: true)))
        XCTAssertFalse(CLIRunner.wantsJSON(.diagnose(checkClock: true)))
    }

    /// `secret-store` exists on Linux only, with help and completion there; the Mac's command line,
    /// help and completion scripts stay as they were.
    func testSecretStoreCommandIsLinuxOnly() throws {
        let scripts = CLICommand.Shell.allCases.map { CLICompletions.script(for: $0) }
        #if os(Linux)
        XCTAssertTrue(CLICommand.commandNames.contains("secret-store"))
        XCTAssertEqual(try CLICommand.parse(["secret-store"]), .secretStore(choice: nil, json: false))
        XCTAssertEqual(try CLICommand.parse(["secret-store", "file", "--json"]), .secretStore(choice: .file, json: true))
        XCTAssertEqual(try CLICommand.parse(["secret-store", "Systemd-Creds"]), .secretStore(choice: .systemdCreds, json: false))
        XCTAssertEqual(try CLICommand.parse(["secret-store", "auto"]), .secretStore(choice: .auto, json: false))
        for bad in [["secret-store", "keychain"], ["secret-store", "memory"], ["secret-store", "file", "extra"], ["secret-store", "-x"]] {
            XCTAssertThrowsError(try CLICommand.parse(bad), "\(bad)") { XCTAssertTrue($0 is CLIUsageError) }
        }
        XCTAssertTrue(CLIHelp.usage(for: nil).contains("passtunnel secret-store [STORE] [--json]"))
        XCTAssertFalse(CLIHelp.summary("secret-store").isEmpty)
        for script in scripts {
            XCTAssertTrue(script.contains("secret-store"))
            XCTAssertTrue(script.contains("auto secret-service systemd-creds file"), script)
        }
        XCTAssertEqual(
            PassTunnelCLI.secretStoreInteraction(CLIInvocation(command: .mcp(allowConnect: false))).interactive, false,
            "the MCP server never asks")
        #else
        XCTAssertFalse(CLICommand.commandNames.contains("secret-store"), "the Mac has the Keychain only")
        XCTAssertThrowsError(try CLICommand.parse(["secret-store"]))
        XCTAssertFalse(CLIHelp.usage(for: nil).contains("secret-store"))
        for script in scripts { XCTAssertFalse(script.contains("secret-store")) }
        #endif
    }
}

#if canImport(AppKit)
/// The Mac pasteboard code, on a pasteboard of the test's own: the general one (the user's clipboard)
/// is never touched.
final class PasteboardTests: XCTestCase {
    var pasteboard: NSPasteboard!

    override func setUp() {
        pasteboard = NSPasteboard(name: NSPasteboard.Name("PassTunnelTests-\(UUID().uuidString)"))
    }

    override func tearDown() {
        pasteboard.releaseGlobally()
    }

    func testClearsOnlyWhatItCopied() {
        let count = Pasteboard.copySecret("123456", on: pasteboard)
        XCTAssertEqual(pasteboard.string(forType: .string), "123456")
        XCTAssertNotNil(pasteboard.string(forType: Pasteboard.concealedType))
        XCTAssertNotNil(pasteboard.string(forType: Pasteboard.transientType))
        Pasteboard.clear(ifUnchangedSince: count, on: pasteboard)
        XCTAssertNil(pasteboard.string(forType: .string))

        let again = Pasteboard.copySecret("654321", on: pasteboard)
        pasteboard.clearContents()
        pasteboard.setString("copied by someone else", forType: .string)
        Pasteboard.clear(ifUnchangedSince: again, on: pasteboard)
        XCTAssertEqual(pasteboard.string(forType: .string), "copied by someone else")
    }

    func testCopiedSecretIsClearedAfterTheGivenTime() {
        Pasteboard.copySecret("123456", clearingAfter: 0.3, on: pasteboard)
        XCTAssertEqual(pasteboard.string(forType: .string), "123456")
        let checked = expectation(description: "checked")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) {
            XCTAssertEqual(self.pasteboard.string(forType: .string), "123456", "not before its time")
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) {
                XCTAssertNil(self.pasteboard.string(forType: .string))
                checked.fulfill()
            }
        }
        wait(for: [checked], timeout: 5)
    }
}
#endif

#if os(Linux)
/// `passtunnel secret-store` against a temporary support directory.
final class SecretStoreCommandTests: CoreTestCase {
    @MainActor func testShowingAndChoosing() async throws {
        let runner = CLIRunner()
        var code = await runner.run(.secretStore(choice: nil, json: true))
        XCTAssertEqual(code, AutomationExit.ok, "the tests' in-memory store")
        XCTAssertEqual(Preferences.load().secretStore, .auto)

        code = await runner.run(.secretStore(choice: .file, json: true))
        XCTAssertEqual(Preferences.load().secretStore, .file)
        XCTAssertEqual(Preferences.load().secretStoreUsed, .file)
        code = await runner.run(.secretStore(choice: .auto, json: false))
        XCTAssertEqual(Preferences.load().secretStore, .auto)
        XCTAssertEqual(Preferences.load().secretStoreUsed, .file, "auto keeps using the chosen store")

        unsetenv("PASSTUNNEL_SECRET_STORE")
        defer { useTestSecrets(service: service) }
        code = await runner.run(.secretStore(choice: nil, json: true))
        XCTAssertEqual(code, AutomationExit.error, "the file store without a passphrase cannot be used here")
        XCTAssertEqual(SecretStores.report().name, "file")
        XCTAssertEqual(SecretStores.report().chosenBy, "recorded")
    }
}
#endif
