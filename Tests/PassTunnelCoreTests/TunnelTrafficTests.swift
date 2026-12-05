import Foundation
import XCTest

@testable import PassTunnelCore

final class TunnelTrafficTests: CoreTestCase {
    func testFormatMatchesByteCountFormatter() {
        let formatter = ByteCountFormatter()
        formatter.countStyle = .file
        formatter.allowsNonnumericFormatting = false
        for bytes: Int64 in [0, 276_000, 8_400_000] {
            XCTAssertEqual(TunnelTraffic.format(bytes), formatter.string(fromByteCount: bytes))
        }
        XCTAssertFalse(TunnelTraffic.format(0).contains("Zero"))
        XCTAssertEqual(TunnelTraffic.format(-5), TunnelTraffic.format(0))
    }

    func testFormatOfHugeCountsDoesNotGoNegative() {
        XCTAssertFalse(TunnelTraffic(sent: .max, received: 0).text.contains("-"))
    }

    func testTextAndSpoken() throws {
        let traffic = TunnelTraffic(sent: 276_000, received: 481_000)
        let sent = TunnelTraffic.format(276_000)
        let received = TunnelTraffic.format(481_000)
        XCTAssertEqual(traffic.text, "↑ \(sent) ↓ \(received)")

        let spoken = traffic.spoken
        let sentRange = try XCTUnwrap(spoken.range(of: sent))
        let receivedRange = try XCTUnwrap(spoken.range(of: received))
        XCTAssertLessThan(sentRange.lowerBound, receivedRange.lowerBound)
    }

    #if os(macOS)
    func testInterfaceTrafficOfLoopback() throws {
        let traffic = try XCTUnwrap(ConnectionManager.interfaceTraffic("lo0"))
        XCTAssertGreaterThanOrEqual(traffic.sent, 0)
        XCTAssertGreaterThanOrEqual(traffic.received, 0)
    }
    #endif

    func testInterfaceTrafficOfMissingInterface() {
        XCTAssertNil(ConnectionManager.interfaceTraffic("utun9999"))
        XCTAssertNil(ConnectionManager.interfaceTraffic(""))
    }

    @MainActor
    func testNoTrafficWhenDisconnected() async throws {
        let store = self.store
        let profile = try store.create(name: "example.com", type: .openvpn)
        let manager = ConnectionManager(store: store, helper: FakeHelper())
        XCTAssertNil(manager.tunnelTraffic(for: profile))
    }
}
