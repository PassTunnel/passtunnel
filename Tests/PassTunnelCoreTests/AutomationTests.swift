import PassTunnelShared
import PassTunnelVPNConfig
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit

/// The agent-facing CLI options, error codes and result objects (`Automation.swift`).
final class AutomationCLITests: XCTestCase {
    func parse(_ line: String, environment: [String: String] = [:]) throws -> CLIInvocation {
        try CLIInvocation.parse(line.split(separator: " ").map(String.init), environment: environment)
    }

    func command(_ line: String) throws -> CLICommand { try parse(line).command }

    func assertUsage(_ line: String, file: StaticString = #filePath, line l: UInt = #line) {
        XCTAssertThrowsError(try parse(line), line, file: file, line: l) { error in
            XCTAssertTrue(error is CLIUsageError, "\(error)", file: file, line: l)
            XCTAssertEqual(AutomationErrorCode.of(error), .invalidArgument, file: file, line: l)
        }
    }

    func testJSONOnEveryCommandWithAResult() throws {
        XCTAssertEqual(try command("connect acme --json"), .connect(id: "acme", json: true))
        XCTAssertEqual(try command("disconnect --all --json"), .disconnect(id: nil, all: true, json: true))
        XCTAssertEqual(try command("toggle --json"), .toggle(id: nil, json: true))
        XCTAssertEqual(
            try command("set acme username=alice --json"),
            .set(id: "acme", assignments: [.init(key: "username", value: "alice")], json: true))
        XCTAssertEqual(try command("add Acme --type forti --json"), .add(name: "Acme", type: .forti, json: true))
        XCTAssertEqual(try command("import a.ovpn --json"), .importFile(path: "a.ovpn", name: nil, json: true))
        XCTAssertEqual(try command("export acme --json"), .export(id: "acme", output: nil, json: true))
        XCTAssertEqual(try command("rm acme -y --json"), .remove(id: "acme", yes: true, json: true))
        XCTAssertEqual(try command("secret acme totp --json"), .secret(id: "acme", kind: .totp, json: true))
        XCTAssertEqual(try command("default --json"), .setDefault(id: nil, json: true))
        XCTAssertEqual(try command("pin acme --json"), .pin(id: "acme", json: true))
        XCTAssertEqual(try command("log acme --json -n 20"), .log(id: "acme", follow: false, json: true, lines: 20))
        XCTAssertEqual(try command("helper status --json"), .helper(.status, json: true))
        XCTAssertEqual(try command("diagnose --json"), .diagnose(json: true))
        XCTAssertEqual(try command("version --json"), .version(json: true))
        XCTAssertEqual(try command("--version"), .version())
        XCTAssertEqual(try command("--version --json"), .version(json: true))
        assertUsage("log acme -f --json")
        assertUsage("log acme -n 0")
        XCTAssertEqual(try command("log acme --activity --json -n 5"), .log(id: "acme", follow: false, json: true, lines: 5, activity: true))
        XCTAssertEqual(try command("logs acme --activity"), .log(id: "acme", follow: false, activity: true))
        assertUsage("log acme --activity -f")
        assertUsage("helper install --json")
        assertUsage("completion zsh --json")
    }

    func testWaitAndTimeout() throws {
        XCTAssertEqual(try command("connect acme --wait"), .connect(id: "acme", wait: true))
        XCTAssertEqual(try command("connect acme --timeout 90"), .connect(id: "acme", wait: true, timeout: 90))
        XCTAssertEqual(try command("connect --timeout=5 -w"), .connect(id: nil, wait: true, timeout: 5))
        XCTAssertEqual(try command("disconnect acme --wait --json"), .disconnect(id: "acme", all: false, json: true, wait: true))
        assertUsage("connect acme --timeout 0")
        assertUsage("connect acme --timeout soon")
        assertUsage("connect acme --timeout")
        assertUsage("toggle --wait")
    }

    func testGlobalOptionsAnywhereAndFromTheEnvironment() throws {
        XCTAssertEqual(
            try parse("--no-input connect acme"),
            CLIInvocation(command: .connect(id: "acme"), options: CLIOptions(noInput: true)))
        XCTAssertEqual(
            try parse("connect acme --no-auth-prompt --no-input"),
            CLIInvocation(command: .connect(id: "acme"), options: CLIOptions(noInput: true, noAuthPrompt: true)))
        XCTAssertEqual(try parse("status", environment: ["PASSTUNNEL_NO_INPUT": "1"]).options, CLIOptions(noInput: true))
        XCTAssertEqual(try parse("status", environment: ["PASSTUNNEL_NO_INPUT": "0"]).options, CLIOptions())
        XCTAssertEqual(try parse("--no-input").command, .status(id: nil, json: false))
        // After "--" it is an argument, not an option.
        XCTAssertEqual(
            try CLIInvocation.parse(["import", "--", "--no-input"], environment: [:]),
            CLIInvocation(command: .importFile(path: "--no-input", name: nil)))
        XCTAssertTrue(CLICommand.isCommand("--no-input"))
        XCTAssertTrue(CLICommand.isCommand("mcp"))
        XCTAssertTrue(CLICommand.isCommand("version"))
    }

    func testMCPCommand() throws {
        XCTAssertEqual(try command("mcp"), .mcp(allowConnect: false))
        XCTAssertEqual(try command("mcp --allow-connect"), .mcp(allowConnect: true))
        assertUsage("mcp --allow-everything")
        assertUsage("mcp acme")
    }

    func testRequestsJSONAlsoForUsageErrors() {
        XCTAssertTrue(CLICommand.requestsJSON(["connect", "--bogus", "--json"]))
        XCTAssertFalse(CLICommand.requestsJSON(["import", "--", "--json"]))
        XCTAssertFalse(CLICommand.requestsJSON(["status"]))
    }

    func testErrorCodesAndExitCodes() {
        let cases: [(Error, AutomationErrorCode, Int32)] = [
            (CLIUsageError("x"), .invalidArgument, 2),
            (PTError.profileNotFound("acme"), .profileNotFound, 3),
            (PTError.invalidProfileID("../x"), .invalidArgument, 2),
            (PTError.userConfirmationCancelled, .authCancelled, 4),
            (PTError.userConfirmationFailed("no window server"), .authUnavailable, 4),
            (PTError.confirmationRequired, .authUnavailable, 4),
            (AutomationError(.inputRequired, "x"), .inputRequired, 4),
            (HelperClientError.notInstalled, .helperNotInstalled, 5),
            (HelperClientError.requiresApproval, .helperNotInstalled, 5),
            (HelperClientError.versionMismatch(helper: 2, app: 3), .helperOutdated, 5),
            (HelperClientError.timeout(5), .helperUnavailable, 5),
            (PTError.connectFailed("tail"), .connectFailed, 6),
            (PTError.authFailed("tail"), .credentialsRejected, 6),
            (PTError.missingPassword("acme"), .credentialsMissing, 6),
            (PTError.otherVPNActive("utun9"), .otherVPNActive, 6),
            (DestinationChangedError(host: "vpn.example.com"), .destinationChanged, 6),
            (PTError.connectTimeout(60), .timeout, 7),
            (PTError.missingConfig("acme"), .configInvalid, 1),
            (PTError.keychain(-25300), .keychainError, 1),
            (SecretStoreUnavailable("no store"), .keychainError, 1),
            (PTError.protectionUnavailable, .authUnavailable, 4),
            (NSError(domain: "x", code: 1), .internal, 1)
        ]
        for (error, code, exit) in cases {
            XCTAssertEqual(AutomationErrorCode.of(error), code, "\(error)")
            XCTAssertEqual(AutomationErrorCode.of(error).exitCode, exit, "\(error)")
        }
        XCTAssertEqual(AutomationExit.interrupted, 130)
        // Codes are stable snake_case strings.
        for code in AutomationErrorCode.allCases {
            XCTAssertTrue(code.rawValue.allSatisfy { $0.isLowercase || $0 == "_" }, code.rawValue)
        }
    }

    func testErrorEnvelopeShape() throws {
        let data = try AutomationJSON.encoder(pretty: false).encode(ErrorEnvelope(PTError.profileNotFound("acme")))
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        XCTAssertEqual(Array(object.keys), ["error"])
        let error = try XCTUnwrap(object["error"] as? [String: Any])
        XCTAssertEqual(error["code"] as? String, "profile_not_found")
        XCTAssertEqual(error["message"] as? String, PTError.profileNotFound("acme").localizedDescription)
    }

    func testLogRedactor() {
        let r = LogRedactor(secrets: ["S3cr3t-Pa55", "ab"])
        XCTAssertEqual(r.redact("sent S3cr3t-Pa55123456 to server"), "sent <redacted>123456 to server")
        XCTAssertEqual(r.redact("PUSH: auth-token SESS_ID_abc,ping 10"), "PUSH: auth-token <redacted>,ping 10")
        XCTAssertEqual(r.redact("password = hunter2"), "password = <redacted>")
        XCTAssertEqual(r.redact("otp: 123456"), "otp: <redacted>")
        XCTAssertEqual(r.redact("SCRV1:cHc=:MTIz"), "SCRV1:<redacted>")
        XCTAssertEqual(r.redact("challenge CRV1::c3RhdGU=::123456 sent"), "challenge CRV1:<redacted> sent")
        XCTAssertEqual(r.redact("RV1:abc"), "RV1:<redacted>")
        XCTAssertEqual(r.redact("Initialization Sequence Completed"), "Initialization Sequence Completed")
        // Too short to redact without destroying the line.
        XCTAssertEqual(r.redact("about tab"), "about tab")
    }

    /// Lines `logs` leaves out: what OpenVPN prints at `verb` 7 and up (keys, key sources, packets).
    func testKeyMaterialLines() {
        let digest = String(repeating: "0123456789abcdef", count: 4)
        let dropped = [
            "2026-10-21 10:00:00 Outgoing Data Channel: CIPHER KEY: 0123abcd 4567ef01 89abcdef 01234567 89abcdef",
            "2026-10-21 10:00:00 Incoming Data Channel: HMAC KEY: 0123456789abcdef0123456789abcdef",
            "2026-10-21 10:00:00 pre_master: 01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef",
            "2026-10-21 10:00:00 TLS: tls_pre_encrypt: key_id=0",
            "2026-10-21 10:00:00 UDPv4 WRITE [42] to [AF_INET]203.0.113.5:1194: P_DATA_V2 kid=0 DATA 5a1b2c3d 4e5f6071 8293a4b5 c6d7e8f9 0a1b"
        ]
        for line in dropped { XCTAssertTrue(LogRedactor.isKeyMaterial(line), line) }
        let kept = [
            "2026-10-21 10:00:00 Initialization Sequence Completed",
            "2026-10-21 10:00:00 Outgoing Data Channel: Cipher 'AES-256-GCM' initialized with 256 bit key",
            "2026-10-21 10:00:00 TLS: Initial packet from [AF_INET]203.0.113.5:1194, sid=0123abcd 89ef0123",
            "2026-10-21 10:00:00 net_addr_v4_add: 10.8.0.6/24 dev utun6",
            "2026-10-21 10:00:00 /sbin/route add -net 0.0.0.0 10.8.0.1 128.0.0.0",
            "INFO:   Remote gateway has allocated a VPN.",
            // openfortivpn's hint: the gateway certificate's public digest.
            "ERROR:      --trusted-cert " + digest,
            "ERROR:      trusted-cert = " + digest.uppercased()
        ]
        for line in kept { XCTAssertFalse(LogRedactor.isKeyMaterial(line), line) }
        // Only the digest in that place is exempt.
        for line in [
            "ERROR:      --trusted-cert \(digest) key: \(digest)", "certificate digest: " + digest,
            "trusted-cert = \(digest)00"
        ] {
            XCTAssertTrue(LogRedactor.isKeyMaterial(line), line)
        }
    }
}

// MARK: - MCP server

struct FixedHelperInspector: HelperInspecting {
    var value = HelperReport(state: "enabled", responding: true, protocolVersion: PT.helperProtocolVersion, outdated: false)
    func report() async -> HelperReport { value }
}

@MainActor
final class MCPServerTests: XCTestCase {
    var home: String!
    var service: String!
    var helper: FakeHelper!
    var clock: FakeClock!
    var authenticator = FakeAuthenticator()
    var inspector = FixedHelperInspector()
    /// The gateway and the time server: never the network.
    var serverClock = FakeServerClock()
    /// The macOS the manager believes it runs on (nil: Linux); Cisco AnyConnect's availability depends on it.
    var macOS: OperatingSystemVersion? = ConnectionManager.currentMacOS
    var sent: [Data] = []
    var logs: [String] = []
    var appLaunches = 0
    var store: ProfileStore { ProfileStore() }

    let t0 = Date(timeIntervalSince1970: 1_700_000_000)
    let password = "S3cr3t-Pa55"
    let totpSecret = "JBSWY3DPEHPK3PXP"
    static let modern = "2026-07-28"

