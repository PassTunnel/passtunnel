import Foundation
import XCTest

@testable import PassTunnelCLI
@testable import PassTunnelCore
@testable import PassTunnelKit

@MainActor
final class MenuBarAppLauncherTests: CoreTestCase {
    func testLaunchDecision() {
        let app = URL(fileURLWithPath: "/Applications/PassTunnel.app")
        XCTAssertFalse(MenuBarAppLauncher.shouldLaunch(appURL: nil, isRunning: false, optedOut: false))
        XCTAssertFalse(MenuBarAppLauncher.shouldLaunch(appURL: app, isRunning: true, optedOut: false))
        XCTAssertFalse(MenuBarAppLauncher.shouldLaunch(appURL: app, isRunning: false, optedOut: true))
        XCTAssertTrue(MenuBarAppLauncher.shouldLaunch(appURL: app, isRunning: false, optedOut: false))
    }

    func testNoAppIsInHelpAndCompletions() {
        XCTAssertTrue(CLIHelp.usage(for: "connect").contains("--no-app"))
        XCTAssertTrue(CLIHelp.usage(for: "toggle").contains("--no-app"))
        for shell in CLICommand.Shell.allCases {
            XCTAssertTrue(CLICompletions.script(for: shell).contains(shell == .fish ? "-l no-app" : "--no-app"))
        }
    }

    #if os(macOS)
    func testFindsTheEnclosingAppThroughASymlink() throws {
        let app = home.appendingPathComponent("PassTunnel.app", isDirectory: true)
        let directory = app.appendingPathComponent("Contents/MacOS", isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let executable = directory.appendingPathComponent("PassTunnel")
        try Data().write(to: executable)
        let link = home.appendingPathComponent("passtunnel")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: executable)

        XCTAssertEqual(MenuBarAppLauncher.enclosingApp(for: link)?.path, app.resolvingSymlinksInPath().path)
        XCTAssertNil(MenuBarAppLauncher.enclosingApp(for: try write("", name: "standalone")))
    }
    #endif

    private func makeProfile() throws -> Profile {
        var profile = try store.create(name: "Acme", type: .forti)
        profile.host = "vpn.example.com"
        profile.username = "alice"
        profile.setDNS = false
        try store.save(profile)
        try Secrets.set(profile.id, .password, "test-password")
        return profile
    }

    private func runner(helper: FakeHelper, open: @escaping @MainActor (URL) -> Void) -> CLIRunner {
        let manager = ConnectionManager(
            store: store, helper: helper, clock: FakeClock(Date()),
            healthProbe: { _ in (false, 0) }, preferences: { Preferences() }, routes: { [] },
            authenticator: FakeAuthenticator()
        ).withoutTheMachinesRoutes()
        let launcher = MenuBarAppLauncher(
            appURL: { URL(fileURLWithPath: "/Applications/PassTunnel.app") }, isRunning: { _ in false }, open: open)
        return CLIRunner(
            options: CLIOptions(noInput: true), manager: manager, announceChanges: {}, appLauncher: launcher)
    }

    func testCLIConnectStartsTheAppOnceAndSkipsAnAlreadyConnectedProfile() async throws {
        let profile = try makeProfile()
        let helper = FakeHelper()
        helper.startLog = "INFO:   Tunnel is up and running.\n"
        var launches = 0
        let runner = runner(helper: helper) { _ in
            XCTAssertNotNil(helper.running[profile.id])
            launches += 1
        }

        let first = await runner.run(.connect(id: profile.id))
        XCTAssertEqual(first, 0)
        XCTAssertEqual(launches, 1)
        let again = await runner.run(.connect(id: profile.id))
        XCTAssertEqual(again, 0)
        XCTAssertEqual(launches, 1)
        XCTAssertEqual(helper.starts.count, 1)
    }

    func testCLIDoesNotLaunchWhenConnectionIsRefused() async throws {
        let profile = try makeProfile()
        let helper = FakeHelper()
        let runner = runner(helper: helper) { _ in XCTFail("Opened the app for a refused connect") }
        let missing = await runner.run(.connect(id: "missing"))
        XCTAssertEqual(missing, AutomationExit.notFound)
        XCTAssertTrue(helper.starts.isEmpty)

        helper.failStarts = 1
        let refused = await runner.run(.connect(id: profile.id))
        XCTAssertNotEqual(refused, 0)
        XCTAssertEqual(helper.starts.count, 1)
    }

    func testCLIAliasesAndToggleHonorNoApp() async throws {
        let profile = try makeProfile()
        let helper = FakeHelper()
        helper.startLog = "INFO:   Tunnel is up and running.\n"
        var launches = 0
        let runner = runner(helper: helper) { _ in launches += 1 }
        for name in ["connect", "on", "up", "toggle"] {
            let command = try CLICommand.parse([name, profile.id, "--no-app"])
            let connected = await runner.run(command)
            XCTAssertEqual(connected, 0, name)
            let disconnected = await runner.run(.toggle(id: profile.id))
            XCTAssertEqual(disconnected, 0, name)
        }
        XCTAssertEqual(helper.starts.count, 4)
        XCTAssertEqual(launches, 0)

        let connected = await runner.run(.toggle(id: profile.id))
        XCTAssertEqual(connected, 0)
        XCTAssertEqual(launches, 1)
    }

    func testCLIEnvironmentOptOut() async throws {
        let profile = try makeProfile()
        let helper = FakeHelper()
        helper.startLog = "INFO:   Tunnel is up and running.\n"
        let runner = runner(helper: helper) { _ in XCTFail("Opened the app despite PASSTUNNEL_NO_APP") }
        let previous = ProcessInfo.processInfo.environment["PASSTUNNEL_NO_APP"]
        setenv("PASSTUNNEL_NO_APP", "1", 1)
        defer {
            if let previous { setenv("PASSTUNNEL_NO_APP", previous, 1) } else { unsetenv("PASSTUNNEL_NO_APP") }
        }

        let result = await runner.run(.connect(id: profile.id))
        XCTAssertEqual(result, 0)
        XCTAssertEqual(helper.starts.count, 1)
    }
}
