import PassTunnelCore
import PassTunnelKit
import XCTest

@testable import PassTunnel

final class SidebarGroupTests: XCTestCase {
    @MainActor private func withModel(_ test: @MainActor (AppModel, ProfileStore) async throws -> Void) async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let paths = AppPaths(root: root)
        let store = ProfileStore(paths: paths)
        let overrides = [
            "PASSTUNNEL_HOME": root.path, "PASSTUNNEL_KEYCHAIN_SERVICE": "PassTunnelTests-\(UUID().uuidString)",
            "PASSTUNNEL_SECRET_STORE": "memory"
        ]
        let previous = ProcessInfo.processInfo.environment
        for (key, value) in overrides { setenv(key, value, 1) }
        defer {
            for key in overrides.keys {
                if let value = previous[key] { setenv(key, value, 1) } else { unsetenv(key) }
            }
            try? FileManager.default.removeItem(at: root)
        }
        try await test(AppModel(paths: paths, connections: ConnectionManager(store: store), live: false), store)
    }

    @MainActor func testSelectionSearchDropsAndRename() async throws {
        try await withModel { model, store in
            let paths = store.paths
            let a = try store.create(name: "Local", type: .forti)
            let b = try store.create(name: "Travel", type: .forti)
            let c = try store.create(name: "Home Lab", type: .forti)
            model.reload()
            model.handleDrop(a.id, on: .row(b.id, fraction: 0.5))
            XCTAssertEqual(model.groupPrompt?.profileIDs, [b.id, a.id])
            model.groupPrompt = nil
            XCTAssertTrue(model.groupNames.isEmpty)
            model.assignGroup([a.id, b.id], "Work")
            model.selection = a.id
            model.toggleGroup("Work")
            XCTAssertEqual(model.selection, a.id)
            XCTAssertTrue(model.isCollapsed("work"))
            model.searchText = "work"
            XCTAssertEqual(model.sidebarSections.first?.profiles.map(\.id), [a.id, b.id])
            XCTAssertFalse(model.isCollapsed("Work"))
            model.toggleGroup("Work")
            model.handleDrop(c.id, on: .header("Work"))
            XCTAssertEqual(try store.get(c.id).group, "")
            model.searchText = " \t\n"
            XCTAssertFalse(model.isSearching)
            XCTAssertTrue(model.isCollapsed("Work"))
            model.handleDrop(c.id, on: .row(b.id, fraction: 0))
            XCTAssertEqual(model.sidebarSections.first?.profiles.map(\.id), [a.id, c.id, b.id])
            model.moveToGroup(c, "Travel")
            model.renameGroup("Work", "travel")
            XCTAssertEqual(model.groupNames, ["Travel"])
            XCTAssertEqual(Preferences.load(paths: paths).collapsedGroups, [])
            model.ungroup("Travel")
            XCTAssertTrue(model.groupNames.isEmpty)
            XCTAssertTrue(Preferences.load(paths: paths).collapsedGroups.isEmpty)
            XCTAssertEqual(model.profiles.count, 3)
        }
    }

    @MainActor func testDropUsesCurrentRowsAndProfilesHeader() async throws {
        try await withModel { model, store in
            let a = try store.create(name: "A", type: .code)
            let b = try store.create(name: "B", type: .code)
            let c = try store.create(name: "C", type: .code)
            model.reload()
            try store.update(b.id) { $0.group = "Work" }
            model.handleDrop(a.id, on: .row(b.id, y: 0, height: 0))
            XCTAssertEqual(model.profiles.map(\.id), [b.id, a.id, c.id])
            XCTAssertEqual(try store.get(a.id).group, "Work")
            model.handleDrop(b.id, on: .header(nil))
            XCTAssertEqual(model.profiles.map(\.id), [a.id, c.id, b.id])
            XCTAssertEqual(try store.get(b.id).group, "")
            try store.delete(c.id)
            model.handleDrop(b.id, on: .row(c.id, fraction: 0.5))
            XCTAssertNil(model.groupPrompt)
            XCTAssertNil(model.alert)
        }
    }

    @MainActor func testDeleteLastMemberAndRecreateGroup() async throws {
        try await withModel { model, store in
            let a = try store.create(name: "A", type: .code)
            model.moveToGroup(a, "Work")
            model.toggleGroup("Work")
            model.delete(a)
            for _ in 0..<100 where store.exists(a.id) { await Task.yield() }
            XCTAssertFalse(store.exists(a.id))
            XCTAssertTrue(model.prefs.collapsedGroups.isEmpty)
            XCTAssertEqual(Preferences.load(paths: store.paths), model.prefs)
            let b = try store.create(name: "B", type: .code)
            model.moveToGroup(b, "Work")
            XCTAssertFalse(model.isCollapsed("Work"))
        }
    }

    @MainActor func testPruneOnlyAfterSuccessfulRead() async throws {
        try await withModel { model, store in
            let a = try store.create(name: "A", type: .code)
            model.moveToGroup(a, "Work")
            model.toggleGroup("Work")
            let dir = store.paths.profilesDir
            let hidden = store.paths.root.appendingPathComponent("hidden")
            try FileManager.default.moveItem(at: dir, to: hidden)
            model.reloadFromDisk()
            XCTAssertEqual(model.prefs.collapsedGroups, ["Work"])
            XCTAssertEqual(Preferences.load(paths: store.paths), model.prefs)
            try FileManager.default.moveItem(at: hidden, to: dir)
            try store.delete(a.id)
            model.reloadFromDisk()
            XCTAssertTrue(model.prefs.collapsedGroups.isEmpty)
            XCTAssertEqual(Preferences.load(paths: store.paths), model.prefs)
            var stale = model.prefs
            stale.collapsedGroups = ["Work"]
            try stale.save(paths: store.paths)
            model.reloadFromDisk()
            XCTAssertEqual(Preferences.load(paths: store.paths), model.prefs)
            let b = try store.create(name: "B", type: .code)
            model.moveToGroup(b, "Work")
            XCTAssertFalse(model.isCollapsed("Work"))
        }
    }

    @MainActor func testRenameAndUngroupReadMembershipAndContinueAfterFailure() async throws {
        try await withModel { model, store in
            let a = try store.create(name: "A", type: .forti)
            let b = try store.create(name: "B", type: .forti)
            model.assignGroup([a.id, b.id], "Work")
            model.toggleGroup("Work")
            try store.delete(b.id)
            let c = try store.create(name: "C", type: .forti)
            try store.update(c.id) { $0.group = "Work" }
            model.renameGroup("Work", "Office")
            XCTAssertNil(model.alert)
            XCTAssertTrue(model.isCollapsed("Office"))
            XCTAssertEqual(try store.get(c.id).group, "Office")
            var broken = try store.get(a.id)
            broken.port = 0
            try JSONCoding.encode(broken).write(to: store.dir(a.id).appendingPathComponent("profile.json"))
            let d = try store.create(name: "D", type: .forti)
            try store.update(d.id) { $0.group = "Office" }
            model.ungroup("Office")
            XCTAssertNotNil(model.alert)
            XCTAssertEqual(try store.get(a.id).group, "Office")
            XCTAssertEqual(try store.get(c.id).group, "")
            XCTAssertEqual(try store.get(d.id).group, "")
            XCTAssertEqual(model.profiles.map(\.id), [a.id, c.id, d.id])
        }
    }

    @MainActor func testCollapsedDotSeverity() {
        let priority = ProfileGroupHeader.priority
        let connection = DisplayStatus.Connection(since: nil, address: "")
        let retry = ReconnectInfo(attempt: 1, maxAttempts: 3, at: Date())
        XCTAssertEqual(priority(.reconnecting(retry, freshCode: false)), priority(.dropped))
        XCTAssertGreaterThan(priority(.dropped), priority(.waitingForCode(until: Date())))
        XCTAssertGreaterThan(priority(.unavailable(note: "", reason: "")), priority(.statusUnavailable(connection)))
        XCTAssertGreaterThan(priority(.connected(connection)), priority(.connecting(phase: "")))
    }
}