    override func setUp() async throws {
        // Short path: the fake management socket must fit in sun_path.
        var template = Array("/tmp/pt-mcp-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        home = String(cString: made)
        service = "PassTunnelTests-\(UUID().uuidString)"
        setenv("PASSTUNNEL_HOME", home, 1)
        useTestSecrets(service: service)
        helper = FakeHelper()
        clock = FakeClock(t0)
        authenticator = FakeAuthenticator()
        inspector = FixedHelperInspector()
        serverClock = FakeServerClock()
        macOS = ConnectionManager.currentMacOS
        sent = []
        logs = []
        appLaunches = 0
    }

    override func tearDown() async throws {
        helper.shutdown()
        Secrets.deleteAllInOverriddenService()
        try? FileManager.default.removeItem(atPath: home)
    }

    // MARK: harness

    /// What `diagnose` reports for the app's VPN tools here (never the installed app's).
    static let toolChecks = [
        ToolCheck(name: "openvpn", ok: true, version: "OpenVPN 2.7.8 aarch64-apple-darwin25.6.0"),
        ToolCheck(
            name: "openfortivpn", ok: false,
            problem: PTError.toolUnsupported(reason: "Symbol not found: _strchrnul", log: "").localizedDescription)
    ]

    func makeServer(
        allowConnect: Bool = false, authenticator: UserAuthenticator? = nil,
        clock: ConnectionClock? = nil, routeLookup: RouteLookup = RouteLookup(), manager: ConnectionManager? = nil
    ) -> MCPServer {
        let manager =
            manager
            ?? ConnectionManager(
                store: store, helper: helper, clock: clock ?? self.clock,
                healthProbe: { _ in (false, 0) }, preferences: { Preferences() },
                routes: { [] }, authenticator: authenticator ?? self.authenticator
            ).withoutTheMachinesRoutes()
        manager.serverClock = serverClock
        manager.systemVersion = macOS
        let launcher = MenuBarAppLauncher(
            appURL: { URL(fileURLWithPath: "/Applications/PassTunnel.app") },
            isRunning: { _ in false }, open: { [weak self] _ in self?.appLaunches += 1 })
        let automation = AutomationService(
            store: store, manager: manager, helperInspector: inspector,
            appInfo: AppInfo(version: "9.9.9", build: "99", appPath: "/Applications/PassTunnel.app"),
            network: { NetworkStatus(online: true, interface: .wifi) }, tools: { _ in Self.toolChecks },
            appLauncher: launcher, routeLookup: routeLookup)
        return MCPServer(
            service: automation, allowConnect: allowConnect, serverVersion: "9.9.9",
            send: { [weak self] in self?.sent.append($0) }, log: { [weak self] in self?.logs.append($0) })
    }

    var meta: [String: Any] {
        ["io.modelcontextprotocol/protocolVersion": Self.modern, "io.modelcontextprotocol/clientCapabilities": [String: Any]()]
    }

    func line(_ object: Any) -> Data { try! JSONSerialization.data(withJSONObject: object) }

    /// Sends one message and returns the reply (nil when there was none).
    @discardableResult
    func exchange(_ server: MCPServer, _ object: Any) async -> [String: Any]? {
        await exchange(server, raw: line(object))
    }

    @discardableResult
    func exchange(_ server: MCPServer, raw: Data) async -> [String: Any]? {
        let before = sent.count
        await server.handle(raw)
        guard sent.count > before, let last = sent.last else { return nil }
        return try? JSONSerialization.jsonObject(with: last) as? [String: Any]
    }

    func request(_ id: Any, _ method: String, _ params: [String: Any] = [:], withMeta: Bool = true) -> [String: Any] {
        var p = params
        if withMeta { p["_meta"] = meta }
        return ["jsonrpc": "2.0", "id": id, "method": method, "params": p]
    }

    /// `tools/call` over the modern protocol; returns the result object.
    func callTool(
        _ server: MCPServer, _ name: String, _ arguments: [String: Any] = [:],
        file: StaticString = #filePath, line: UInt = #line
    ) async throws -> [String: Any] {
        let reply = await exchange(server, request(name, "tools/call", ["name": name, "arguments": arguments]))
        return try XCTUnwrap(reply?["result"] as? [String: Any], "\(String(describing: reply))", file: file, line: line)
    }

    /// The reply, which must exist.
    func reply(_ server: MCPServer, _ object: Any, file: StaticString = #filePath, line: UInt = #line) async throws -> [String: Any] {
        let r = await exchange(server, object)
        return try XCTUnwrap(r, file: file, line: line)
    }

    func reply(_ server: MCPServer, raw: Data, file: StaticString = #filePath, line: UInt = #line) async throws -> [String: Any] {
        let r = await exchange(server, raw: raw)
        return try XCTUnwrap(r, file: file, line: line)
    }

    func rpcError(_ reply: [String: Any]?) -> Int? { (reply?["error"] as? [String: Any])?["code"] as? Int }

    /// `structuredContent` of a successful call.
    func structured(
        _ server: MCPServer, _ name: String, _ arguments: [String: Any] = [:],
        file: StaticString = #filePath, line: UInt = #line
    ) async throws -> [String: Any] {
        let result = try await callTool(server, name, arguments, file: file, line: line)
        return try XCTUnwrap(result["structuredContent"] as? [String: Any], "\(result)", file: file, line: line)
    }

    /// The error code of a failed call (nil when it succeeded).
    func toolError(
        _ server: MCPServer, _ name: String, _ arguments: [String: Any] = [:],
        file: StaticString = #filePath, line: UInt = #line
    ) async throws -> String? {
        errorCode(try await callTool(server, name, arguments, file: file, line: line))
    }

    func errorCode(_ result: [String: Any]) -> String? {
        guard result["isError"] as? Bool == true,
            let text = ((result["content"] as? [[String: Any]])?.first)?["text"] as? String,
            let object = try? JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any]
        else { return nil }
        return (object["error"] as? [String: Any])?["code"] as? String
    }

    @discardableResult
    func makeOpenVPN(_ name: String = "Acme", otp: OTPMode = .none, config: String? = nil) throws -> Profile {
        var p = try store.create(name: name, type: .openvpn)
        p.username = "alice"
        p.otpMode = otp
        try store.save(p)
        try Data((config ?? "client\nremote vpn.example.com 1194\nauth-user-pass\n").utf8).write(to: store.ovpnURL(p.id))
        try Secrets.set(p.id, .password, password)
        if otp == .totp { try Secrets.set(p.id, .totp, totpSecret) }
        return p
    }

    private func makeFortiForAppLaunch() throws -> Profile {
        var profile = try store.create(name: "Acme", type: .forti)
        profile.host = "vpn.example.com"
        profile.username = "alice"
        profile.setDNS = false
        try store.save(profile)
        try Secrets.set(profile.id, .password, password)
        helper.startLog = "INFO:   Tunnel is up and running.\n"
        return profile
    }

