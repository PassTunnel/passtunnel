import PassTunnelVPNConfig
import XCTest

@testable import PassTunnelCLI
@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared

@MainActor
final class RouteLookupTests: CoreTestCase {
    func testValidationAndNetworkAddress() async throws {
        let lookup = RouteLookup(
            resolve: { _ in
                XCTFail("Numeric and invalid targets skip DNS"); return []
            },
            readRoute: { address in
                XCTAssertEqual(address.description, "10.0.0.0")
                return .init(network: IPNetwork("10.0.0.0/8")!, interface: "en0")
            },
            resolverSlots: ResolverSlots(capacity: 1))
        let report = try await lookup.lookup("10.1.2.3/8") { [] }
        XCTAssertEqual(report.target, "10.1.2.3/8")
        XCTAssertEqual(report.addresses.map(\.address), ["10.0.0.0"])
        XCTAssertEqual(report.addresses.first?.via, .outside)
        for value in [
            "", "10.0.0.0/0", "--inet6", "203.0.113.10;route", "203.0.113.10 10.1.2.3", "https://vpn.example.com",
            String(repeating: " ", count: 253) + "10.1.2.3"
        ] {
            do {
                _ = try await lookup.lookup(value) {
                    XCTFail("Validation precedes profile reads"); return []
                }
                XCTFail("Accepted invalid target")
            } catch {
                XCTAssertEqual(AutomationErrorCode.of(error), .invalidArgument)
            }
        }
    }

    func testResolutionTimeoutAndFailure() async throws {
        let releaseWorker = DispatchSemaphore(value: 0)
        let workerFinished = expectation(description: "The timed-out resolver exits after release")
        let timeout = RouteLookup(
            resolve: { _ in
                defer { workerFinished.fulfill() }
                releaseWorker.wait()
                return [IPAddress("203.0.113.10")!]
            },
            readRoute: { _ in
                XCTFail("A timed-out address must not be routed"); return nil
            },
            resolverSlots: ResolverSlots(capacity: 1))
        let timedOut: RouteReport
        do {
            defer { releaseWorker.signal() }
            timedOut = try await timeout.lookup("vpn.example.com") {
                XCTFail("No addresses to classify"); return []
            }
        }
        await fulfillment(of: [workerFinished], timeout: 10)
        XCTAssertEqual(timedOut.resolveError, .timeout)
        XCTAssertTrue(timedOut.addresses.isEmpty)
        let failed = RouteLookup(
            resolve: { _ in [] },
            readRoute: { _ in
                XCTFail("A failed address must not be routed"); return nil
            },
            resolverSlots: ResolverSlots(capacity: 1))
        let failure = try await failed.lookup("vpn.example.com") { [] }
        XCTAssertEqual(failure.resolveError, .failed)
        XCTAssertTrue(failure.addresses.isEmpty)
    }

    func testResolutionKeepsEightUniqueAddressesInOrder() async throws {
        let unique = ["2001:db8::1", "10.1.2.3"] + (1...9).map { "203.0.113.\($0)" }
        let values = Array(repeating: unique[0], count: 9) + unique.dropFirst()
        let lookup = RouteLookup(
            resolve: { name in
                XCTAssertEqual(name, "vpn.example.com")
                return values.compactMap(IPAddress.init)
            },
            readRoute: { .init(network: IPNetwork.host($0), interface: "en0") },
            resolverSlots: ResolverSlots(capacity: 1))
        let report = try await lookup.lookup("VPN.Example.COM") { [] }
        XCTAssertNil(report.resolveError)
        XCTAssertEqual(report.addresses.map(\.address), Array(unique.prefix(8)))
        XCTAssertTrue(report.addresses.allSatisfy { $0.via == .outside && $0.profileID == nil })
    }

