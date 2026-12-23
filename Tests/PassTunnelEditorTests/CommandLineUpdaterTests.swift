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
}