    func waitUntil(
        timeout: TimeInterval = 5, file: StaticString = #filePath, line: UInt = #line,
        _ condition: () -> Bool
    ) async {
        let deadline = Date().addingTimeInterval(timeout)
        while !condition() {
            if Date() > deadline { return XCTFail("condition not met in time", file: file, line: line) }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
    }

    // MARK: protocol

    func testInitializeHandshakeEchoesASupportedVersion() async throws {
        let server = makeServer()
        let reply = try await self.reply(
            server,
            [
                "jsonrpc": "2.0", "id": 1, "method": "initialize",
                "params": [
                    "protocolVersion": "2025-06-18", "capabilities": [String: Any](), "clientInfo": ["name": "test", "version": "1"]
                ]
            ])
        XCTAssertEqual(reply["id"] as? Int, 1)
        let result = try XCTUnwrap(reply["result"] as? [String: Any])
        XCTAssertEqual(result["protocolVersion"] as? String, "2025-06-18")
        XCTAssertEqual((result["serverInfo"] as? [String: Any])?["name"] as? String, "passtunnel")
        XCTAssertEqual((result["serverInfo"] as? [String: Any])?["version"] as? String, "9.9.9")
        XCTAssertEqual(Array((result["capabilities"] as? [String: Any] ?? [:]).keys), ["tools"])
        XCTAssertNotNil(result["instructions"] as? String)
        XCTAssertNil(result["resultType"], "handshake protocols have no resultType")

        // The notification gets no reply; requests without _meta now use the negotiated version.
        let none = await exchange(server, ["jsonrpc": "2.0", "method": "notifications/initialized"])
        XCTAssertNil(none)
        let list = await exchange(server, request(2, "tools/list", withMeta: false))
        let tools = try XCTUnwrap((list?["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        XCTAssertNotNil(tools.first?["outputSchema"])
    }

    /// The Mac's texts stay exactly as listed in MCP directories; Linux says "this computer" and, in
    /// place of the Touch ID prompt, that protected profiles are refused (docs/LINUX.md).
    func testInstructionsAndDescriptionsAreWordedPerPlatform() async throws {
        let server = makeServer(allowConnect: true)
        let handshake = try await self.reply(
            server,
            [
                "jsonrpc": "2.0", "id": 1, "method": "initialize",
                "params": [
                    "protocolVersion": "2025-06-18", "capabilities": [String: Any](), "clientInfo": ["name": "test", "version": "1"]
                ]
            ])
        let instructions = try XCTUnwrap((handshake["result"] as? [String: Any])?["instructions"] as? String)
        let list = try await self.reply(server, request(2, "tools/list"))
        let tools = try XCTUnwrap((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        var descriptions: [String: String] = [:]
        for tool in tools { descriptions[tool["name"] as? String ?? ""] = tool["description"] as? String }
        let connect = try XCTUnwrap(tools.first { $0["name"] as? String == "connect" })
        let properties = try XCTUnwrap((connect["inputSchema"] as? [String: Any])?["properties"] as? [String: Any])
        let timeout = try XCTUnwrap((properties["timeout_seconds"] as? [String: Any])?["description"] as? String)

        let base =
            "(OpenVPN, FortiGate SSL VPN, Cisco AnyConnect and Palo Alto GlobalProtect). Profiles are identified by their id (from list_profiles). "
            + "Use route_for to inspect how traffic reaches a destination. "
            + "The tools never return passwords, TOTP secrets, one-time codes, keys or configuration files, and they cannot create, change or delete profiles."
        let globalProtect =
            "A connected Palo Alto GlobalProtect profile can have notices (hip_report_not_sent: the gateway asked for a host information report, which PassTunnel does not send, so access may be limited); tell the user. A Palo Alto GlobalProtect sign-in that needs single sign-on fails with sso_required."
        let connectText = try XCTUnwrap(descriptions["connect"])
        let listText = try XCTUnwrap(descriptions["list_profiles"])
        #if os(Linux)
        XCTAssertEqual(
            instructions,
            "PassTunnel manages this computer's VPN connections " + base
                + " Cisco AnyConnect needs the distribution's openconnect 9.01 or later, Palo Alto GlobalProtect 9.11 or later; connect says why when it is missing or too old."
                + " " + globalProtect
                + " connect and disconnect are enabled. A protected profile cannot be connected on Linux yet: connect refuses it with auth_unavailable."
        )
        XCTAssertTrue(
            listText.hasSuffix(
                " protected=true means connecting is refused on Linux for now (auth_unavailable): there is no confirmation to ask for yet."))
        XCTAssertTrue(connectText.contains("A protected profile cannot be connected on Linux yet: it is refused with auth_unavailable."))
        XCTAssertTrue(connectText.contains("Connecting changes this computer's network routes;"))
        XCTAssertEqual(timeout, "How long to wait for the connection.")
        for text in [instructions, timeout] + Array(descriptions.values) {
            XCTAssertFalse(text.contains("Mac"), text)
            XCTAssertFalse(text.contains("Touch ID"), text)
        }
        #else
        XCTAssertEqual(
            instructions,
            "PassTunnel manages this Mac's VPN connections " + base
                + " Cisco AnyConnect and Palo Alto GlobalProtect need macOS 15.4 or later; a profile that cannot be connected here says why in connect_refusal."
                + " " + globalProtect
                + " connect and disconnect are enabled. A protected profile shows a Touch ID prompt on the Mac that the user must confirm; tell the user to look for it."
        )
        XCTAssertTrue(listText.hasSuffix(" protected=true means connecting asks the user for Touch ID on the Mac."))
        XCTAssertTrue(
            connectText.contains("If the profile is protected, the user must confirm with Touch ID on the Mac: tell them a prompt is waiting."))
        XCTAssertTrue(connectText.contains("Connecting changes the Mac's network routes;"))
        XCTAssertEqual(timeout, "How long to wait for the connection (after the Touch ID confirmation).")
        #endif
    }

    func testInitializeWithAnUnknownVersionGetsTheNewestHandshakeVersion() async throws {
        let server = makeServer()
        for requested in ["1999-01-01", "2026-07-28"] {
            let reply = await exchange(
                server,
                [
                    "jsonrpc": "2.0", "id": "a", "method": "initialize",
                    "params": ["protocolVersion": requested, "capabilities": [String: Any]()]
                ])
            XCTAssertEqual((reply?["result"] as? [String: Any])?["protocolVersion"] as? String, "2025-11-25")
            XCTAssertEqual(reply?["id"] as? String, "a")
        }
        let missing = await exchange(server, ["jsonrpc": "2.0", "id": 3, "method": "initialize", "params": [String: Any]()])
        XCTAssertEqual((missing?["error"] as? [String: Any])?["code"] as? Int, -32602)
    }

    func testOlderHandshakeVersionsGetOnlyWhatTheyKnow() async throws {
        let server = makeServer()
        await exchange(
            server,
            [
                "jsonrpc": "2.0", "id": 1, "method": "initialize",
                "params": ["protocolVersion": "2024-11-05", "capabilities": [String: Any]()]
            ])
        let list = await exchange(server, request(2, "tools/list", withMeta: false))
        let tools = try XCTUnwrap((list?["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        XCTAssertNil(tools[0]["outputSchema"])
        XCTAssertNil(tools[0]["annotations"])
        XCTAssertNil(tools[0]["title"])
        try makeOpenVPN()
        let call = await exchange(server, request(3, "tools/call", ["name": "list_profiles"], withMeta: false))
        let result = try XCTUnwrap(call?["result"] as? [String: Any])
        XCTAssertNil(result["structuredContent"])
        XCTAssertNotNil(result["content"])
    }

    func testModernRequestsCarryTheirVersion() async throws {
        let server = makeServer()
        let reply = try await self.reply(server, request(1, "tools/list"))
        let result = try XCTUnwrap(reply["result"] as? [String: Any])
        XCTAssertEqual(result["resultType"] as? String, "complete")
        XCTAssertEqual(result["ttlMs"] as? Int, 0)
        XCTAssertEqual(result["cacheScope"] as? String, "private")
        let info = (result["_meta"] as? [String: Any])?["io.modelcontextprotocol/serverInfo"] as? [String: Any]
        XCTAssertEqual(info?["name"] as? String, "passtunnel")

        let discoverReply = try await self.reply(server, request(2, "server/discover"))
        let discover = try XCTUnwrap(discoverReply["result"] as? [String: Any])
        XCTAssertEqual(discover["supportedVersions"] as? [String], MCPServer.supportedVersions)
        XCTAssertEqual(MCPServer.supportedVersions.first, Self.modern)
        XCTAssertNotNil((discover["capabilities"] as? [String: Any])?["tools"])
        XCTAssertEqual(discover["resultType"] as? String, "complete")

        let ping = try await self.reply(server, request(3, "ping"))
        XCTAssertEqual((ping["result"] as? [String: Any])?["resultType"] as? String, "complete")
    }

    func testVersionAndMetaErrors() async throws {
        let server = makeServer()
        var bad = request(1, "tools/list")
        bad["params"] = [
            "_meta": [
                "io.modelcontextprotocol/protocolVersion": "1900-01-01",
                "io.modelcontextprotocol/clientCapabilities": [String: Any]()
            ]
        ]
        let badReply = try await self.reply(server, bad)
        let unsupported = try XCTUnwrap(badReply["error"] as? [String: Any])
        XCTAssertEqual(unsupported["code"] as? Int, -32022)
        let data = try XCTUnwrap(unsupported["data"] as? [String: Any])
        XCTAssertEqual(data["requested"] as? String, "1900-01-01")
        XCTAssertEqual(data["supported"] as? [String], MCPServer.supportedVersions)

        var noCapabilities = request(2, "tools/list")
        noCapabilities["params"] = ["_meta": ["io.modelcontextprotocol/protocolVersion": Self.modern]]
        let noCapabilitiesReply = await exchange(server, noCapabilities)
        XCTAssertEqual(rpcError(noCapabilitiesReply), -32602)

        // Neither _meta nor a handshake: malformed.
        let noMeta = await exchange(server, request(3, "tools/list", withMeta: false))
        XCTAssertEqual(rpcError(noMeta), -32602)
        // ping always works.
        let ping = await exchange(server, request(4, "ping", withMeta: false))
        XCTAssertNotNil(ping?["result"])
    }

    func testJSONRPCErrors() async throws {
        let server = makeServer()
        let parse = try await self.reply(server, raw: Data("{not json".utf8))
        XCTAssertEqual((parse["error"] as? [String: Any])?["code"] as? Int, -32700)
        XCTAssertNil(parse["id"])

        let batch = try await self.reply(server, [request(1, "ping")])
        XCTAssertEqual((batch["error"] as? [String: Any])?["code"] as? Int, -32600)

        let version = try await self.reply(server, ["jsonrpc": "1.0", "id": 2, "method": "ping"])
        XCTAssertEqual((version["error"] as? [String: Any])?["code"] as? Int, -32600)
        XCTAssertEqual(version["id"] as? Int, 2)

        let badID = try await self.reply(server, ["jsonrpc": "2.0", "id": true, "method": "ping"])
        XCTAssertEqual((badID["error"] as? [String: Any])?["code"] as? Int, -32600)

        let unknown = try await self.reply(server, request(3, "resources/list"))
        XCTAssertEqual((unknown["error"] as? [String: Any])?["code"] as? Int, -32601)
        XCTAssertEqual(unknown["id"] as? Int, 3)

        let noName = try await self.reply(server, request(4, "tools/call", ["arguments": [String: Any]()]))
        XCTAssertEqual((noName["error"] as? [String: Any])?["code"] as? Int, -32602)
        let badArguments = try await self.reply(server, request(5, "tools/call", ["name": "diagnose", "arguments": [1]]))
        XCTAssertEqual((badArguments["error"] as? [String: Any])?["code"] as? Int, -32602)
        let unknownTool = try await self.reply(server, request(6, "tools/call", ["name": "get_code"]))
        XCTAssertEqual((unknownTool["error"] as? [String: Any])?["code"] as? Int, -32602)
        let params = try await self.reply(server, ["jsonrpc": "2.0", "id": 7, "method": "tools/list", "params": [1, 2]])
        XCTAssertEqual((params["error"] as? [String: Any])?["code"] as? Int, -32602)

        // A response or an unknown notification from the client: no reply.
        let quiet1 = await exchange(server, ["jsonrpc": "2.0", "id": 9, "result": [String: Any]()])
        let quiet2 = await exchange(server, ["jsonrpc": "2.0", "method": "notifications/progress"])
        XCTAssertNil(quiet1)
        XCTAssertNil(quiet2)
    }

    func testToolListIsReadOnlyUnlessConnectIsAllowed() async throws {
        func names(_ server: MCPServer) async throws -> [String] {
            let reply = await exchange(server, request(1, "tools/list"))
            let tools = try XCTUnwrap((reply?["result"] as? [String: Any])?["tools"] as? [[String: Any]])
            for tool in tools {
                let input = try XCTUnwrap(tool["inputSchema"] as? [String: Any])
                XCTAssertEqual(input["type"] as? String, "object")
                XCTAssertEqual(input["additionalProperties"] as? Bool, false)
                let output = try XCTUnwrap(tool["outputSchema"] as? [String: Any])
                XCTAssertEqual(output["type"] as? String, "object")
                XCTAssertFalse((tool["description"] as? String ?? "").isEmpty)
                if tool["name"] as? String == "route_for" {
                    XCTAssertEqual(tool["title"] as? String, "Check how an address is routed")
                    XCTAssertEqual(input["required"] as? [String], ["target"])
                    let target = (input["properties"] as? [String: [String: Any]])?["target"]
                    XCTAssertEqual(target?["maxLength"] as? Int, 253)
                    let annotations = try XCTUnwrap(tool["annotations"] as? [String: Any])
                    XCTAssertEqual(annotations["readOnlyHint"] as? Bool, true)
                    XCTAssertEqual(annotations["openWorldHint"] as? Bool, true)
                    XCTAssertEqual(annotations["destructiveHint"] as? Bool, false)
                    let addressList = (output["properties"] as? [String: [String: Any]])?["addresses"]
                    let address = try XCTUnwrap(addressList?["items"] as? [String: Any])
                    XCTAssertEqual(address["required"] as? [String], ["address", "via"])
                    let fields = try XCTUnwrap(address["properties"] as? [String: [String: Any]])
                    XCTAssertEqual(fields["via"]?["enum"] as? [String], ["tunnel", "outside", "none"])
                    XCTAssertEqual(fields["bypass_profile_id"]?["type"] as? String, "string")
                }
            }
            return tools.compactMap { $0["name"] as? String }
        }
        let readOnly = try await names(makeServer())
        XCTAssertEqual(readOnly, ["list_profiles", "get_status", "get_logs", "route_for", "diagnose"])
        let all = try await names(makeServer(allowConnect: true))
        XCTAssertEqual(all, ["list_profiles", "get_status", "get_logs", "route_for", "diagnose", "connect", "disconnect"])

        try store.save(Profile(id: "acme", name: "Acme", type: .openvpn))
        let server = makeServer()
        let refused = try await self.reply(server, request(2, "tools/call", ["name": "connect", "arguments": ["profile_id": "acme"]]))
        XCTAssertEqual((refused["error"] as? [String: Any])?["code"] as? Int, -32602, "not listed, not callable")
        XCTAssertTrue(helper.starts.isEmpty)
    }

    // MARK: tools

    func testRouteForWorksReadOnlyWithStructuredJSON() async throws {
        var profile = Profile(id: "acme", name: "Acme", type: .openvpn)
        profile.requireAuth = .always
        try store.save(profile)
        let lookup = RouteLookup(
            resolve: { _ in [] },
            readRoute: { _ in .init(network: IPNetwork("0.0.0.0/0")!, interface: "en0", gateway: "192.168.1.1") })
        let server = makeServer(routeLookup: lookup)
        let result = try await callTool(server, "route_for", ["target": "203.0.113.10"])
        let structured = try XCTUnwrap(result["structuredContent"] as? [String: Any])
        let expected: [String: Any] = [
            "target": "203.0.113.10",
            "addresses": [
                [
                    "address": "203.0.113.10", "via": "outside", "interface": "en0", "gateway": "192.168.1.1",
                    "route": ["destination": "0.0.0.0", "prefix_length": 0]
                ]
            ]
        ]
        XCTAssertEqual(structured as NSDictionary, expected as NSDictionary)
        let text = try XCTUnwrap((result["content"] as? [[String: Any]])?.first?["text"] as? String)
        XCTAssertEqual(try JSONSerialization.jsonObject(with: Data(text.utf8)) as? NSDictionary, expected as NSDictionary)
        XCTAssertEqual(helper.requests, [.status])
        XCTAssertTrue(helper.running.isEmpty)
        XCTAssertEqual(try store.get(profile.id), profile)

        for args in [[:], ["target": true], ["target": "203.0.113.10;"], ["target": "203.0.113.10", "extra": true]] as [[String: Any]] {
            let error = try await toolError(server, "route_for", args)
            XCTAssertEqual(error, "invalid_argument")
        }
        XCTAssertEqual(helper.requests, [.status])
    }

    func testListProfilesAndStatus() async throws {
        final class RunningOpenVPN: HelperClienting {
            func perform(_ request: HelperRequest, timeout: TimeInterval?) async throws -> HelperResponse {
                XCTAssertEqual(request, .status)
                return .success(running: ["acme": 1234])
            }
        }

        var p = Profile(id: "acme", name: "Acme", type: .openvpn)
        p.setRoutes = false
        p.vpnRoutes = ["10.1.2.3/8", "Intranet.Example.COM"]
        p.bypassRoutes = ["203.0.113.10/24"]
        try store.save(p)
        var forti = Profile(id: "lab", name: "Lab", type: .forti)
        forti.host = "vpn.example.com"
        forti.autoReconnect = true
        forti.connectAtLogin = true
        forti.group = "Work"
        try store.save(forti)
        try store.setDefault(p.id)
        let management = StubQuerier(.success(ManagementState(name: "CONNECTED", localIP: "10.8.0.6", since: t0)), shares: false)
        let manager = ConnectionManager(store: store, helper: RunningOpenVPN(), management: management, clock: clock)
            .withoutTheMachinesRoutes()
        let server = makeServer(manager: manager)

        let list = try await callTool(server, "list_profiles")
        let profiles = try XCTUnwrap((list["structuredContent"] as? [String: Any])?["profiles"] as? [[String: Any]])
        XCTAssertEqual(profiles.map { $0["id"] as? String }, ["acme", "lab"])
        XCTAssertNil(profiles[0]["group"])
        XCTAssertEqual(profiles[1]["group"] as? String, "Work")
        XCTAssertEqual(profiles[0]["state"] as? String, "connected")
        XCTAssertEqual(profiles[0]["is_default"] as? Bool, true)
        XCTAssertEqual(profiles[0]["protected"] as? Bool, false)
        XCTAssertEqual(profiles[1]["type"] as? String, "forti")
        XCTAssertEqual(profiles[1]["auto_reconnect"] as? Bool, true)
        XCTAssertEqual(profiles[0]["connect_at_login"] as? Bool, false)
        XCTAssertEqual(profiles[1]["connect_at_login"] as? Bool, true)
        XCTAssertEqual(profiles[1]["state"] as? String, "disconnected")
        XCTAssertEqual(profiles[0]["set_routes"] as? Bool, false)
        XCTAssertEqual(profiles[0]["vpn_routes"] as? [String], ["10.0.0.0/8", "intranet.example.com"])
        XCTAssertEqual(profiles[0]["bypass_routes"] as? [String], ["203.0.113.0/24"])
        for key in ["set_routes", "vpn_routes", "bypass_routes"] { XCTAssertNil(profiles[1][key]) }
        // The text content is the same object.
        let text = try XCTUnwrap(((list["content"] as? [[String: Any]])?.first)?["text"] as? String)
        let parsed = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        XCTAssertEqual((parsed["profiles"] as? [[String: Any]])?.count, 2)

        let status = try await structured(server, "get_status", ["profile_id": "acme"])
        let only = try XCTUnwrap((status["profiles"] as? [[String: Any]])?.first)
        XCTAssertEqual(only["state"] as? String, "connected")
        XCTAssertEqual(only["set_routes"] as? Bool, false)
        XCTAssertEqual(only["vpn_routes"] as? [String], ["10.0.0.0/8", "intranet.example.com"])
        XCTAssertEqual(only["bypass_routes"] as? [String], ["203.0.113.0/24"])
        XCTAssertEqual(only["ip"] as? String, "10.8.0.6")
        XCTAssertNotNil(only["since"] as? String)
        XCTAssertNotNil(only["duration_seconds"] as? Int)
        XCTAssertEqual((status["helper"] as? [String: Any])?["state"] as? String, "enabled")
        XCTAssertEqual((status["profiles"] as? [[String: Any]])?.count, 1)
    }

    // MARK: Cisco AnyConnect

    @discardableResult
    func makeAnyConnect(_ name: String = "Corp", host: String = "vpn.example.com", savePassword: Bool = true) throws -> Profile {
        var p = try store.create(name: name, type: .anyconnect)
        p.host = host
        p.username = "alice"
        try store.save(p)
        if savePassword { try Secrets.set(p.id, .password, password) }
        return p
    }

    static let macOS154 = OperatingSystemVersion(majorVersion: 15, minorVersion: 4, patchVersion: 0)
    static let macOS153 = OperatingSystemVersion(majorVersion: 15, minorVersion: 3, patchVersion: 0)

    func testAnyConnectProfilesAreListedAsProfiles() async throws {
        macOS = Self.macOS154
        try makeAnyConnect()
        try makeOpenVPN()
        let server = makeServer()

        let list = try await structured(server, "list_profiles")
        let profiles = try XCTUnwrap(list["profiles"] as? [[String: Any]])
        let corp = try XCTUnwrap(profiles.first { $0["id"] as? String == "corp" })
        XCTAssertEqual(corp["type"] as? String, "anyconnect")
        XCTAssertEqual(corp["name"] as? String, "Corp")
        XCTAssertEqual(corp["username"] as? String, "alice")
        XCTAssertEqual(corp["password_mode"] as? String, "keychain")
        XCTAssertEqual(corp["state"] as? String, "disconnected")
        XCTAssertNil(corp["needs_newer_version"], "a known type")
        XCTAssertNil(corp["connect_refusal"], "it can connect on this macOS")
        let status = try await structured(server, "get_status", ["profile_id": "corp"])
        let only = try XCTUnwrap((status["profiles"] as? [[String: Any]])?.first)
        XCTAssertEqual(only["type"] as? String, "anyconnect")
        XCTAssertEqual(only["state"] as? String, "disconnected")
        XCTAssertNil(only["connect_refusal"])
        let text = sent.map { String(decoding: $0, as: UTF8.self) }.joined()
        XCTAssertFalse(text.contains(password))
    }

    func testAnOlderSystemRefusesAnyConnectAndSaysWhy() async throws {
        let cases: [(OperatingSystemVersion?, String)] = [
            (Self.macOS153, "Cisco AnyConnect requires macOS 15.4 or later."),
            (OperatingSystemVersion(majorVersion: 13, minorVersion: 6, patchVersion: 1), "Cisco AnyConnect requires macOS 15.4 or later.")
        ]
        try makeAnyConnect()
        try makeOpenVPN()
        for (version, message) in cases {
            macOS = version
            helper = FakeHelper()
            sent = []
            let server = makeServer(allowConnect: true)

            let list = try await structured(server, "list_profiles")
            let profiles = try XCTUnwrap(list["profiles"] as? [[String: Any]])
            let corp = try XCTUnwrap(profiles.first { $0["id"] as? String == "corp" })
            XCTAssertEqual(corp["type"] as? String, "anyconnect")
            XCTAssertNil(corp["needs_newer_version"])
            let refusal = try XCTUnwrap(corp["connect_refusal"] as? [String: Any])
            XCTAssertEqual(refusal["code"] as? String, "config_invalid")
            XCTAssertEqual(refusal["message"] as? String, message)
            XCTAssertNil(try XCTUnwrap(profiles.first { $0["id"] as? String == "acme" })["connect_refusal"])

            let status = try await structured(server, "get_status")
            let all = try XCTUnwrap(status["profiles"] as? [[String: Any]])
            XCTAssertEqual((all.first { $0["id"] as? String == "corp" }?["connect_refusal"] as? [String: Any])?["message"] as? String, message)
            XCTAssertNil(all.first { $0["id"] as? String == "acme" }?["connect_refusal"])

            let asked = helper.requests.count  // the listings above refreshed the state
            let refused = try await callTool(server, "connect", ["profile_id": "corp"])
            XCTAssertEqual(refused["isError"] as? Bool, true)
            XCTAssertEqual(errorCode(refused), "config_invalid")
            let reply = try XCTUnwrap(((refused["content"] as? [[String: Any]])?.first)?["text"] as? String)
            XCTAssertTrue(reply.contains(message), reply)
            XCTAssertFalse(reply.contains("failure"), "refused before any attempt: \(reply)")
            XCTAssertEqual(helper.requests.count, asked, "the helper is asked nothing: \(helper.requests)")
            XCTAssertEqual(helper.starts.count, 0)
            XCTAssertEqual(logs.last, "connect: config_invalid")

            // Waiting or not makes no difference, and the profile is not started in the background either.
            let quick = try await toolError(server, "connect", ["profile_id": "corp", "wait": false])
            XCTAssertEqual(quick, "config_invalid")
            await server.drain()
            XCTAssertEqual(helper.requests.count, asked)
            helper.shutdown()
        }
        helper = FakeHelper()
    }

    // MARK: Palo Alto GlobalProtect

    @discardableResult
    func makeGlobalProtect(_ name: String = "Portal") throws -> Profile {
        var p = try store.create(name: name, type: .globalprotect)
        p.host = "vpn.example.com"
        p.username = "alice"
        try store.save(p)
        return p
    }

    func testAccountUsernameIsPrivateInMCP() async throws {
        var account = try store.create(name: "Personal", type: .code)
        account.username = "private-user"
        try store.save(account)
        let server = makeServer()
        for tool in ["list_profiles", "get_status"] {
            let result = try await structured(server, tool)
            let profiles = try XCTUnwrap(result["profiles"] as? [[String: Any]])
            let entry = try XCTUnwrap(profiles.first { $0["id"] as? String == account.id })
            if tool == "list_profiles" { XCTAssertEqual(entry["username"] as? String, "") }
            XCTAssertFalse(String(describing: result).contains(account.username))
        }
    }

    func testNoProfileIsLabelledExperimental() async throws {
        macOS = Self.macOS154
        try makeGlobalProtect()
        try makeAnyConnect()
        try makeOpenVPN()
        let server = makeServer()

        let list = try await structured(server, "list_profiles")
        let profiles = try XCTUnwrap(list["profiles"] as? [[String: Any]])
        XCTAssertEqual(profiles.first { $0["id"] as? String == "portal" }?["type"] as? String, "globalprotect")
        XCTAssertNil(profiles.first { $0["id"] as? String == "portal" }?["connect_refusal"])
        for id in ["portal", "corp", "acme"] { XCTAssertNil(profiles.first { $0["id"] as? String == id }?["experimental"], id) }

        let status = try await structured(server, "get_status")
        let all = try XCTUnwrap(status["profiles"] as? [[String: Any]])
        for id in ["portal", "corp", "acme"] {
            let entry = try XCTUnwrap(all.first { $0["id"] as? String == id })
            XCTAssertNil(entry["experimental"], id)
            XCTAssertNil(entry["notices"], id)
        }

        let report = try await structured(server, "diagnose")
        let checks = try XCTUnwrap(report["profiles"] as? [[String: Any]])
        for id in ["portal", "corp", "acme"] {
            let check = try XCTUnwrap(checks.first { $0["id"] as? String == id })
            XCTAssertNil(check["experimental"], id)
        }
        let text = sent.map { String(decoding: $0, as: UTF8.self) }.joined()
        XCTAssertFalse(text.lowercased().contains("experimental"), text)
    }

    func testListProfilesGroupIsOptional() async throws {
        let server = makeServer(allowConnect: true)
        let list = try await reply(server, request(2, "tools/list"))
        let tools = try XCTUnwrap((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        var schema = try XCTUnwrap(tools.first { $0["name"] as? String == "list_profiles" }?["outputSchema"] as? [String: Any])
        for key in ["properties", "profiles", "items"] { schema = try XCTUnwrap(schema[key] as? [String: Any]) }
        let group = try XCTUnwrap((schema["properties"] as? [String: Any])?["group"] as? [String: Any])
        XCTAssertEqual(group["type"] as? String, "string")
        XCTAssertNotNil(group["description"])
        XCTAssertFalse(try XCTUnwrap(schema["required"] as? [String]).contains("group"))
    }

    func testOutputSchemasDescribeTheNoticesAndTheGlobalProtectFailure() async throws {
        let server = makeServer(allowConnect: true)
        let list = try await self.reply(server, request(2, "tools/list"))
        let tools = try XCTUnwrap((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        func properties(_ tool: String, path: [String]) throws -> [String: Any] {
            var node = try XCTUnwrap(tools.first { $0["name"] as? String == tool }?["outputSchema"] as? [String: Any])
            for key in path {
                node = try XCTUnwrap((node["properties"] as? [String: Any])?[key] as? [String: Any]);
                if let items = node["items"] as? [String: Any] { node = items }
            }
            return try XCTUnwrap(node["properties"] as? [String: Any])
        }
        XCTAssertNil(try properties("list_profiles", path: ["profiles"])["experimental"])
        let status = try properties("get_status", path: ["profiles"])
        XCTAssertNil(status["experimental"])
        XCTAssertNotNil(status["notices"])
        let failure = try XCTUnwrap(status["failure"] as? [String: Any])
        let failureProperties = try XCTUnwrap(failure["properties"] as? [String: Any])
        XCTAssertNotNil(failureProperties["server_cert"])
        XCTAssertNotNil(failureProperties["gateways"])
        XCTAssertTrue(((failureProperties["kind"] as? [String: Any])?["enum"] as? [String] ?? []).contains("sso_required"))
        XCTAssertNil(try properties("diagnose", path: ["profiles"])["experimental"])
        XCTAssertNil(try properties("connect", path: [])["experimental"])
        let descriptions = tools.compactMap { $0["description"] as? String }.joined(separator: "\n")
        XCTAssertTrue(descriptions.contains("sso_required"))
        XCTAssertTrue(descriptions.contains("hip_report_not_sent"))
        let listed = String(decoding: try JSONSerialization.data(withJSONObject: tools), as: UTF8.self)
        XCTAssertFalse(listed.lowercased().contains("experimental"), "no tool, description or output schema has the label")
    }

    func testAConnectedGlobalProtectProfileHasTheHIPNoticeInGetStatus() async throws {
        macOS = Self.macOS154
        let p = try makeGlobalProtect()
        let lines = [
            "WARNING: Server asked us to submit HIP report with md5sum 0123456789abcdef0123456789abcdef.",
            "    VPN connectivity may be disabled or limited without HIP report submission.",
            "    You need to provide a --csd-wrapper argument with the HIP report submission script."
        ]
        helper.simulateExternalStart(p.id, profileDir: store.dir(p.id).path, since: t0)
        helper.setTunnel(p.id, TunnelStatus(state: .up, interface: "utun5"))
        try (lines.joined(separator: "\n") + "\n").write(to: store.logURL(p.id), atomically: true, encoding: .utf8)
        let server = makeServer()
        let status = try await structured(server, "get_status", ["profile_id": "portal"])
        let only = try XCTUnwrap((status["profiles"] as? [[String: Any]])?.first)
        XCTAssertEqual(only["state"] as? String, "connected")
        let notices = try XCTUnwrap(only["notices"] as? [[String: Any]])
        XCTAssertEqual(notices.map { $0["kind"] as? String }, ["hip_report_not_sent"])
        XCTAssertEqual(notices.first?["message"] as? String, StatusNotice.hipReportNotSent.message)
        let text = sent.map { String(decoding: $0, as: UTF8.self) }.joined()
        XCTAssertFalse(text.contains("md5sum"), "the log is not repeated")
    }

    func testAnOlderSystemRefusesGlobalProtectAndSaysWhy() async throws {
        macOS = Self.macOS153
        try makeGlobalProtect()
        let server = makeServer(allowConnect: true)
        let list = try await structured(server, "list_profiles")
        let entry = try XCTUnwrap((list["profiles"] as? [[String: Any]])?.first)
        XCTAssertNil(entry["experimental"])
        XCTAssertEqual((entry["connect_refusal"] as? [String: Any])?["message"] as? String, "Palo Alto GlobalProtect requires macOS 15.4 or later.")
        let refused = try await callTool(server, "connect", ["profile_id": "portal"])
        XCTAssertEqual(refused["isError"] as? Bool, true)
        XCTAssertEqual(errorCode(refused), "config_invalid")
        XCTAssertEqual(helper.starts.count, 0)
    }

    func testDiagnoseChecksAnyConnectProfiles() async throws {
        macOS = Self.macOS153
        try makeAnyConnect()
        try makeAnyConnect("No Host", host: "", savePassword: false)
        let badHost = try makeAnyConnect("Bad Host")
        // A hand-edited file: `save` would refuse it.
        var object = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: store.profileURL(badHost.id))) as? [String: Any])
        object["host"] = "https://vpn.example.com"
        try JSONSerialization.data(withJSONObject: object).write(to: store.profileURL(badHost.id))
        var odd = try makeAnyConnect("Odd")
        odd.passwordMode = .ask
        odd.otpMode = .totp
        try store.save(odd)
        var server = makeServer()
        func problems(_ report: [String: Any]) -> [String: [String]] {
            var result: [String: [String]] = [:]
            for check in report["profiles"] as? [[String: Any]] ?? [] {
                result[check["id"] as? String ?? ""] = (check["problems"] as? [[String: Any]] ?? []).compactMap {
                    ($0["code"] as? String ?? "") + ": " + ($0["message"] as? String ?? "")
                }
            }
            return result
        }

        var report = try await structured(server, "diagnose")
        var found = problems(report)
        let refusal = "config_invalid: Cisco AnyConnect requires macOS 15.4 or later."
        XCTAssertEqual(found["corp"], [refusal])
        XCTAssertEqual(found["no-host"]?.first, refusal)
        XCTAssertEqual(found["no-host"]?.count, 3, "\(String(describing: found["no-host"]))")  // refusal, no server, no password
        XCTAssertTrue(
            found["no-host"]?.contains { $0.hasPrefix("config_invalid: ") && $0.contains("server") } ?? false,
            "\(String(describing: found["no-host"]))")
        XCTAssertTrue(found["no-host"]?.contains { $0.hasPrefix("credentials_missing: ") } ?? false)
        XCTAssertEqual(found["bad-host"]?.first, refusal)
        XCTAssertTrue(found["bad-host"]?.contains { $0.hasPrefix("invalid_argument: ") } ?? false, "\(String(describing: found["bad-host"]))")
        let byID = Dictionary(uniqueKeysWithValues: (report["profiles"] as? [[String: Any]] ?? []).map { ($0["id"] as! String, $0) })
        XCTAssertEqual(byID["corp"]?["type"] as? String, "anyconnect")
        XCTAssertEqual(byID["corp"]?["ok"] as? Bool, false)
        XCTAssertEqual(byID["corp"]?["server"] as? String, "vpn.example.com")
        XCTAssertEqual(byID["corp"]?["password_saved"] as? Bool, true)
        XCTAssertEqual(byID["no-host"]?["password_saved"] as? Bool, false)
        XCTAssertEqual(byID["odd"]?["asks_for"] as? [String], ["password"])
        XCTAssertEqual(byID["odd"]?["totp_saved"] as? Bool, false)
        XCTAssertTrue(found["odd"]?.contains { $0.hasPrefix("credentials_missing: ") } ?? false)

        // Where it can connect, only what is wrong with the profile is left.
        macOS = Self.macOS154
        server = makeServer()
        report = try await structured(server, "diagnose")
        found = problems(report)
        XCTAssertEqual(found["corp"], [])
        XCTAssertFalse(found["no-host"]?.contains { $0.contains("requires macOS") } ?? true)
        XCTAssertEqual(found["no-host"]?.count, 2)
        XCTAssertEqual(
            (report["profiles"] as? [[String: Any]])?.first { $0["id"] as? String == "corp" }?["ok"] as? Bool, true)
        // Linux refuses nothing up front (#187): the distribution's openconnect is checked when connecting.
        macOS = nil
        server = makeServer()
        report = try await structured(server, "diagnose")
        XCTAssertEqual(problems(report)["corp"], [])
        let text = sent.map { String(decoding: $0, as: UTF8.self) }.joined()
        XCTAssertFalse(text.contains(password), "no secret in any report")
    }

    func testToolTextsNameCiscoAnyConnect() async throws {
        let server = makeServer(allowConnect: true)
        let list = try await reply(server, request(2, "tools/list"))
        let tools = try XCTUnwrap((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        var descriptions: [String: String] = [:]
        for tool in tools { descriptions[tool["name"] as? String ?? ""] = tool["description"] as? String }
        XCTAssertTrue(try XCTUnwrap(descriptions["list_profiles"]).contains("connect_refusal"))
        XCTAssertTrue(try XCTUnwrap(descriptions["list_profiles"]).contains("Cisco AnyConnect"))
        XCTAssertTrue(try XCTUnwrap(descriptions["get_status"]).contains("host_scan_required"))
        XCTAssertTrue(try XCTUnwrap(descriptions["get_status"]).contains("connect_refusal"))
        XCTAssertTrue(try XCTUnwrap(descriptions["get_logs"]).contains("openconnect"))
        let connect = try XCTUnwrap(descriptions["connect"])
        XCTAssertTrue(connect.contains("Cisco AnyConnect"), connect)
        XCTAssertTrue(connect.contains("config_invalid"), connect)
        #if os(Linux)
        XCTAssertTrue(connect.contains("the distribution's openconnect 9.01 or later"), connect)
        #else
        XCTAssertTrue(connect.contains("need macOS 15.4 or later"), connect)
        #endif
        // The result schemas carry the new field.
        func properties(_ tool: String, _ path: [String]) throws -> [String: Any] {
            var node = try XCTUnwrap(tools.first { $0["name"] as? String == tool }?["outputSchema"] as? [String: Any])
            for key in path { node = try XCTUnwrap(node[key] as? [String: Any]) }
            return try XCTUnwrap(node["properties"] as? [String: Any])
        }
        XCTAssertNotNil(try properties("list_profiles", ["properties", "profiles", "items"])["connect_refusal"])
        XCTAssertNotNil(try properties("list_profiles", ["properties", "profiles", "items"])["needs_newer_version"])
        XCTAssertNotNil(try properties("get_status", ["properties", "profiles", "items"])["connect_refusal"])
        XCTAssertNotNil(try properties("connect", [])["connect_refusal"])
        XCTAssertEqual(
            (try properties("list_profiles", ["properties", "profiles", "items"])["type"] as? [String: Any])?["enum"] as? [String],
            ["openvpn", "forti", "anyconnect", "globalprotect", "code"])
        // Nothing in the texts offers a way to read a secret or to change a profile.
        for text in descriptions.values { XCTAssertFalse(text.lowercased().contains("password value"), text) }
        XCTAssertEqual(
            tools.map { $0["name"] as? String }, ["list_profiles", "get_status", "get_logs", "route_for", "diagnose", "connect", "disconnect"])
    }

    /// Each read tool says when to use one of the others instead, and what a field means is in the
    /// output schema rather than in the description: every failure kind and notice kind is explained there.
    func testToolTextsPointToEachOtherAndTheSchemasExplainTheKinds() async throws {
        let server = makeServer(allowConnect: true)
        let list = try await reply(server, request(2, "tools/list"))
        let tools = try XCTUnwrap((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        var descriptions: [String: String] = [:]
        for tool in tools { descriptions[tool["name"] as? String ?? ""] = tool["description"] as? String }
        let siblings = [
            "list_profiles": ["get_status", "diagnose"], "get_status": ["get_logs", "diagnose"],
            "get_logs": ["get_status", "diagnose"], "route_for": ["get_status"], "diagnose": ["get_status", "get_logs"], "connect": ["get_logs"]
        ]
        for (tool, others) in siblings {
            let text = try XCTUnwrap(descriptions[tool])
            for other in others { XCTAssertTrue(text.contains(other), "\(tool) names \(other): \(text)") }
        }
        let listText = try XCTUnwrap(descriptions["list_profiles"])
        XCTAssertTrue(listText.contains("needs_newer_version=true marks a profile saved by a newer PassTunnel"), listText)
        let status = try XCTUnwrap(descriptions["get_status"])
        // A client without output schemas (before 2025-06-18) still learns which failures not to retry.
        for kind in ["auth_rejected", "host_scan_required", "sso_required"] { XCTAssertTrue(status.contains(kind), kind) }
        XCTAssertFalse(status.contains("next_try_at"), "field meanings live in the output schema")
        XCTAssertFalse(status.contains("server_cert"), "field meanings live in the output schema")

        let output = try XCTUnwrap(tools.first { $0["name"] as? String == "get_status" }?["outputSchema"] as? [String: Any])
        let profiles = try XCTUnwrap((output["properties"] as? [String: Any])?["profiles"] as? [String: Any])
        let profile = try XCTUnwrap((profiles["items"] as? [String: Any])?["properties"] as? [String: Any])
        func description(_ node: Any?) -> String { (node as? [String: Any])?["description"] as? String ?? "" }
        for field in ["ip", "since", "failure", "next_try_at", "tries", "connect_refusal", "notices"] {
            XCTAssertFalse(description(profile[field]).isEmpty, field)
        }
        let failure = try XCTUnwrap((profile["failure"] as? [String: Any])?["properties"] as? [String: Any])
        let kinds = description(failure["kind"])
        for kind in ConnectionFailure.Kind.allCases { XCTAssertTrue(kinds.contains("\(kind.rawValue):"), kind.rawValue) }
        for field in ["server_cert", "gateways", "clock", "credentials_sent", "code_sent", "last_known_address"] {
            XCTAssertFalse(description(failure[field]).isEmpty, field)
        }
        let notice = try XCTUnwrap(
            ((profile["notices"] as? [String: Any])?["items"] as? [String: Any])?["properties"] as? [String: Any])
        for kind in StatusNotice.allCases { XCTAssertTrue(description(notice["kind"]).contains("\(kind.rawValue):"), kind.rawValue) }
    }

    func testStatusWithoutTheHelperDoesNotFail() async throws {
        try makeOpenVPN()
        helper.statusError = HelperClientError.notInstalled
        inspector.value = HelperReport(state: "not_installed", responding: false)
        let server = makeServer()
        let result = try await callTool(server, "get_status")
        XCTAssertNil(result["isError"] as? Bool == true ? result : nil)
        let status = try XCTUnwrap(result["structuredContent"] as? [String: Any])
        let helperReport = try XCTUnwrap(status["helper"] as? [String: Any])
        XCTAssertEqual(helperReport["state"] as? String, "not_installed")
        XCTAssertEqual(helperReport["responding"] as? Bool, false)
        XCTAssertNotNil(helperReport["error"] as? String)
        XCTAssertEqual(((status["profiles"] as? [[String: Any]])?.first)?["state"] as? String, "disconnected")
    }

    func testArgumentsAreCheckedStrictly() async throws {
        try makeOpenVPN()
        let server = makeServer(allowConnect: true)
        for (tool, args) in [
            ("get_status", ["profile_id": "../../etc"]), ("get_status", ["profile_id": "Acme"]),
            ("get_status", ["profile_id": 7]), ("get_status", ["id": "acme"]),
            ("get_logs", [:]), ("get_logs", ["profile_id": "acme", "lines": 501]),
            ("get_logs", ["profile_id": "acme", "lines": "10"]), ("get_logs", ["profile_id": "acme", "lines": true]),
            ("diagnose", ["verbose": true]), ("connect", ["profile_id": "acme", "wait": "yes"]),
            ("connect", ["profile_id": "acme", "timeout_seconds": 0]),
            ("connect", ["profile_id": "acme", "wait": 1]), ("connect", ["profile_id": "acme", "timeout_seconds": true]),
            ("get_logs", ["profile_id": "acme", "lines": 10.5]), ("get_status", ["profile_id": ["acme"]]),
            ("get_logs", ["profile_id": "acme", "source": "all"]), ("get_logs", ["profile_id": "acme", "source": 1]),
            ("get_logs", ["profile_id": "acme", "source": "Activity"]),
            ("disconnect", ["profile_id": "acme", "force": true])
        ] as [(String, [String: Any])] {
            let result = try await callTool(server, tool, args)
            XCTAssertEqual(errorCode(result), "invalid_argument", "\(tool) \(args)")
            XCTAssertNil(result["structuredContent"])
        }
        let code = try await toolError(server, "get_status", ["profile_id": "nope"])
        XCTAssertEqual(code, "profile_not_found")
        XCTAssertTrue(helper.starts.isEmpty)
        XCTAssertTrue(helper.stops.isEmpty)
    }

    /// Booleans and numbers stay apart on every platform (`JSONValue`): 1 is not true, false is not 0,
    /// and 5.0 is the integer 5. Sent as raw lines, so the numbers are exactly as written.
    func testBooleansAndNumbersStayApart() async throws {
        let p = try makeOpenVPN()
        try Data("one\ntwo\nthree\n".utf8).write(to: store.logURL(p.id))
        let server = makeServer(allowConnect: true)
        let meta = #""_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}"#
        func call(_ tool: String, _ arguments: String) async throws -> [String: Any] {
            let line =
                #"{"jsonrpc":"2.0","id":"t","method":"tools/call","params":{"# + meta + #","name":""# + tool
                + #"","arguments":"# + arguments + "}}"
            let r = try await reply(server, raw: Data(line.utf8))
            return try XCTUnwrap(r["result"] as? [String: Any], "\(r)")
        }
        let two = try await call("get_logs", #"{"profile_id":"acme","lines":2.0}"#)
        XCTAssertEqual((two["structuredContent"] as? [String: Any])?["lines"] as? [String], ["two", "three"])
        for (tool, arguments) in [
            ("get_logs", #"{"profile_id":"acme","lines":true}"#),
            ("get_logs", #"{"profile_id":"acme","lines":2.5}"#),
            ("get_logs", #"{"profile_id":"acme","lines":1e300}"#),
            ("disconnect", #"{"profile_id":"acme","wait":0}"#),
            ("disconnect", #"{"profile_id":"acme","wait":"false"}"#),
            ("get_status", #"{"profile_id":true}"#)
        ] {
            let result = try await call(tool, arguments)
            XCTAssertEqual(errorCode(result), "invalid_argument", "\(tool) \(arguments)")
        }
        let stopped = try await call("disconnect", #"{"profile_id":"acme","wait":false,"timeout_seconds":5.0}"#)
        XCTAssertEqual(stopped["isError"] as? Bool, false, "\(stopped)")

        // Request ids: strings and integers (also written 1.0), echoed as integers.
        let whole = try await reply(server, raw: Data(#"{"jsonrpc":"2.0","id":1.0,"method":"ping"}"#.utf8))
        XCTAssertEqual(whole["id"] as? Int, 1)
        XCTAssertNotNil(whole["result"])
        let big = try await reply(server, raw: Data(#"{"jsonrpc":"2.0","id":12345678901234567,"method":"ping"}"#.utf8))
        XCTAssertEqual((big["id"] as? NSNumber)?.int64Value, 12_345_678_901_234_567)
        for id in ["1.5", "true", "false", "null", "[1]", #"{"a":1}"#] {
            let r = try await reply(server, raw: Data((#"{"jsonrpc":"2.0","id":"# + id + #","method":"ping"}"#).utf8))
            XCTAssertEqual(rpcError(r), -32600, id)
            XCTAssertNil(r["id"], id)
        }
    }

    func testGetLogsReturnsRedactedTail() async throws {
        let p = try makeOpenVPN()
        var log = (1...80).map { "line \($0)" }
        log.append("MANAGEMENT: Client connected from /tmp/x")
        log.append("SENT CONTROL [server]: 'PUSH_REQUEST' auth-token SESS_ID_secret")
        log.append("echo \(password) back")
        try Data((log.joined(separator: "\n") + "\n").utf8).write(to: store.logURL(p.id))
        let server = makeServer()

        let report = try await structured(server, "get_logs", ["profile_id": "acme", "lines": 3])
        XCTAssertEqual(
            report["lines"] as? [String],
            [
                "line 80", "SENT CONTROL [server]: 'PUSH_REQUEST' auth-token <redacted>",
                "echo <redacted> back"
            ])
        XCTAssertEqual(report["truncated"] as? Bool, true)
        let all = try await structured(server, "get_logs", ["profile_id": "acme"])
        XCTAssertEqual((all["lines"] as? [String])?.count, 50)
        XCTAssertFalse((all["lines"] as? [String] ?? []).contains { $0.contains("MANAGEMENT:") })

        // No log yet: an empty list, not an error.
        try makeOpenVPN("Lab")
        let empty = try await structured(server, "get_logs", ["profile_id": "lab"])
        XCTAssertEqual(empty["lines"] as? [String], [])
    }

    /// `source: "activity"`: what PassTunnel did, worded and as objects, never with code digits, and
    /// redacted like the VPN log.
    func testGetLogsReturnsTheActivityWithoutCodeDigits() async throws {
        let p = try makeOpenVPN(otp: .totp)
        let server = makeServer(allowConnect: true)
        _ = try await structured(server, "connect", ["profile_id": "acme"])
        try ActivityLog(url: store.activityURL(p.id)).append(ActivityEvent(at: t0, .rejected(reply: "AUTH_FAILED,password=\(password)")))

        let report = try await structured(server, "get_logs", ["profile_id": "acme", "source": "activity"])
        XCTAssertEqual(report["source"] as? String, "activity")
        XCTAssertEqual(report["truncated"] as? Bool, false)
        let events = try XCTUnwrap(report["events"] as? [[String: Any]])
        XCTAssertEqual(events.map { $0["event"] as? String }, ["connecting", "sending", "auth_accepted", "connected", "rejected"])
        XCTAssertFalse(events.contains { $0["code_prefix"] != nil }, "no code digits")
        XCTAssertEqual(events[0]["host"] as? String, "vpn.example.com")
        XCTAssertEqual(events[0]["protocol"] as? String, "udp")
        XCTAssertEqual(events[1]["code"] as? Bool, true)
        XCTAssertEqual(events[1]["seconds_left"] as? Int, 10)
        XCTAssertEqual(events[1]["at"] as? String, "2023-11-14T22:13:20Z")
        XCTAssertEqual(events[4]["reply"] as? String, "AUTH_FAILED,password=<redacted>")
        let lines = try XCTUnwrap(report["lines"] as? [String])
        XCTAssertEqual(lines.count, 5)
        XCTAssertTrue(lines[1].hasSuffix("  Sending alice / ••••••••+••• ••• · 10 s left"), lines[1])
        XCTAssertFalse(lines.joined().contains(password))

        let last = try await structured(server, "get_logs", ["profile_id": "acme", "source": "activity", "lines": 2])
        XCTAssertEqual((last["events"] as? [[String: Any]])?.map { $0["event"] as? String }, ["connected", "rejected"])
        XCTAssertEqual(last["truncated"] as? Bool, true)
        let raw = try await structured(server, "get_logs", ["profile_id": "acme", "source": "raw"])
        XCTAssertEqual(raw["source"] as? String, "raw")
        XCTAssertNil(raw["events"])

        // Nothing recorded yet: an empty list, not an error.
        try makeOpenVPN("Lab")
        let empty = try await structured(server, "get_logs", ["profile_id": "lab", "source": "activity"])
        XCTAssertEqual(empty["lines"] as? [String], [])
        XCTAssertEqual((empty["events"] as? [Any])?.count, 0)

        // The schemas name the new argument and fields.
        let list = await exchange(server, request(9, "tools/list"))
        let tools = try XCTUnwrap((list?["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        let getLogs = try XCTUnwrap(tools.first { $0["name"] as? String == "get_logs" })
        let source = try XCTUnwrap(((getLogs["inputSchema"] as? [String: Any])?["properties"] as? [String: Any])?["source"] as? [String: Any])
        XCTAssertEqual(source["enum"] as? [String], ["raw", "activity"])
        let output = try XCTUnwrap((getLogs["outputSchema"] as? [String: Any])?["properties"] as? [String: Any])
        XCTAssertNotNil(output["events"])
        XCTAssertEqual((getLogs["outputSchema"] as? [String: Any])?["required"] as? [String], ["id", "lines", "truncated"])
    }

    func testGetLogsLeavesOutKeyMaterial() async throws {
        let p = try makeOpenVPN()
        let log = [
            "Peer Connection Initiated with [AF_INET]203.0.113.5:1194",
            "Outgoing Data Channel: CIPHER KEY: 0123abcd 4567ef01 89abcdef 01234567 89abcdef",
            "TLS: tls_process: chg=0",
            "Initialization Sequence Completed"
        ]
        try Data((log.joined(separator: "\n") + "\n").utf8).write(to: store.logURL(p.id))
        let report = try await structured(makeServer(), "get_logs", ["profile_id": "acme"])
        XCTAssertEqual(report["lines"] as? [String], [log[0], log[3]])
    }

    /// The 256 KB tail starts mid-line: that line is dropped, so a cut "password=…" cannot slip past
    /// the keyword rule as "word=…".
    func testGetLogsDropsTheCutFirstLine() async throws {
        let p = try makeOpenVPN()
        let cut = "sent password=hunter2xyz"
        let after = String(repeating: "x", count: 99) + "\n"
        var body = ""
        while body.utf8.count < VPNLog.maxReadBytes { body += after }
        // The tail begins at "word=…" of `cut`.
        let tailStart = cut.utf8.count - "word=hunter2xyz".utf8.count
        let rest = String(body.utf8.prefix(VPNLog.maxReadBytes - (cut.utf8.count - tailStart) - 1))!
        let text = "head line\n" + cut + "\n" + rest
        try Data(text.utf8).write(to: store.logURL(p.id))
        XCTAssertEqual(VPNLog.read(store.logURL(p.id)).prefix(15), "word=hunter2xyz", "the test cuts where it means to")

        let report = try await structured(makeServer(), "get_logs", ["profile_id": "acme", "lines": 500])
        let lines = try XCTUnwrap(report["lines"] as? [String])
        XCTAssertFalse(lines.contains { $0.contains("hunter2") }, "\(lines.prefix(2))")
        XCTAssertEqual(report["truncated"] as? Bool, true)
    }

    func testDiagnoseNamesProblemsWithoutValues() async throws {
        try makeOpenVPN()
        try makeOpenVPN("Bad", config: "client\nremote vpn.example.com 1194\nup /bin/sh\n")
        var noSecret = try store.create(name: "Forti", type: .forti)
        noSecret.otpMode = .totp
        try store.save(noSecret)
        inspector.value = HelperReport(state: "enabled", responding: true, protocolVersion: 2, outdated: true)
        let server = makeServer()

        let report = try await structured(server, "diagnose")
        XCTAssertEqual(report["version"] as? String, "9.9.9")
        XCTAssertEqual(report["in_applications"] as? Bool, true)
        XCTAssertEqual((report["helper"] as? [String: Any])?["outdated"] as? Bool, true)
        #if os(macOS)
        let macOS = try XCTUnwrap(report["macos_version"] as? String)
        XCTAssertEqual(macOS, AppInfo.versionString(ProcessInfo.processInfo.operatingSystemVersion))
        XCTAssertNotNil(macOS.range(of: #"^\d+\.\d+\.\d+$"#, options: .regularExpression))
        #else
        XCTAssertNil(report["macos_version"])
        #endif
        let network = report["network"] as? [String: Any]
        XCTAssertEqual(network?["online"] as? Bool, true)
        let tools = try XCTUnwrap(report["tools"] as? [[String: Any]])
        XCTAssertEqual(tools.map { $0["name"] as? String }, ["openvpn", "openfortivpn"])
        XCTAssertEqual(tools.map { $0["ok"] as? Bool }, [true, false])
        XCTAssertEqual(tools[0]["version"] as? String, "OpenVPN 2.7.8 aarch64-apple-darwin25.6.0")
        XCTAssertNil(tools[0]["problem"])
        XCTAssertEqual(
            tools[1]["problem"] as? String,
            "This VPN tool does not run on this version of macOS (Symbol not found: _strchrnul). Check for a PassTunnel update.")
        XCTAssertEqual(network?["interface"] as? String, "wifi")
        let checks = try XCTUnwrap(report["profiles"] as? [[String: Any]])
        let byID = Dictionary(uniqueKeysWithValues: checks.map { ($0["id"] as! String, $0) })
        XCTAssertEqual(byID["acme"]?["ok"] as? Bool, true)
        XCTAssertEqual(byID["acme"]?["server"] as? String, "vpn.example.com")
        XCTAssertEqual(byID["acme"]?["password_saved"] as? Bool, true)
        func codes(_ id: String) -> [String] {
            (byID[id]?["problems"] as? [[String: Any]] ?? []).compactMap { $0["code"] as? String }
        }
        XCTAssertEqual(codes("bad"), ["config_invalid"])
        XCTAssertEqual(Set(codes("forti")), ["config_invalid", "credentials_missing"])
        XCTAssertEqual(byID["forti"]?["totp_saved"] as? Bool, false)
        let text = sent.map { String(decoding: $0, as: UTF8.self) }.joined()
        XCTAssertFalse(text.contains(password))
        XCTAssertFalse(text.contains("/bin/sh"), "config contents stay out")
    }

    /// `diagnose` contacts the time server only with `check_clock`, and shows each profile's last
    /// measurement.
    func testDiagnoseChecksTheClockOnlyWhenAsked() async throws {
        var forti = try store.create(name: "Forti", type: .forti)
        forti.host = "vpn.example.com"
        try store.save(forti)
        let gateway = ClockOffset(offsetSeconds: 48, source: .gateway, server: "vpn.example.com", checkedAt: t0)
        try JSONCoding.write(gateway, to: store.dir(forti.id).appendingPathComponent(ConnectionManager.clockFile), mode: 0o600)
        let server = makeServer()

        let plain = try await structured(server, "diagnose")
        XCTAssertNil(plain["clock"])
        XCTAssertNil(plain["clock_error"])
        XCTAssertEqual(serverClock.timeServerCalls, 0)
        let check = try XCTUnwrap((plain["profiles"] as? [[String: Any]])?.first)
        let clock = try XCTUnwrap(check["clock"] as? [String: Any])
        XCTAssertEqual(clock["offset_seconds"] as? Int, 48)
        XCTAssertEqual(clock["source"] as? String, "gateway")
        XCTAssertEqual(clock["server"] as? String, "vpn.example.com")
        XCTAssertEqual(clock["checked_at"] as? String, "2023-11-14T22:13:20Z")

        serverClock.timeServerResult = .success(
            ClockOffset(
                offsetSeconds: -3, source: .timeServer, server: "time.apple.com",
                checkedAt: t0))
        let checked = try await structured(server, "diagnose", ["check_clock": true])
        XCTAssertEqual((checked["clock"] as? [String: Any])?["offset_seconds"] as? Int, -3)
        XCTAssertEqual((checked["clock"] as? [String: Any])?["source"] as? String, "time_server")
        XCTAssertEqual(serverClock.timeServerCalls, 1)

        serverClock.timeServerResult = .failure(ServerClock.Failure.timedOut)
        let failed = try await structured(server, "diagnose", ["check_clock": true])
        XCTAssertNil(failed["clock"])
        XCTAssertEqual(failed["clock_error"] as? String, ServerClock.Failure.timedOut.localizedDescription)
        let badArgument = try await toolError(server, "diagnose", ["check_clock": "yes"])
        XCTAssertEqual(badArgument, "invalid_argument")
        XCTAssertEqual(serverClock.timeServerCalls, 2)
        XCTAssertEqual(serverClock.gatewayCalls, [], "diagnose never asks a gateway")

        let list = await exchange(server, request(9, "tools/list"))
        let tools = try XCTUnwrap((list?["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        let diagnose = try XCTUnwrap(tools.first { $0["name"] as? String == "diagnose" })
        let input = try XCTUnwrap((diagnose["inputSchema"] as? [String: Any])?["properties"] as? [String: Any])
        XCTAssertEqual((input["check_clock"] as? [String: Any])?["type"] as? String, "boolean")
        let output = try XCTUnwrap((diagnose["outputSchema"] as? [String: Any])?["properties"] as? [String: Any])
        XCTAssertEqual(((output["clock"] as? [String: Any])?["required"] as? [String]), ["offset_seconds", "source", "checked_at"])
        XCTAssertEqual((output["macos_version"] as? [String: Any])?["type"] as? String, "string")
        XCTAssertFalse(((diagnose["outputSchema"] as? [String: Any])?["required"] as? [String] ?? []).contains("macos_version"))
        #if os(macOS)
        let toolItems = (output["tools"] as? [String: Any])?["items"] as? [String: Any]
        XCTAssertEqual(toolItems?["required"] as? [String], ["name", "ok"])
        #endif
    }

    /// A FortiGate's rejection: the failure that `connect` reports already has the gateway's time.
    func testARejectedFortiConnectReportsTheClock() async throws {
        var p = try store.create(name: "Forti", type: .forti)
        p.host = "vpn.example.com"
        p.username = "alice"
        try store.save(p)
        try Secrets.set(p.id, .password, password)
        serverClock.gatewayResult = .success(
            ClockOffset(
                offsetSeconds: -52, source: .gateway, server: "vpn.example.com",
                checkedAt: t0))
        helper.startLog =
            "INFO:   Connected to gateway.\n"
            + "ERROR:  Could not authenticate to gateway. Please check the password, client certificate, etc.\n"
        let server = makeServer(allowConnect: true)
        let result = try await callTool(server, "connect", ["profile_id": "forti"])
        XCTAssertEqual(errorCode(result), "credentials_rejected")
        let text = try XCTUnwrap(((result["content"] as? [[String: Any]])?.first)?["text"] as? String)
        let error = try XCTUnwrap((try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])?["error"] as? [String: Any])
        let clock = try XCTUnwrap((error["failure"] as? [String: Any])?["clock"] as? [String: Any])
        XCTAssertEqual(clock["offset_seconds"] as? Int, -52)
        XCTAssertEqual(clock["source"] as? String, "gateway")
        XCTAssertEqual(serverClock.gatewayCalls.count, 1)

        let status = try await structured(server, "get_status", ["profile_id": "forti"])
        let failure = try XCTUnwrap((status["profiles"] as? [[String: Any]])?.first?["failure"] as? [String: Any])
        XCTAssertEqual((failure["clock"] as? [String: Any])?["offset_seconds"] as? Int, -52)
    }

    func testConnectAndDisconnect() async throws {
        try makeOpenVPN()
        let server = makeServer(allowConnect: true)

        let connected = try await structured(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(connected["state"] as? String, "connected")
        XCTAssertEqual(connected["ip"] as? String, "10.8.0.6")
        XCTAssertEqual(helper.starts.count, 1)
        XCTAssertEqual(appLaunches, 1)

        // Already connected: no second start.
        let again = try await structured(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(again["state"] as? String, "connected")
        XCTAssertEqual(helper.starts.count, 1)
        XCTAssertEqual(appLaunches, 1)

        let stopped = try await structured(server, "disconnect", ["profile_id": "acme"])
        XCTAssertEqual(stopped["state"] as? String, "disconnected")
        XCTAssertEqual(helper.stops, ["acme"])
    }

    /// A drop get_status finds in the default, read-only mode is only shown: no record, no reconnect.
    func testGetStatusOnlyReportsADrop() async throws {
        try await checkDropIsOnlyReported(by: "get_status", allowConnect: false)
    }

    /// The same for list_profiles, with connect allowed; a connect asked for afterwards works as usual.
    func testListProfilesOnlyReportsADrop() async throws {
        try await checkDropIsOnlyReported(by: "list_profiles", allowConnect: true)
    }

    /// A profile with auto-reconnect, connected by the app, drops while this server watches it through
    /// `tool`: it shows as disconnected, and this server neither records the drop nor schedules a
    /// reconnect. Both would happen in the refresh itself (`handleDrop` records, then sets `reconnecting`
    /// before it starts the attempt), so they are checked right after the call. With `allowConnect`, a
    /// connect afterwards works as usual.
    func checkDropIsOnlyReported(
        by tool: String, allowConnect: Bool,
        file: StaticString = #filePath, line: UInt = #line
    ) async throws {
        var p = try makeOpenVPN()
        p.autoReconnect = true
        try store.save(p)
        helper.simulateExternalStart(p.id, profileDir: store.dir(p.id).path, since: t0)
        let server = makeServer(allowConnect: allowConnect)
        let manager = server.tools.service.manager
        func shown() async throws -> [String: Any] {
            let result = try await structured(server, tool, file: file, line: line)
            let profiles = try XCTUnwrap(result["profiles"] as? [[String: Any]], file: file, line: line)
            return try XCTUnwrap(profiles.first { $0["id"] as? String == p.id }, file: file, line: line)
        }

        let before = try await shown()
        XCTAssertEqual(before["state"] as? String, "connected", file: file, line: line)
        let recorded = manager.activity(p.id)
        helper.simulateExit(p.id)
        let dropped = try await shown()
        XCTAssertEqual(dropped["state"] as? String, "disconnected", file: file, line: line)
        if tool == "get_status" {
            XCTAssertNil(dropped["failure"], "a drop is not a failed connect", file: file, line: line)
        }
        XCTAssertEqual(manager.activity(p.id), recorded, "no link_dropped", file: file, line: line)
        XCTAssertNil(manager.reconnecting[p.id], file: file, line: line)
        XCTAssertTrue(helper.starts.isEmpty, "\(helper.starts)", file: file, line: line)

        guard allowConnect else { return }
        let connected = try await structured(server, "connect", ["profile_id": p.id], file: file, line: line)
        XCTAssertEqual(connected["state"] as? String, "connected", file: file, line: line)
        XCTAssertEqual(helper.starts.count, 1, file: file, line: line)
    }

    /// A protected session this server started and another process (the app, a terminal) stopped: no
    /// decrypted secret of it stays behind. Only a connect that never asks (an automatic reconnect,
    /// which this server does not run) would read such a copy, so this one is made through the server's
    /// manager: after the reuse window it needs a confirmation instead of going ahead.
    func testAProtectedSessionStoppedElsewhereLeavesNoConfirmationBehind() async throws {
        let server = makeServer(allowConnect: true)
        let manager = server.tools.service.manager
        let plain = try makeOpenVPN()
        var p = plain
        p.requireAuth = .connect
        try await manager.vault.applyProtection(from: plain, to: p)
        try store.save(p)

        let connected = try await structured(server, "connect", ["profile_id": p.id])
        XCTAssertEqual(connected["state"] as? String, "connected")
        XCTAssertEqual(authenticator.calls, 1)
        try await ConnectionManager(store: store, helper: helper, clock: clock).withoutTheMachinesRoutes().disconnect(p.id)
        let status = try await structured(server, "get_status", ["profile_id": p.id])
        XCTAssertEqual((status["profiles"] as? [[String: Any]])?.first?["state"] as? String, "disconnected")

        clock.advance(Preferences().authReuseInterval + 1)
        do {
            try await manager.connect(p.id, interactive: false)
            XCTFail("connected with the secrets of the stopped session")
        } catch {
            XCTAssertEqual(error as? PTError, .confirmationRequired)
        }
        XCTAssertEqual(authenticator.calls, 1)
        XCTAssertEqual(helper.starts.count, 1)
    }

    /// Two connected tunnels that claim the same networks or names: the second connect goes ahead and says
    /// so in `warnings`; the result of any other call has none.
    func testConnectWarnsAboutOverlappingTunnels() async throws {
        let base = "client\nremote vpn.example.com 1194\nauth-user-pass\n"
        try makeOpenVPN("Work", config: base + "route 10.0.0.0 255.0.0.0\ndhcp-option DOMAIN-ROUTE example.com\n")
        try makeOpenVPN("Lab", config: base + "route 10.9.0.0 255.255.0.0\ndhcp-option DOMAIN-ROUTE Example.com\n")
        try makeOpenVPN("Apart", config: base + "route 172.16.0.0 255.240.0.0\n")
        let server = makeServer(allowConnect: true)

        let work = try await structured(server, "connect", ["profile_id": "work"])
        XCTAssertEqual(work["state"] as? String, "connected")
        XCTAssertNil(work["warnings"], "nothing else is connected")

        let apart = try await structured(server, "connect", ["profile_id": "apart"])
        XCTAssertEqual(apart["state"] as? String, "connected")
        XCTAssertNil(apart["warnings"])

        let lab = try await structured(server, "connect", ["profile_id": "lab"])
        XCTAssertEqual(lab["state"] as? String, "connected", "a warning, not a refusal")
        let warnings = try XCTUnwrap(lab["warnings"] as? [[String: Any]])
        XCTAssertEqual(warnings.count, 1)
        XCTAssertEqual(warnings[0]["kind"] as? String, "overlap")
        XCTAssertEqual(warnings[0]["with"] as? String, "work")
        XCTAssertEqual(warnings[0]["name"] as? String, "Work")
        XCTAssertEqual(warnings[0]["routes"] as? [String], ["10.9.0.0/16"])
        XCTAssertEqual(warnings[0]["domains"] as? [String], ["example.com"])
        XCTAssertNil(warnings[0]["all_traffic"])
        XCTAssertTrue(logs.contains { $0.contains("overlaps with work") }, "\(logs)")

        let status = try await structured(server, "get_status", ["profile_id": "lab"])
        let profiles = try XCTUnwrap(status["profiles"] as? [[String: Any]])
        XCTAssertNil(profiles.first?["warnings"], "only the result of a connect has them")

        // The schema says so, so clients know the field.
        let list = try await reply(server, request(9, "tools/list"))
        let tools = try XCTUnwrap((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        let connect = try XCTUnwrap(tools.first { $0["name"] as? String == "connect" })
        let output = try XCTUnwrap(connect["outputSchema"] as? [String: Any])
        let properties = try XCTUnwrap(output["properties"] as? [String: Any])
        let schema = try XCTUnwrap(properties["warnings"] as? [String: Any])
        XCTAssertEqual(schema["type"] as? String, "array")
        let item = try XCTUnwrap((schema["items"] as? [String: Any])?["properties"] as? [String: Any])
        XCTAssertEqual(Set(item.keys), ["kind", "with", "name", "routes", "domains", "all_traffic"])
        XCTAssertTrue((connect["description"] as? String ?? "").contains("warnings"))
    }

    /// A failed connect says why: the error carries a `failure` object, and `get_status` keeps it.
    func testAFailedConnectSaysWhy() async throws {
        try makeOpenVPN(otp: .totp)
        helper.openVPNStateLine = nil
        helper.startLog =
            "2026-10-25 09:41:01 Control Channel: TLSv1.3, cipher TLSv1.3 TLS_AES_256_GCM_SHA384\n"
            + "2026-10-25 09:41:02 AUTH: Received control message: AUTH_FAILED,not \(password)\n"
        let server = makeServer(allowConnect: true)
        let result = try await callTool(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(errorCode(result), "credentials_rejected")
        let text = try XCTUnwrap(((result["content"] as? [[String: Any]])?.first)?["text"] as? String)
        let error = try XCTUnwrap((try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])?["error"] as? [String: Any])
        let failure = try XCTUnwrap(error["failure"] as? [String: Any])
        XCTAssertEqual(failure["kind"] as? String, "auth_rejected")
        XCTAssertEqual(failure["reply"] as? String, "AUTH_FAILED,not <redacted>", "redacted like the log")
        XCTAssertFalse(text.contains(password))
        XCTAssertEqual(failure["credentials_sent"] as? Bool, true)
        XCTAssertEqual(failure["code_sent"] as? Bool, true)
        XCTAssertEqual(failure["code_seconds_left"] as? Int, 10)
        XCTAssertEqual(failure["at"] as? String, "2023-11-14T22:13:20Z")

        let status = try await structured(server, "get_status", ["profile_id": "acme"])
        let profile = try XCTUnwrap((status["profiles"] as? [[String: Any]])?.first)
        XCTAssertEqual((profile["failure"] as? [String: Any])?["kind"] as? String, "auth_rejected")
        XCTAssertEqual((profile["failure"] as? [String: Any])?["reply"] as? String, "AUTH_FAILED,not <redacted>")
        XCTAssertNotNil(profile["error"] as? String)

        // A server that does not answer: its own code, and nothing was sent.
        let list = await exchange(server, request(9, "tools/list"))
        let tools = try XCTUnwrap((list?["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        let statusSchema = try XCTUnwrap(tools.first { $0["name"] as? String == "get_status" }?["outputSchema"] as? [String: Any])
        let profileSchema = try XCTUnwrap(((statusSchema["properties"] as? [String: Any])?["profiles"] as? [String: Any])?["items"] as? [String: Any])
        let failureSchema = try XCTUnwrap((profileSchema["properties"] as? [String: Any])?["failure"] as? [String: Any])
        XCTAssertEqual(
            ((failureSchema["properties"] as? [String: Any])?["kind"] as? [String: Any])?["enum"] as? [String],
            ConnectionFailure.Kind.allCases.map(\.rawValue))
        helper.startLog = "2026-10-25 09:41:00 RESOLVE: Cannot resolve host address: vpn.example.com:1194 (Name or service not known)\n"
        let notFound = try await callTool(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(errorCode(notFound), "host_not_found")
    }

    func testConnectWithoutWaitingReturnsAtOnce() async throws {
        try makeOpenVPN()
        let server = makeServer(allowConnect: true)
        let result = try await structured(server, "connect", ["profile_id": "acme", "wait": false])
        XCTAssertNotEqual(result["state"] as? String, "disconnected")
        await server.drain()
        XCTAssertEqual(helper.starts.count, 1)
        XCTAssertEqual(appLaunches, 1)
    }

    func testConnectOpensTheAppOnce() async throws {
        let profile = try makeFortiForAppLaunch()
        let server = makeServer(allowConnect: true)
        _ = try await structured(server, "connect", ["profile_id": profile.id, "wait": false])
        await server.drain()
        XCTAssertEqual(helper.starts.count, 1)
        XCTAssertEqual(appLaunches, 1)

        let result = try await structured(server, "connect", ["profile_id": profile.id])
        XCTAssertEqual(result["state"] as? String, "connected")
        XCTAssertEqual(helper.starts.count, 1)
        XCTAssertEqual(appLaunches, 1)
    }

    func testConnectRespectsTheAppLaunchOptOut() async throws {
        let profile = try makeFortiForAppLaunch()
        let server = makeServer(allowConnect: true)
        let previous = ProcessInfo.processInfo.environment["PASSTUNNEL_NO_APP"]
        setenv("PASSTUNNEL_NO_APP", "1", 1)
        defer {
            if let previous { setenv("PASSTUNNEL_NO_APP", previous, 1) } else { unsetenv("PASSTUNNEL_NO_APP") }
        }

        let result = try await structured(server, "connect", ["profile_id": profile.id])
        XCTAssertEqual(result["state"] as? String, "connected")
        XCTAssertEqual(helper.starts.count, 1)
        XCTAssertEqual(appLaunches, 0)
    }

    func testProtectedProfileAsksOnTheMacAndReportsWhyItFailed() async throws {
        let server = makeServer(allowConnect: true)
        let manager = ConnectionManager(store: store, helper: helper, clock: clock, authenticator: authenticator).withoutTheMachinesRoutes()
        let plain = try makeOpenVPN()
        var p = plain
        p.requireAuth = .connect
        try await manager.vault.applyProtection(from: plain, to: p)
        try store.save(p)

        authenticator.results = [PTError.userConfirmationCancelled]
        let code = try await toolError(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(code, "auth_cancelled")
        XCTAssertEqual(authenticator.calls, 1)
        XCTAssertTrue(authenticator.reasons[0].contains("vpn.example.com"), "the prompt names the server")
        XCTAssertTrue(helper.starts.isEmpty)
        XCTAssertEqual(appLaunches, 0)

        let list = try await structured(server, "list_profiles")
        XCTAssertEqual(((list["profiles"] as? [[String: Any]])?.first)?["protected"] as? Bool, true)

        // Confirmed on the Mac: connects.
        let ok = try await structured(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(ok["state"] as? String, "connected")

        // --no-auth-prompt: refused without a prompt.
        let promptless = makeServer(allowConnect: true, authenticator: PromptlessAuthenticator(authenticator))
        _ = try await callTool(promptless, "disconnect", ["profile_id": "acme"])
        let calls = authenticator.calls
        let refused = try await toolError(promptless, "connect", ["profile_id": "acme"])
        XCTAssertEqual(refused, "auth_unavailable")
        XCTAssertEqual(authenticator.calls, calls)
    }

    func testProfilesThatAskEachTimeCannotBeConnected() async throws {
        var p = try makeOpenVPN()
        p.passwordMode = .ask
        try store.save(p)
        let server = makeServer(allowConnect: true)
        let code = try await toolError(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(code, "input_required")
        XCTAssertTrue(helper.starts.isEmpty)
        XCTAssertEqual(appLaunches, 0)
    }

    func testConnectTimeoutStopsTheAttempt() async throws {
        try makeOpenVPN()
        helper.openVPNStateLine = { "\(Int($0.timeIntervalSince1970)),WAIT,,,,,,," }
        let server = makeServer(allowConnect: true, clock: SystemClock())
        let started = Date()
        let result = try await callTool(server, "connect", ["profile_id": "acme", "timeout_seconds": 1])
        XCTAssertEqual(errorCode(result), "timeout")
        XCTAssertLessThan(Date().timeIntervalSince(started), 10)
        XCTAssertEqual(helper.stops, ["acme"], "the half-started connection is stopped")
    }

    /// Sends request 41, a connect of "acme" that stays in WAIT, and returns once the manager has the
    /// helper's reply to the start and polls the management socket. Seeing the start request is not
    /// enough: a cancel that arrives while the start is still in the helper is handled too, but with
    /// two stops (the cancelled call's disconnect, then the manager's stop of the session that came up
    /// meanwhile), so tests that count stops must not cancel before this point.
    func startConnectThatWaits(_ server: MCPServer) async {
        helper.openVPNStateLine = { "\(Int($0.timeIntervalSince1970)),WAIT,,,,,,," }
        let polled = expectation(description: "the connect polls the management socket")
        polled.assertForOverFulfill = false
        helper.onStateQuery = { _ in polled.fulfill() }
        server.receive(line(request(41, "tools/call", ["name": "connect", "arguments": ["profile_id": "acme", "timeout_seconds": 60]])))
        await fulfillment(of: [polled], timeout: 5)
        XCTAssertEqual(helper.starts.count, 1)
    }

    func testRequestsRunConcurrentlyAndCanBeCancelled() async throws {
        try makeOpenVPN()
        let server = makeServer(allowConnect: true, clock: SystemClock())
        await startConnectThatWaits(server)
        // A ping is answered while the connect waits.
        server.receive(line(request(42, "ping")))
        await waitUntil { self.sent.count == 1 }
        XCTAssertEqual((try JSONSerialization.jsonObject(with: sent[0]) as? [String: Any])?["id"] as? Int, 42)

        server.receive(line(["jsonrpc": "2.0", "method": "notifications/cancelled", "params": ["requestId": 41]]))
        await server.drain()
        XCTAssertEqual(sent.count, 1, "no response for the cancelled request")
        XCTAssertEqual(helper.stops, ["acme"])
    }

    /// An id still in flight cannot be reused: the second request is refused, the first one keeps
    /// its id (its cancel and its reply), and the id is free again once it has finished.
    func testDuplicateInFlightIDIsRefused() async throws {
        try makeOpenVPN()
        let server = makeServer(allowConnect: true, clock: SystemClock())
        await startConnectThatWaits(server)
        // Refused at once, in `receive`.
        server.receive(line(request(41, "ping")))
        XCTAssertEqual(sent.count, 1)
        let duplicate = try XCTUnwrap(try JSONSerialization.jsonObject(with: XCTUnwrap(sent.first)) as? [String: Any])
        XCTAssertEqual(rpcError(duplicate), -32600)
        XCTAssertEqual(duplicate["id"] as? Int, 41)

        server.receive(line(["jsonrpc": "2.0", "method": "notifications/cancelled", "params": ["requestId": 41]]))
        await server.drain()
        XCTAssertEqual(helper.stops, ["acme"], "the cancel reached the first request")
        XCTAssertEqual(sent.count, 1)
        let reused = await exchange(server, request(41, "ping"))
        XCTAssertNotNil(reused?["result"])
    }

    func testOversizedLineIsAParseError() async throws {
        let server = makeServer()
        server.receiveOversizedLine()
        let reply = try XCTUnwrap(try JSONSerialization.jsonObject(with: XCTUnwrap(sent.last)) as? [String: Any])
        XCTAssertEqual(rpcError(reply), -32700)
        XCTAssertNil(reply["id"])
        // The server keeps serving.
        let ping = await exchange(server, request(1, "ping"))
        XCTAssertNotNil(ping?["result"])
        XCTAssertEqual(MCPServer.maxLineBytes, 1 << 20)
    }

    func testLineReader() {
        var r = LineReader(maxBytes: 8)
        func text(_ s: String) -> LineReader.Line { .text(Data(s.utf8)) }
        XCTAssertEqual(r.feed(Array("abc\r\nde".utf8)), [text("abc")])
        XCTAssertEqual(r.feed(Array("f\n\n".utf8)), [text("def"), text("")])
        // Too long: skipped up to its newline, in one chunk or across several.
        XCTAssertEqual(r.feed(Array("0123456789\nok\n".utf8)), [.tooLong, text("ok")])
        XCTAssertEqual(r.feed(Array("01234".utf8)), [])
        XCTAssertEqual(r.feed(Array("56789".utf8)), [])
        XCTAssertEqual(r.feed(Array("abcdef\nnext".utf8)), [.tooLong])
        XCTAssertEqual(r.finish(), [text("next")])
        XCTAssertEqual(r.finish(), [])
        // Exactly the limit, with or without "\r".
        XCTAssertEqual(r.feed(Array("12345678\n12345678\r\n123456789\r\n".utf8)), [text("12345678"), text("12345678"), .tooLong])
        XCTAssertEqual(r.feed(Array("0123456789".utf8)), [])
        XCTAssertEqual(r.finish(), [.tooLong])
    }

    /// Some clients send optional arguments as null: the same as leaving them out.
    func testNullArgumentsAreAbsent() async throws {
        let p = try makeOpenVPN()
        try Data("one\ntwo\n".utf8).write(to: store.logURL(p.id))
        let server = makeServer(allowConnect: true)
        let status = try await structured(server, "get_status", ["profile_id": NSNull()])
        XCTAssertEqual((status["profiles"] as? [[String: Any]])?.count, 1)
        let logs = try await structured(server, "get_logs", ["profile_id": "acme", "lines": NSNull()])
        XCTAssertEqual(logs["lines"] as? [String], ["one", "two"])
        let connected = try await structured(server, "connect", ["profile_id": "acme", "wait": NSNull(), "timeout_seconds": NSNull()])
        XCTAssertEqual(connected["state"] as? String, "connected")
        let list = await exchange(server, request(9, "tools/call", ["name": "list_profiles", "arguments": NSNull()]))
        XCTAssertEqual((list?["result"] as? [String: Any])?["isError"] as? Bool, false)
        // A required one is still required.
        let missing = try await toolError(server, "get_logs", ["profile_id": NSNull()])
        XCTAssertEqual(missing, "invalid_argument")
    }

    /// The attempt seen under way (another process's) ends before this connect can follow it: this
    /// connect then gets the usual checks instead of starting unchecked.
    func testJoiningAnAttemptThatEndedRunsTheChecks() async throws {
        var p = try makeOpenVPN()
        p.passwordMode = .ask
        try store.save(p)
        helper.simulateExternalStart(p.id, profileDir: store.dir(p.id).path, since: t0)
        helper.setStateLine(p.id, "1700000000,AUTH,,,,,,,")
        helper.onStatus = { [helper] call in if call == 2 { helper!.simulateExit("acme") } }
        let server = makeServer(allowConnect: true)
        let code = try await toolError(server, "connect", ["profile_id": "acme"])
        XCTAssertEqual(code, "input_required")
        XCTAssertTrue(helper.starts.isEmpty)
        XCTAssertEqual(appLaunches, 0)
    }

    /// Another process starts the profile between this connect's checks and its start: this connect
    /// follows that session, so its timeout leaves it running.
    func testTimeoutLeavesASessionAnotherProcessStartedMeanwhile() async throws {
        let p = try makeOpenVPN()
        let dir = store.dir(p.id).path
        helper.onStatus = { [helper] call in
            guard call == 2 else { return }
            helper!.simulateExternalStart("acme", profileDir: dir, since: Date())
            helper!.setStateLine("acme", "1700000000,AUTH,,,,,,,")
        }
        let server = makeServer(allowConnect: true, clock: SystemClock())
        let code = try await toolError(server, "connect", ["profile_id": "acme", "timeout_seconds": 1])
        XCTAssertEqual(code, "timeout")
        XCTAssertTrue(helper.starts.isEmpty)
        XCTAssertTrue(helper.stops.isEmpty, "not this process's session")
        XCTAssertNotNil(helper.running["acme"])
        XCTAssertEqual(appLaunches, 1)
    }

    /// Screen lock and sleep end the reuse window (`passtunnel mcp` registers this, like the app).
    func testVaultExpiryForgetsConfirmationsOnLockAndSleep() async throws {
        let manager = ConnectionManager(
            store: store, helper: helper, clock: clock, preferences: { Preferences() },
            authenticator: authenticator
        ).withoutTheMachinesRoutes()
        let plain = try makeOpenVPN()
        var p = plain
        p.requireAuth = .connect
        try await manager.vault.applyProtection(from: plain, to: p)
        try store.save(p)

        let lock = NotificationCenter()
        let sleep = NotificationCenter()
        let sleepName = Notification.Name("test.willSleep")
        let expiry = VaultExpiry(vault: manager.vault, screenLock: lock, sleep: sleep, sleepNotification: sleepName)
        for (center, name) in [(lock, VaultExpiry.screenLockedNotification), (sleep, sleepName)] {
            try await manager.vault.unlock(p, for: .connect)
            XCTAssertFalse(manager.vault.needsPrompt(p, for: .connect), "within the reuse window")
            center.post(name: name, object: nil)
            await waitUntil { manager.vault.needsPrompt(p, for: .connect) }
        }
        XCTAssertEqual(authenticator.calls, 2)
        withExtendedLifetime(expiry) {}
    }

    /// A client may write all its requests and close stdin at once: each still gets its response.
    func testEndOfInputFinishesTheRequestsReceived() async throws {
        try makeOpenVPN()
        let server = makeServer(allowConnect: true)
        server.receive(line(request(1, "tools/call", ["name": "list_profiles"])))
        server.receive(line(request(2, "tools/call", ["name": "connect", "arguments": ["profile_id": "acme"]])))
        server.receive(line(request(3, "tools/call", ["name": "get_status"])))
        await server.drain()
        let ids = sent.compactMap { (try? JSONSerialization.jsonObject(with: $0) as? [String: Any])?["id"] as? Int }
        XCTAssertEqual(Set(ids), [1, 2, 3])
        XCTAssertTrue(helper.stops.isEmpty)
    }

    /// Every tool, every way: no password, TOTP secret or live code ever reaches the output, and
    /// everything sent is a JSON-RPC message (diagnostics go to the log only).
    func testNoSecretInAnyOutputAndOnlyProtocolMessages() async throws {
        let p = try makeOpenVPN(otp: .totp)
        try Data("Peer Connection Initiated\npassword: \(password)\n".utf8).write(to: store.logURL(p.id))
        let lookup = RouteLookup(
            resolve: { _ in [] },
            readRoute: { .init(network: IPNetwork.host($0), interface: "en0") })
        let server = makeServer(allowConnect: true, routeLookup: lookup)
        await exchange(
            server,
            [
                "jsonrpc": "2.0", "id": 0, "method": "initialize",
                "params": ["protocolVersion": "2025-11-25", "capabilities": [String: Any]()]
            ])
        await exchange(server, request(1, "tools/list"))
        for (name, args) in [
            ("list_profiles", [:]), ("get_status", [:]), ("get_status", ["profile_id": "acme"]),
            ("get_logs", ["profile_id": "acme", "lines": 500]), ("route_for", ["target": "203.0.113.10"]), ("diagnose", [:]),
            ("connect", ["profile_id": "acme"]), ("get_status", [:]),
            ("get_logs", ["profile_id": "acme", "source": "activity"]),
            ("disconnect", ["profile_id": "acme"])
        ] as [(String, [String: Any])] {
            let result = try await callTool(server, name, args)
            XCTAssertNotEqual(result["isError"] as? Bool, true, "\(name): \(result)")
        }
        XCTAssertEqual(helper.starts.count, 1)

        let secret = try TOTP.decodeSecret(totpSecret)
        var codes: Set<String> = []
        for date in [t0, Date()] {
            for offset in -2...2 {
                codes.insert(TOTP.code(secret: secret, params: p.totp, at: date.addingTimeInterval(Double(offset * 30))))
            }
        }
        for data in sent {
            let text = String(decoding: data, as: UTF8.self)
            XCTAssertFalse(text.contains("\n"), "one message per line")
            XCTAssertFalse(text.contains(password))
            XCTAssertFalse(text.contains(totpSecret))
            for code in codes { XCTAssertFalse(text.contains(code), "live code \(code) in \(text)") }
            let object = try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
            XCTAssertEqual(object["jsonrpc"] as? String, "2.0")
            XCTAssertTrue(object["result"] != nil || object["error"] != nil)
        }
        XCTAssertFalse(logs.joined().contains(password))
    }
}
