#if os(macOS)
import Foundation
import XCTest

@testable import PassTunnelCLI
@testable import PassTunnelCore
@testable import PassTunnelKit

/// `passtunnel update` around Sparkle, which is a fake here: `CommandLineUpdaterTests` has its errors.
@MainActor
final class UpdateCommandTests: CoreTestCase {
    private final class FakeUpdater: AppUpdating {
        var result: Result<String?, Error> = .success(nil)
        var looked = 0
        var installed = 0
        var whileInstalling: () throws -> Void = {}
        var needsAdministrator = false
        var mayAsk: Bool?
        /// The app was open when the installer looked, so it closed it.
        var closesApp = false

        func look() async throws -> String? {
            looked += 1
            return try result.get()
        }

        func install(mayAsk: Bool, progress: @escaping (AppUpdateStep) -> Void) async throws -> String? {
            installed += 1
            self.mayAsk = mayAsk
            try whileInstalling()
            let version = try result.get()
            if let version { ([.found(version), .downloading, .checking] + (closesApp ? [.closingApp] : [])).forEach(progress) }
            return version
        }
    }

    private let updater = FakeUpdater()
    private var opened = 0
    private var appRuns = false

    private func runner(_ conditions: UpdateConditions = UpdateConditions(), noAuthPrompt: Bool = false) -> CLIRunner {
        let launcher = MenuBarAppLauncher(
            appURL: { URL(fileURLWithPath: "/Applications/PassTunnel.app") }, isRunning: { _ in self.appRuns },
            open: { _ in
                self.opened += 1
                self.appRuns = true
            })
        let runner = CLIRunner(
            options: CLIOptions(noInput: true, noAuthPrompt: noAuthPrompt), announceChanges: { XCTFail("no profile changes") }, appLauncher: launcher)
        runner.updater = { self.updater }
        runner.updateConditions = { conditions }
        return runner
    }

    func testCommandLine() throws {
        XCTAssertEqual(try CLICommand.parse(["update"]), .update())
        XCTAssertEqual(try CLICommand.parse(["update", "--check", "--json"]), .update(check: true, json: true))
        XCTAssertEqual(try CLICommand.parse(["update", "-y"]), .update(yes: true))
        // Nothing on the command line can name another feed, not even Sparkle's own setting.
        for bad in [["update", "1.0.0"], ["update", "-SUFeedURL", "https://vpn.example.com/a.xml"], ["update", "--force"]] {
            XCTAssertThrowsError(try CLICommand.parse(bad), "\(bad)") { XCTAssertTrue($0 is CLIUsageError) }
        }
        XCTAssertTrue(CLIRunner.wantsJSON(.update(json: true)))
        XCTAssertTrue(CLIHelp.usage(for: nil).contains("passtunnel update [--check] [-y|--yes] [--json]"))
        XCTAssertTrue(CLIHelp.usage(for: "update").contains("--yes"))
        for shell in CLICommand.Shell.allCases {
            let script = CLICompletions.script(for: shell)
            XCTAssertTrue(script.contains(shell == .fish ? "from update' -l check" : "update) "), "\(shell)")
        }
    }

    func testCheckOnlyLooks() async {
        // Also where nothing could be installed.
        let conditions = UpdateConditions(isRoot: true, hasDesktop: false)
        var code = await runner(conditions).run(.update(check: true))
        XCTAssertEqual(code, 0)
        updater.result = .success("9.1.0")
        code = await runner(conditions).run(.update(check: true, json: true))
        XCTAssertEqual(code, 8)
        XCTAssertEqual(updater.looked, 2)
        XCTAssertEqual(updater.installed, 0)
        XCTAssertEqual(opened, 0)
    }

    func testTheAppIsOpenAfterwards() async {
        updater.result = .success("9.1.0")
        // Closed all the time.
        var code = await runner().run(.update(json: true))
        XCTAssertEqual(code, 0)
        XCTAssertEqual(updater.installed, 1)
        XCTAssertEqual(opened, 1)
        // Open: the installer closes it and opens it again, a moment later.
        updater.closesApp = true
        updater.whileInstalling = {
            self.appRuns = false
            Task {
                try? await Task.sleep(nanoseconds: 300_000_000)
                self.appRuns = true
            }
        }
        code = await runner().run(.update())
        XCTAssertEqual(code, 0)
        XCTAssertEqual(opened, 1)
        XCTAssertTrue(appRuns, "waits until it is")
        // Open at first, but the user quit it before the installer looked, which then opens nothing.
        updater.closesApp = false
        updater.whileInstalling = { self.appRuns = false }
        code = await runner().run(.update())
        XCTAssertEqual(code, 0)
        XCTAssertEqual(opened, 2)
    }

