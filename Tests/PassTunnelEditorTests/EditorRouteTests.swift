import Foundation
import PassTunnelCore
import PassTunnelKit
import PassTunnelVPNConfig
import XCTest

@testable import PassTunnel

final class EditorRouteTests: XCTestCase {
    @MainActor func testRouteLinesWhenClearedAndBetweenEntries() {
        XCTAssertEqual(EditorModel.routeLines(""), [])
        XCTAssertEqual(EditorModel.routeLines(" \t\r\n\n"), [])

        let lines = EditorModel.routeLines("10.0.0.0/8\r\n\r\ninvalid")
        XCTAssertEqual(lines, ["10.0.0.0/8", "", "invalid"])
        XCTAssertThrowsError(try RouteEntry.parseList(lines, outside: false, ignoreBlankLines: true)) {
            XCTAssertEqual($0 as? RouteEntry.ListError, .invalid(line: 3))
        }
    }

    @MainActor func testSaveOmitsBlankRouteEntries() throws {
        let serviceKey = "PASSTUNNEL_KEYCHAIN_SERVICE"
        let previousService = ProcessInfo.processInfo.environment[serviceKey]
        let service = previousService?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let needsTestService = service.isEmpty || service == "PassTunnel"
        if needsTestService { setenv(serviceKey, "PassTunnelEditorTests-\(UUID().uuidString)", 1) }
        defer {
            if needsTestService {
                if let previousService { setenv(serviceKey, previousService, 1) } else { unsetenv(serviceKey) }
            }
        }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let config = root.appendingPathComponent("acme.ovpn")
        try Data("client\nremote vpn.example.com 1194\n".utf8).write(to: config)
        let store = ProfileStore(paths: AppPaths(root: root.appendingPathComponent("profiles")))
        var profile = Profile(id: "acme", name: "Acme", type: .openvpn)
        profile.passwordMode = .none
        profile.bypassRoutes = ["203.0.113.0/24"]
        try store.save(profile)
        try store.setOVPN(profile.id, from: config)

        let model = EditorModel(profileID: profile.id, newType: nil, store: store, vault: SecretVault())
        model.draft.vpnRoutes = EditorModel.routeLines("\n10.0.0.0/8\n \n2001:db8::/32\n")
        model.draft.bypassRoutes = EditorModel.routeLines(" \n\t")

        let id = try XCTUnwrap(model.save(), String(describing: model.errors))
        let saved = try store.get(id)
        XCTAssertEqual(saved.vpnRoutes, ["10.0.0.0/8", "2001:db8::/32"])
        XCTAssertEqual(saved.bypassRoutes, [])
    }
}
