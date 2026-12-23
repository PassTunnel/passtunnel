import Foundation
import PassTunnelCore
import Sparkle
import XCTest

@testable import PassTunnel

/// What `passtunnel update` makes of Sparkle's answers.
final class CommandLineUpdaterTests: XCTestCase {
    private func code(_ error: SUError, _ info: [String: Any] = [:]) -> AutomationErrorCode? {
        CommandLineUpdater.failure(NSError(domain: SUSparkleErrorDomain, code: Int(error.rawValue), userInfo: info))?.code
    }

    func testNoNewerVersionIsNoFailure() {
        XCTAssertNil(code(.noUpdateError))
        XCTAssertNil(code(.noUpdateError, [SPUNoUpdateFoundReasonKey: NSNumber(value: SPUNoUpdateFoundReason.onLatestVersion.rawValue)]))
        // There is one, but not for this Mac.
        XCTAssertEqual(
            code(.noUpdateError, [SPUNoUpdateFoundReasonKey: NSNumber(value: SPUNoUpdateFoundReason.systemIsTooOld.rawValue)]), .updateUnavailable)
    }

    func testFailures() {
        XCTAssertEqual(code(.runningFromDiskImageError), .updateUnavailable)
        XCTAssertEqual(code(.runningTranslocated), .updateUnavailable)
        XCTAssertEqual(code(.installationCanceledError), .authCancelled)
        XCTAssertEqual(code(.installationAuthorizeLaterError), .authUnavailable)
        for error in [SUError.signatureError, .validationError, .downgradeError, .downloadError, .installationError] {
            XCTAssertEqual(code(error), .updateFailed, "\(error)")
        }
        XCTAssertEqual(CommandLineUpdater.failure(NSError(domain: NSURLErrorDomain, code: NSURLErrorTimedOut))?.code, .updateFailed)
    }

    func testAFailureNamesItsCause() {
        let offline = NSError(
            domain: NSURLErrorDomain, code: NSURLErrorNotConnectedToInternet,
            userInfo: [NSLocalizedDescriptionKey: "Offline.", NSUnderlyingErrorKey: NSError(domain: "kCFErrorDomainCFNetwork", code: -1009)])
        let error = NSError(
            domain: SUSparkleErrorDomain, code: Int(SUError.downloadError.rawValue),
            userInfo: [NSLocalizedDescriptionKey: "Could not download.", NSUnderlyingErrorKey: offline])
        XCTAssertEqual(CommandLineUpdater.failure(error)?.message, "Could not download. Offline.")
        let signature = NSError(
            domain: SUSparkleErrorDomain, code: Int(SUError.validationError.rawValue), userInfo: [NSLocalizedDescriptionKey: "EdDSA."])
        let refused = NSError(
            domain: SUSparkleErrorDomain, code: Int(SUError.installationError.rawValue),
            userInfo: [NSLocalizedDescriptionKey: "Improperly signed.", NSUnderlyingErrorKey: signature])
        XCTAssertEqual(CommandLineUpdater.failure(refused)?.message, "Improperly signed.")
    }

    /// `swift test` has no feed; the command must not find another way there.
    @MainActor func testNoUpdaterWithoutAFeed() {
        XCTAssertNil(CommandLineUpdater.make())
    }

    // MARK: waiting

    private func seconds(_ limit: Int, _ watch: inout UpdateWatch, appRuns: Bool) -> (Int, UpdateWatch.Verdict)? {
        for second in 1...limit {
            if let verdict = watch.tick(appRuns: appRuns) { return (second, verdict) }
        }
        return nil
    }

    func testAnAppThatStaysOpenEndsTheWait() throws {
        var watch = UpdateWatch()
        watch.asked()
        let end = try XCTUnwrap(seconds(1000, &watch, appRuns: true))
        XCTAssertEqual(end.0, 60)
        XCTAssertEqual(end.1, .appStays)
    }

    /// It closed, and is being replaced: never "did not close", but not for ever either.
    func testAnAppThatClosedIsNotSaidToBeOpen() throws {
        var watch = UpdateWatch()
        watch.asked()
        XCTAssertNil(seconds(50, &watch, appRuns: true))
        let end = try XCTUnwrap(seconds(1000, &watch, appRuns: false))
        XCTAssertEqual(end.0, 250)
        XCTAssertEqual(end.1, .stalled)
    }