    func testUpToDateAndFailuresOpenNothing() async {
        var code = await runner().run(.update())
        XCTAssertEqual(code, 0)
        for (error, exit) in [(AutomationErrorCode.updateFailed, Int32(9)), (.updateUnavailable, 9), (.authCancelled, 4), (.timeout, 7)] {
            updater.result = .failure(AutomationError(error, "x"))
            code = await runner().run(.update())
            XCTAssertEqual(code, exit, error.rawValue)
        }
        XCTAssertEqual(opened, 0)
    }

    func testRefusesBeforeAnythingIsDownloaded() async {
        updater.result = .success("9.1.0")
        for conditions in [UpdateConditions(isRoot: true), UpdateConditions(hasDesktop: false)] {
            let code = await runner(conditions).run(.update(yes: true))
            XCTAssertEqual(code, 9, "\(conditions)")
        }
        updater.needsAdministrator = true
        var code = await runner(noAuthPrompt: true).run(.update(yes: true))
        XCTAssertEqual(code, 4)
        XCTAssertEqual(updater.installed, 0)
        // macOS may ask: that question is left to it, whatever --yes says.
        code = await runner().run(.update(yes: true))
        XCTAssertEqual(code, 0)
        XCTAssertEqual(updater.mayAsk, true)
        // The installer hears of --no-auth-prompt too: it looks again, later.
        updater.needsAdministrator = false
        code = await runner(noAuthPrompt: true).run(.update())
        XCTAssertEqual(code, 0)
        XCTAssertEqual(updater.mayAsk, false)
    }

    func testABuildWithoutAnUpdaterSaysSo() async {
        let runner = runner()
        runner.updater = { nil }
        let code = await runner.run(.update(check: true))
        XCTAssertEqual(code, 9)
    }

    func testOneAtATime() async throws {
        let lock = try XCTUnwrap(UpdateLock())
        var code = await runner().run(.update())
        XCTAssertEqual(code, 9)
        XCTAssertEqual(updater.installed, 0)
        lock.release()
        updater.whileInstalling = { XCTAssertNil(try UpdateLock()) }
        code = await runner().run(.update())
        XCTAssertEqual(code, 0)
        XCTAssertNotNil(try UpdateLock(), "free again afterwards")
    }

    /// Not "another one is running", and with the exit code of an update that cannot be done.
    func testALockThatCannotBeOpened() async throws {
        let paths = AppPaths.default
        try paths.ensureDirectories()
        try FileManager.default.createSymbolicLink(
            at: paths.root.appendingPathComponent(".update.lock"), withDestinationURL: home.appendingPathComponent("elsewhere"))
        XCTAssertThrowsError(try UpdateLock()) { XCTAssertEqual(($0 as? AutomationError)?.code, .updateFailed) }
        let code = await runner().run(.update())
        XCTAssertEqual(code, 9)
        XCTAssertEqual(updater.installed, 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: home.appendingPathComponent("elsewhere").path), "a link is not followed")
    }

    func testReport() throws {
        func object(_ report: UpdateReport) throws -> NSDictionary {
            try XCTUnwrap(JSONSerialization.jsonObject(with: AutomationJSON.encoder().encode(report)) as? NSDictionary)
        }
        XCTAssertEqual(try object(UpdateReport(.upToDate, version: "9.0.0")), ["status": "up_to_date", "version": "9.0.0"])
        XCTAssertEqual(
            try object(UpdateReport(.available, version: "9.0.0", newVersion: "9.1.0")),
            ["status": "available", "version": "9.0.0", "new_version": "9.1.0", "ends_connections": false])
        XCTAssertEqual(try object(UpdateReport(.installed, version: "9.0.0", newVersion: "9.1.0"))["status"] as? String, "installed")
    }
}
#endif
