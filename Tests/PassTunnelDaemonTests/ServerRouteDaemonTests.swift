import Foundation
import XCTest

@testable import PassTunnelDaemon
@testable import PassTunnelShared

/// passtunneld and a host route to a profile's server left behind on another network (#325): it keeps the server an
/// openconnect tunnel came up through (`ServerLedger`), removes such a route under the helper's checks
/// (`HelperCore.removeServerRoute`) with `ip route del` naming the gateway and the device, and keeps the ledger when it
/// starts again. The routing table is the fake's (`FakeLinuxSystem`); nothing touches the real one.
extension OpenConnectDaemonTests {
    static let leftRoute = KernelRoute(network: IPNetwork("192.0.2.10/32")!, gateway: IPAddress("192.168.1.1"), interface: "eth0")

    func makeRouteDaemon(resolve: @escaping (String) -> [IPAddress] = { _ in [] }) throws -> Daemon {
        let system = self.system
        return try makeOpenConnectDaemon { options in
            options.routeSystem = { _ in system }
            options.resolve = resolve
        }
    }

    func removal(_ address: String = "192.0.2.10", id: String = "acme") -> HelperRequest {
        .removeServerRoute(ServerRouteRemoval(profileID: id, profileDir: profileDir(id), address: address))
    }

    /// A Cisco AnyConnect tunnel to 192.0.2.10 comes up: its address is kept for the profile. Once the session ended,
    /// a route to that address left behind through a router of another network is removed, although the profile's
    /// files name another server and nothing resolves to it.
    func testTheServerOfAnUpTunnelIsKeptAndItsRouteRemoved() throws {
        let daemon = try makeRouteDaemon()
        let started = try response(daemon.socketPath, .startOpenConnect(request()))
        XCTAssertTrue(started.ok, started.error ?? "")
        let ledger = ServerLedger.path(runRoot: runRoot, uid: me, profileID: "acme")
        XCTAssertFalse(FileManager.default.fileExists(atPath: ledger), "not before the tunnel is up")
        let journal = try OpenConnectJournal.create(runDir: runDir, interface: "tun0")
        try journal.append(.status(.up))
        XCTAssertTrue(eventually { (try? String(contentsOfFile: ledger, encoding: .utf8)) == "192.0.2.10\n" })

        system.table.append(Self.leftRoute)
        let running = try response(daemon.socketPath, removal())
        XCTAssertFalse(running.ok)
        XCTAssertEqual(running.error, HelperCore.ServerRouteRefusal.sessionRunning.description)

        XCTAssertTrue(try response(daemon.socketPath, .stop(profileID: "acme")).ok)
        XCTAssertTrue(eventually { (try? self.response(daemon.socketPath, .status).running) == [:] })
        let removed = try response(daemon.socketPath, removal())
        XCTAssertTrue(removed.ok, removed.error ?? "")
        XCTAssertEqual(removed.serverRoute, ServerRoute(address: "192.0.2.10", gateway: "192.168.1.1", interface: "eth0"))
        XCTAssertEqual(system.log.last, "/usr/sbin/ip -4 route del 192.0.2.10/32 via 192.168.1.1 dev eth0")
        XCTAssertFalse(system.table.contains(Self.leftRoute))
        XCTAssertTrue(try response(daemon.socketPath, removal()).ok, "nothing left to remove")
    }

    /// An OpenVPN profile's server by its name, a refusal for another address (with its code), the default route never.
    func testAnOpenVPNProfilesServer() throws {
        let daemon = try makeRouteDaemon { $0 == "vpn.example.com" ? [IPAddress("192.0.2.10")!] : [] }
        system.table.append(Self.leftRoute)
        system.table.append(KernelRoute(network: IPNetwork("198.51.100.7/32")!, gateway: IPAddress("192.168.1.1"), interface: "eth0"))
        let other = try response(daemon.socketPath, removal("198.51.100.7"))
        XCTAssertFalse(other.ok)
        XCTAssertEqual(other.errorCode, HelperResponse.ErrorCode.notTheServer)
        XCTAssertEqual(try response(daemon.socketPath, removal("0.0.0.0")).error, HelperCore.ServerRouteRefusal.invalidAddress.description)
        XCTAssertEqual(system.log, [])
        let removed = try response(daemon.socketPath, removal())
        XCTAssertEqual(removed.serverRoute?.address, "192.0.2.10", removed.error ?? "")
        XCTAssertEqual(system.log, ["/usr/sbin/ip -4 route del 192.0.2.10/32 via 192.168.1.1 dev eth0"])
    }

    /// Someone outside the group `passtunnel` may not ask.
    func testOnlyThoseWhoMayStartMayAsk() throws {
        let daemon = try makeRouteDaemon { _ in [IPAddress("192.0.2.10")!] }
        system.table.append(Self.leftRoute)
        caller.uid = stranger
        let refused = try response(daemon.socketPath, removal())
        XCTAssertFalse(refused.ok)
        XCTAssertTrue(system.table.contains(Self.leftRoute))
    }

    /// The ledger outlives a restart of the daemon (a killed session's route outlives it too); the next boot's run root
    /// starts without it.
    func testTheLedgerOutlivesARestart() throws {
        try ServerLedger.record(IPAddress("192.0.2.10")!, runRoot: runRoot, uid: me, profileID: "acme")
        _ = try makeRouteDaemon()
        XCTAssertEqual(ServerLedger.addresses(runRoot: runRoot, uid: me, profileID: "acme"), [IPAddress("192.0.2.10")!])
    }
}