    func testAnySignOfLifeStartsTheWaitAgain() throws {
        var watch = UpdateWatch()
        for _ in 0..<10 {
            XCTAssertNil(seconds(299, &watch, appRuns: false))
            watch.heard()
        }
        XCTAssertEqual(try XCTUnwrap(seconds(1000, &watch, appRuns: false)).0, 300)
    }

    // MARK: questions of macOS

    @MainActor func testSparkleSaysWhetherMacOSAsks() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let app = folder.appendingPathComponent("PassTunnel.app")
        try FileManager.default.createDirectory(at: app, withIntermediateDirectories: true)
        defer {
            chmod(folder.path, 0o700)
            try? FileManager.default.removeItem(at: folder)
        }
        XCTAssertFalse(InstallerQuestions.needed(toReplace: app.path))
        XCTAssertEqual(chmod(folder.path, 0o500), 0)
        XCTAssertTrue(InstallerQuestions.needed(toReplace: app.path))
        XCTAssertTrue(InstallerQuestions.needed(toReplace: "/System/Applications/Calculator.app"))
    }

    /// Stands in for Sparkle's launcher, so that no question can appear here.
    @objc(PTFakeInstallerLauncher) private final class FakeLauncher: NSObject {
        static var allowed: [Bool] = []
        @objc(launchInstallerWithHostBundlePath:mainBundlePath:installationType:allowingDriverInteraction:completion:)
        dynamic func launch(_ host: String, main: String, type: String, allowed: Bool, completion: @escaping (Int, Bool) -> Void) {
            Self.allowed.append(allowed)
            completion(host.count, true)
        }
    }

    @MainActor func testNoQuestionIsPassedOnToTheInstaller() throws {
        let launcher = FakeLauncher()
        var answers: [Int] = []
        launcher.launch("four", main: "b", type: "c", allowed: true) { answer, _ in answers.append(answer) }
        XCTAssertTrue(InstallerQuestions.forbid(in: "PTFakeInstallerLauncher"))
        launcher.launch("fives", main: "b", type: "c", allowed: true) { answer, _ in answers.append(answer) }
        XCTAssertEqual(FakeLauncher.allowed, [true, false])
        XCTAssertEqual(answers, [4, 5])
        XCTAssertFalse(InstallerQuestions.forbid(in: "NoSuchLauncher"))
        // The pinned Sparkle has it, with the parameters `forbid` takes for granted.
        let method = try XCTUnwrap(NSClassFromString("SUInstallerLauncher").flatMap { class_getInstanceMethod($0, InstallerQuestions.launch) })
        let types = try XCTUnwrap(method_getTypeEncoding(method).map { String(cString: $0) }).filter { !$0.isNumber }
        #if arch(arm64)
        XCTAssertEqual(types, "v@:@@@B@?")
        #endif
    }

    // MARK: which version

    @available(*, deprecated)  // The only way to make an item outside of Sparkle.
    private func item(_ build: String, os: String = "macos", _ more: [String: Any] = [:]) throws -> SUAppcastItem {
        var dictionary: [String: Any] = [
            "title": build, "sparkle:version": build, "enclosure": ["url": "https://vpn.example.com/\(build).zip", "length": "1", "sparkle:os": os]
        ]
        dictionary.merge(more) { $1 }
        return try XCTUnwrap(SUAppcastItem(dictionary: dictionary))
    }

    @available(*, deprecated)
    @MainActor func testTheVersionOfTheCheckIsTheOneSparkleInstalls() throws {
        func newest(_ items: [SUAppcastItem]) -> String? { CommandLineUpdater.newest(items, above: "900")?.versionString }
        XCTAssertEqual(newest([try item("910"), try item("920"), try item("800")]), "920")
        XCTAssertNil(newest([try item("900"), try item("890")]))
        XCTAssertNil(newest([try item("950", os: "windows")]), "for another system")
        XCTAssertEqual(newest([try item("950", os: "windows"), try item("910")]), "910")
        XCTAssertNil(newest([try item("950", ["sparkle:channel": "beta"])]))
    }

    @available(*, deprecated)
    @MainActor func testAVersionThatOnlyTheUserCanDecideOnIsRefused() throws {
        XCTAssertNil(CommandLineUpdater.refusal(try item("910")))
        let page = try XCTUnwrap(
            SUAppcastItem(dictionary: [
                "title": "910", "sparkle:version": "910", "link": "https://vpn.example.com/", "sparkle:informationalUpdate": [:]
            ]))
        XCTAssertTrue(page.isInformationOnlyUpdate)
        XCTAssertEqual(CommandLineUpdater.refusal(page)?.code, .updateUnavailable)
    }
}