    func testSaturatedResolverRefusesAndRecovers() async throws {
        let workersStarted = expectation(description: "Both resolver workers hold slots")
        workersStarted.expectedFulfillmentCount = 2
        let workersFinished = expectation(description: "Both held resolvers exit after release")
        workersFinished.expectedFulfillmentCount = 2
        let releaseWorkers = DispatchSemaphore(value: 0)
        let lookup = RouteLookup(
            resolve: { name in
                if name.hasPrefix("held") {
                    defer { workersFinished.fulfill() }
                    workersStarted.fulfill()
                    releaseWorkers.wait()
                } else if name == "refused.example.com" {
                    XCTFail("A saturated lookup must return without calling the resolver")
                }
                return [IPAddress("203.0.113.10")!]
            },
            readRoute: { .init(network: IPNetwork.host($0), interface: "en0") },
            resolverSlots: ResolverSlots(capacity: 2))
        do {
            defer {
                releaseWorkers.signal()
                releaseWorkers.signal()
            }
            async let first = lookup.lookup("held1.example.com") { [] }
            async let second = lookup.lookup("held2.example.com") { [] }
            await fulfillment(of: [workersStarted], timeout: 10)
            let refused = try await lookup.lookup("refused.example.com") { [] }
            XCTAssertEqual(refused.resolveError, .timeout)
            XCTAssertTrue(refused.addresses.isEmpty)
            let held = try await [first, second]
            for report in held { XCTAssertEqual(report.resolveError, .timeout) }
        }
        await fulfillment(of: [workersFinished], timeout: 10)
        let recoveryDeadline = DispatchTime.now() + 5
        while DispatchTime.now() < recoveryDeadline {
            let report = try await lookup.lookup("next.example.com") { [] }
            if report.addresses.first?.address == "203.0.113.10" { return }
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        XCTFail("Completed resolver calls did not release their slots")
    }

    func testMissingRouteKeepsOtherAddressesAndOmitsRouteFields() async throws {
        let lookup = RouteLookup(
            resolve: { _ in ["203.0.113.10", "2001:db8::1"].compactMap(IPAddress.init) },
            readRoute: { address in
                address.family == .ipv4 ? .init(network: IPNetwork.host(address), interface: "en0") : nil
            },
            resolverSlots: ResolverSlots(capacity: 1))
        let report = try await lookup.lookup("vpn.example.com") { [] }
        XCTAssertEqual(report.addresses.map(\.address), ["203.0.113.10", "2001:db8::1"])
        XCTAssertEqual(report.addresses.map(\.via), [.outside, .none])
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: AutomationJSON.encoder().encode(report)) as? [String: Any])
        let addresses = try XCTUnwrap(json["addresses"] as? [[String: Any]])
        XCTAssertEqual(addresses.last as? [String: String], ["address": "2001:db8::1", "via": "none"])
    }

    func testTunnelOutsideAndBypassMatches() async throws {
        let lookup = RouteLookup(
            resolve: { name in
                switch name {
                case "vpn.example.com":
                    return ["10.1.2.3", "203.0.113.10", "203.0.113.20", "203.0.113.30", "2001:db8::1"].compactMap(IPAddress.init)
                case "intranet.example.com": return [IPAddress("203.0.113.20")!]
                default: return []
                }
            },
            readRoute: { address in
                let interface = address.description == "10.1.2.3" ? "utun4" : (address.family == .ipv4 ? "en0" : "utun9")
                return .init(network: IPNetwork.host(address), interface: interface)
            },
            resolverSlots: ResolverSlots(capacity: 8))
        let report = try await lookup.lookup("vpn.example.com") {
            [
                .init(
                    id: "acme", name: "Acme VPN", interface: "utun4",
                    bypassEntries: ["10.1.2.3", "203.0.113.10/32"].compactMap(RouteEntry.parse)),
                .init(
                    id: "other", name: "Other VPN", interface: "utun5",
                    bypassEntries: ["intranet.example.com"].compactMap(RouteEntry.parse))
            ]
        }
        XCTAssertEqual(report.addresses.map(\.via), [.tunnel, .outside, .outside, .outside, .tunnel])
        XCTAssertEqual(report.addresses.map(\.profileID), ["acme", nil, nil, nil, nil])
        XCTAssertEqual(report.addresses.map(\.profileName), ["Acme VPN", nil, nil, nil, nil])
        XCTAssertEqual(report.addresses.map(\.bypassEntry), [nil, "203.0.113.10", "intranet.example.com", nil, nil])
        XCTAssertEqual(report.addresses.map(\.bypassProfileID), [nil, "acme", "other", nil, nil])
        let disconnected = try await lookup.lookup("10.1.2.3") { [] }
        XCTAssertEqual(disconnected.addresses.first?.via, .tunnel)
        XCTAssertNil(disconnected.addresses.first?.profileID)
    }

    func testBypassNamesHaveASeparateConcurrentDeadlineAndLimit() async throws {
        let slowStarted = DispatchSemaphore(value: 0)
        let releaseSlow = DispatchSemaphore(value: 0)
        let workersFinished = expectation(description: "Both bypass resolvers exit")
        workersFinished.expectedFulfillmentCount = 2
        let resolveTimeout: TimeInterval = 3
        let values = ["203.0.113.10", "203.0.113.20", "203.0.113.30"].compactMap(IPAddress.init)
        let lookup = RouteLookup(
            resolve: { name in
                switch name {
                case "target.example.com": return values
                case "slow.example.com":
                    defer { workersFinished.fulfill() }
                    slowStarted.signal()
                    releaseSlow.wait()
                    return [values[1]]
                case "match.example.com":
                    defer { workersFinished.fulfill() }
                    guard slowStarted.wait(timeout: .now() + 10) == .success else {
                        XCTFail("Bypass lookups did not run concurrently")
                        return []
                    }
                    return [values[0]]
                case "skipped.example.com":
                    XCTFail("A ninth bypass name was resolved")
                    return [values[2]]
                default: return []
                }
            },
            readRoute: { .init(network: IPNetwork.host($0), interface: "en0") },
            resolveTimeout: resolveTimeout,
            resolverSlots: ResolverSlots(capacity: 8))
        let report: RouteReport
        do {
            defer { releaseSlow.signal() }
            report = try await lookup.lookup("target.example.com") {
                // Let the target's deadline pass before bypass resolution begins.
                try? await Task.sleep(for: .seconds(resolveTimeout))
                let names =
                    ["slow.example.com", "match.example.com", "match.example.com"]
                    + (1...6).map { "bypass\($0).example.com" } + ["skipped.example.com"]
                return [.init(id: "acme", name: "Acme", interface: "utun4", bypassEntries: names.compactMap(RouteEntry.parse))]
            }
        }
        await fulfillment(of: [workersFinished], timeout: 10)
        XCTAssertEqual(report.addresses.map(\.bypassEntry), ["match.example.com", nil, nil])
        XCTAssertEqual(report.addresses.map(\.bypassProfileID), ["acme", nil, nil])
    }

    func testServiceUsesReadOnlyConnectedSessionSnapshot() async throws {
        final class StatusHelper: HelperClienting {
            var requests: [HelperRequest] = []
            func perform(_ request: HelperRequest, timeout: TimeInterval?) async throws -> HelperResponse {
                requests.append(request)
                return .success(running: ["acme": 1234, "lab": 5678], tunnels: ["lab": TunnelStatus(state: .up, interface: "utun5")])
            }
        }

        var profile = Profile(id: "acme", name: "Acme", type: .openvpn)
        profile.bypassRoutes = ["203.0.113.0/24"]
        profile.sessionLimitMin = 1
        try store.save(profile)
        let log =
            "Opened utun device utun4\nInitialization Sequence Completed\n"
            + String(repeating: "Earlier session line\n", count: 4_096)
            + "SIGUSR1[soft,ping-restart] received, process restarting\n"
            + "Opened utun device utun6\nInitialization Sequence Completed\n"
        try Data(log.utf8).write(to: store.logURL(profile.id))
        try store.save(Profile(id: "lab", name: "Lab", type: .anyconnect))
        let helper = StatusHelper()
        let manager = ConnectionManager(store: store, helper: helper).withoutTheMachinesRoutes()
        let lookup = RouteLookup(
            resolve: { _ in ["10.1.2.3", "203.0.113.10", "2001:db8::1"].compactMap(IPAddress.init) },
            readRoute: { address in
                let interface = address.description == "10.1.2.3" ? "utun6" : (address.family == .ipv4 ? "en0" : "utun5")
                return .init(network: IPNetwork.host(address), interface: interface)
            },
            resolverSlots: ResolverSlots(capacity: 1))
        let service = AutomationService(store: store, manager: manager, routeLookup: lookup)
        let report = try await service.route(for: "intranet.example.com")
        XCTAssertEqual(report.addresses.map(\.profileID), ["acme", nil, "lab"])
        XCTAssertEqual(report.addresses.map(\.bypassEntry), [nil, "203.0.113.0/24", nil])
        XCTAssertEqual(report.addresses.map(\.bypassProfileID), [nil, "acme", nil])
        XCTAssertEqual(helper.requests, [.status])
        XCTAssertFalse(manager.state(profile.id).isActive)
    }

    func testMacRouteParser() throws {
        let target = IPAddress("203.0.113.10")!
        let normal = """
              route to: 203.0.113.10
            destination: 203.0.113.0
                   mask: 255.255.255.0
                gateway: 192.168.1.1
              interface: en0
                  flags: <UP,GATEWAY,DONE,STATIC>
            """
        let network = try XCTUnwrap(KernelRouteLookup.parseMac(normal, target: target))
        XCTAssertEqual(network.network.description, "203.0.113.0/24")
        XCTAssertEqual(network.interface, "en0")
        XCTAssertEqual(network.gateway, "192.168.1.1")
        let fallback = try XCTUnwrap(KernelRouteLookup.parseMac("destination: default\nmask: default\ninterface: en0", target: target))
        XCTAssertEqual(fallback.network.description, "0.0.0.0/0")
        XCTAssertNil(fallback.gateway)
        let half = try XCTUnwrap(
            KernelRouteLookup.parseMac("destination: default\nmask: 128.0.0.0\ninterface: utun4", target: IPAddress("10.1.2.3")!))
        XCTAssertEqual(half.network.description, "0.0.0.0/1")
        let v6 = try XCTUnwrap(
            KernelRouteLookup.parseMac(
                "destination: 2001:db8::\nmask: ffff:ffff::\ngateway: fe80::1%utun4\ninterface: utun4", target: IPAddress("2001:db8::1")!))
        XCTAssertEqual(v6.network.description, "2001:db8::/32")
        XCTAssertEqual(v6.gateway, "fe80::1%utun4")
        let host = try XCTUnwrap(KernelRouteLookup.parseMac("destination: 203.0.113.10\ninterface: utun4", target: target))
        XCTAssertEqual(host.network.description, "203.0.113.10/32")
        XCTAssertNil(KernelRouteLookup.parseMac("route to: 203.0.113.10", target: target))
        XCTAssertNil(KernelRouteLookup.parseMac(normal.replacingOccurrences(of: "255.255.255.0", with: "255.0.255.0"), target: target))
    }

    func testLinuxRouteParser() throws {
        let resolved = Data(#"[{"dst":"203.0.113.10","gateway":"192.168.1.1","dev":"en0","prefsrc":"192.168.1.20","flags":[]}]"#.utf8)
        let matched = Data(#"[{"dst":"203.0.113.0/24","nexthops":[{"gateway":"192.168.1.1","dev":"en0","weight":1}]}]"#.utf8)
        let target = IPAddress("203.0.113.10")!
        let result = try XCTUnwrap(KernelRouteLookup.parseLinux(resolved: resolved, matched: matched, target: target))
        XCTAssertEqual(result.network.description, "203.0.113.0/24")
        XCTAssertEqual(result.interface, "en0")
        XCTAssertEqual(result.gateway, "192.168.1.1")
        XCTAssertNil(KernelRouteLookup.parseLinux(resolved: resolved, matched: Data("[]".utf8), target: target))
    }

    #if os(macOS)
    func testMacRouteCommandUsesNumericFixedArguments() throws {
        struct Runner: ToolRunning {
            func run(_ path: String, _ arguments: [String], environment: [String: String], input: Data, timeout: TimeInterval) throws
                -> ToolOutput
            {
                XCTAssertEqual(path, "/sbin/route")
                XCTAssertEqual(arguments, ["-n", "get", "-inet6", "2001:db8::1"])
                XCTAssertTrue(input.isEmpty)
                return ToolOutput(status: 0, output: Data("destination: 2001:db8::1\ninterface: utun4".utf8), errorOutput: Data())
            }
        }
        let result = try XCTUnwrap(KernelRouteLookup.get(IPAddress("2001:db8::1")!, runner: Runner()))
        XCTAssertEqual(result.network.description, "2001:db8::1/128")
    }

    func testKernelToolLaunchFailureIsInternal() throws {
        struct UnavailableRunner: ToolRunning {
            func run(_ path: String, _ arguments: [String], environment: [String: String], input: Data, timeout: TimeInterval) throws
                -> ToolOutput
            {
                throw PTError.fileError(path)
            }
        }
        XCTAssertThrowsError(try KernelRouteLookup.get(IPAddress("2001:db8::1")!, runner: UnavailableRunner())) {
            XCTAssertEqual(AutomationErrorCode.of($0), .internal)
        }
    }
    #endif

    func testCLIJSONAndInvalidExitCode() async throws {
        let helper = FakeHelper()
        let manager = ConnectionManager(store: store, helper: helper).withoutTheMachinesRoutes()
        let lookup = RouteLookup(
            resolve: { _ in [] },
            readRoute: { address in
                address.family == .ipv4 ? .init(network: IPNetwork("0.0.0.0/0")!, interface: "en0", gateway: "192.168.1.1") : nil
            },
            resolverSlots: ResolverSlots(capacity: 1))
        let runner = CLIRunner(manager: manager, announceChanges: { XCTFail("No profile changes") }, routeLookup: lookup)
        let (code, result) = try await runJSON(["route", "203.0.113.10", "--json"], with: runner)
        XCTAssertEqual(code, AutomationExit.ok)
        let expected: [String: Any] = [
            "target": "203.0.113.10",
            "addresses": [
                [
                    "address": "203.0.113.10", "via": "outside", "interface": "en0", "gateway": "192.168.1.1",
                    "route": ["destination": "0.0.0.0", "prefix_length": 0]
                ]
            ]
        ]
        XCTAssertEqual(result as? NSDictionary, expected as NSDictionary)
        let (humanCode, human) = try await runOutput(["route", "2001:db8::1"], with: runner)
        XCTAssertEqual(humanCode, AutomationExit.ok)
        XCTAssertEqual(String(decoding: human, as: UTF8.self), "2001:db8::1 → no route\n")
        let (badCode, bad) = try await runJSON(["route", "203.0.113.10;", "--json"], with: runner)
        XCTAssertEqual(badCode, AutomationExit.usage)
        XCTAssertEqual(((bad as? [String: Any])?["error"] as? [String: Any])?["code"] as? String, "invalid_argument")
    }

    func testCLIProfileRouteFields() async throws {
        var openVPN = Profile(id: "acme", name: "Acme", type: .openvpn)
        openVPN.setRoutes = false
        openVPN.vpnRoutes = ["10.1.2.3/8", "Intranet.Example.COM"]
        openVPN.bypassRoutes = ["203.0.113.10/24"]
        try store.save(openVPN)
        try store.save(Profile(id: "lab", name: "Lab", type: .forti))
        let runner = CLIRunner(announceChanges: { XCTFail("No profile changes") })
        let (listCode, list) = try await runJSON(["list", "--json"], with: runner)
        XCTAssertEqual(listCode, AutomationExit.ok)
        let profiles = try XCTUnwrap(list as? [[String: Any]])
        XCTAssertEqual(profiles.map { $0["id"] as? String }, ["acme", "lab"])
        assertRouteSettings(profiles[0])
        for key in ["set_routes", "vpn_routes", "bypass_routes"] { XCTAssertNil(profiles[1][key]) }
        let (showCode, show) = try await runJSON(["show", "acme", "--json"], with: runner)
        XCTAssertEqual(showCode, AutomationExit.ok)
        assertRouteSettings(try XCTUnwrap((show as? [String: Any])?["profile"] as? [String: Any]))
    }

    func testRouteInHelpAndCompletions() {
        XCTAssertTrue(CLIHelp.usage(for: nil).contains("passtunnel route TARGET [--json]"))
        for shell in CLICommand.Shell.allCases {
            let script = CLICompletions.script(for: shell)
            XCTAssertTrue(script.contains("route"), "\(shell)")
            switch shell {
            case .zsh: XCTAssertTrue(script.contains("list|route|version) _arguments '--json'"))
            case .bash: XCTAssertTrue(script.contains(#"route) COMPREPLY=($(compgen -W "--json""#))
            case .fish: XCTAssertTrue(script.contains("log route diagnose"))
            }
        }
    }

    private func assertRouteSettings(_ profile: [String: Any], file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertEqual(profile["set_routes"] as? Bool, false, file: file, line: line)
        XCTAssertEqual(profile["vpn_routes"] as? [String], ["10.0.0.0/8", "intranet.example.com"], file: file, line: line)
        XCTAssertEqual(profile["bypass_routes"] as? [String], ["203.0.113.0/24"], file: file, line: line)
    }

    private func runJSON(_ args: [String], with runner: CLIRunner) async throws -> (Int32, Any) {
        let (code, output) = try await runOutput(args, with: runner)
        return (code, try JSONSerialization.jsonObject(with: output))
    }

    private func runOutput(_ args: [String], with runner: CLIRunner) async throws -> (Int32, Data) {
        let command = try CLICommand.parse(args)
        let file = try write("", name: "stdout-\(UUID().uuidString)")
        let handle = try FileHandle(forWritingTo: file)
        let saved = dup(STDOUT_FILENO)
        dup2(handle.fileDescriptor, STDOUT_FILENO)
        let code = await runner.run(command)
        dup2(saved, STDOUT_FILENO)
        close(saved)
        try handle.close()
        return (code, try Data(contentsOf: file))
    }
}
