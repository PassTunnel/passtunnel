import Foundation
import PassTunnelCLI
import PassTunnelCore
import Sparkle

/// `passtunnel update`: Sparkle's updater for this app bundle without its windows, as Sparkle's own command line tool
/// has it. Feed, key and checks are those of `AppUpdater`, from Info.plist; nothing here can change or skip them.
/// It runs in the process of the command, so the command also learns how it ended when the app is replaced.
@MainActor
final class CommandLineUpdater: NSObject, AppUpdating {
    /// An app that is asked to quit may stay, for example with an open question. Then Sparkle's installer goes on
    /// waiting for it, and the command ends.
    static let quitTimeout: TimeInterval = 60

    private var updater: SPUUpdater?
    private var progress: (AppUpdateStep) -> Void = { _ in }
    private var continuation: CheckedContinuation<String?, Error>?
    private var found: SUAppcastItem?
    private var appcast: SUAppcast?
    private var installed = false

    /// nil in copies without a feed (`swift run`, tests).
    static func make() -> AppUpdating? {
        AppUpdater.isConfigured ? CommandLineUpdater() : nil
    }

    func look() async throws -> String? {
        try await run { $0.checkForUpdateInformation() }
        // Sparkle leaves out here a version the user skipped in the app, which `update` would install.
        return (found ?? appcast.flatMap(Self.newestItem))?.displayVersionString
    }

    func install(progress: @escaping (AppUpdateStep) -> Void) async throws -> String? {
        self.progress = progress
        try await run { $0.checkForUpdates() }
        guard let found else { return nil }
        // The file says it, not the messages of the installer.
        guard installed, Self.build(ofAppAt: Bundle.main.bundleURL) == found.versionString else {
            throw AutomationError(.updateFailed, String(localized: "PassTunnel \(found.displayVersionString) was not installed."))
        }
        return found.displayVersionString
    }

    @discardableResult
    private func run(_ start: (SPUUpdater) -> Void) async throws -> String? {
        let updater = SPUUpdater(hostBundle: .main, applicationBundle: .main, userDriver: self, delegate: self)
        self.updater = updater
        do { try updater.start() } catch { throw Self.failure(error as NSError) ?? error }
        return try await withCheckedThrowingContinuation {
            continuation = $0
            start(updater)
        }
    }

    private func finish(_ error: Error?) {
        guard let continuation else { return }
        self.continuation = nil
        if let error { continuation.resume(throwing: error) } else { continuation.resume(returning: nil) }
    }

    /// The highest version above the installed one that this Mac can run.
    private static func newestItem(_ appcast: SUAppcast) -> SUAppcastItem? {
        let comparator = SUStandardVersionComparator.default
        let current = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? ""
        return appcast.items
            .filter {
                $0.channel == nil && $0.minimumOperatingSystemVersionIsOK && $0.maximumOperatingSystemVersionIsOK
                    && $0.arm64HardwareRequirementIsOK && comparator.compareVersion(current, toVersion: $0.versionString) == .orderedAscending
            }
            .max { comparator.compareVersion($0.versionString, toVersion: $1.versionString) == .orderedAscending }
    }

    /// Read from the disk: `Bundle` keeps what the file said when this process started.
    nonisolated static func build(ofAppAt url: URL) -> String? {
        let info = NSDictionary(contentsOf: url.appendingPathComponent("Contents/Info.plist"))
        return info?["CFBundleVersion"] as? String
    }

    /// The command's error for one of Sparkle's; nil when it only says that there is no newer version.
    nonisolated static func failure(_ error: NSError) -> AutomationError? {
        guard error.domain == SUSparkleErrorDomain, let code = SUError(rawValue: OSStatus(truncatingIfNeeded: error.code)) else {
            return AutomationError(.updateFailed, error.localizedDescription)
        }
        let message = [error.localizedDescription, error.localizedRecoverySuggestion].compactMap { $0 }.joined(separator: " ")
        switch code {
        case .noUpdateError:
            let reason = (error.userInfo[SPUNoUpdateFoundReasonKey] as? NSNumber).flatMap { SPUNoUpdateFoundReason(rawValue: $0.int32Value) }
            switch reason {
            case .systemIsTooOld, .systemIsTooNew, .hardwareDoesNotSupportARM64: return AutomationError(.updateUnavailable, message)
            default: return nil
            }
        case .runningFromDiskImageError, .runningTranslocated, .noPublicDSAFoundError, .insufficientSigningError, .insecureFeedURLError,
            .invalidFeedURLError, .invalidUpdaterError, .invalidHostBundleIdentifierError, .invalidHostVersionError:
            return AutomationError(.updateUnavailable, message)
        case .installationCanceledError:
            return AutomationError(.authCancelled, String(localized: "The question of macOS was cancelled. PassTunnel was not updated."))
        case .installationAuthorizeLaterError:
            return AutomationError(.authUnavailable, String(localized: "macOS could not ask for an administrator. PassTunnel was not updated."))
        default:
            // The cause, which Sparkle's own sentence leaves out ("The Internet connection appears to be offline.").
            var cause = error
            while let next = cause.userInfo[NSUnderlyingErrorKey] as? NSError { cause = next }
            return AutomationError(.updateFailed, cause === error ? message : message + " " + cause.localizedDescription)
        }
    }
}

extension CommandLineUpdater: SPUUpdaterDelegate {
    /// The command never asks about automatic checks, and so never changes that setting.
    func updaterShouldPromptForPermissionToCheck(forUpdates updater: SPUUpdater) -> Bool { false }

    func updater(_ updater: SPUUpdater, didFinishLoading appcast: SUAppcast) { self.appcast = appcast }

    func updater(_ updater: SPUUpdater, didFindValidUpdate item: SUAppcastItem) { found = item }

    func updater(_ updater: SPUUpdater, shouldDownloadReleaseNotesForUpdate updateItem: SUAppcastItem) -> Bool { false }

    func updater(_ updater: SPUUpdater, didFinishUpdateCycleFor updateCheck: SPUUpdateCheck, error: Error?) {
        finish(error.flatMap { Self.failure($0 as NSError) })
    }
}

extension CommandLineUpdater: SPUUserDriver {
    func show(_ request: SPUUpdatePermissionRequest, reply: @escaping (SUUpdatePermissionResponse) -> Void) {
        // Not reached (see the delegate). Should Sparkle ask all the same: what is set stays.
        reply(SUUpdatePermissionResponse(automaticUpdateChecks: updater?.automaticallyChecksForUpdates ?? false, sendSystemProfile: false))
    }

    func showUserInitiatedUpdateCheck(cancellation: @escaping () -> Void) {}

    func showUpdateFound(with appcastItem: SUAppcastItem, state: SPUUserUpdateState, reply: @escaping (SPUUserUpdateChoice) -> Void) {
        found = appcastItem
        progress(.found(appcastItem.displayVersionString))
        reply(.install)
    }

    func showUpdateReleaseNotes(with downloadData: SPUDownloadData) {}

    func showUpdateReleaseNotesFailedToDownloadWithError(_ error: Error) {}

    func showUpdateNotFoundWithError(_ error: Error, acknowledgement: @escaping () -> Void) { acknowledgement() }

    func showUpdaterError(_ error: Error, acknowledgement: @escaping () -> Void) { acknowledgement() }

    func showDownloadInitiated(cancellation: @escaping () -> Void) { progress(.downloading) }

    func showDownloadDidReceiveExpectedContentLength(_ expectedContentLength: UInt64) {}

    func showDownloadDidReceiveData(ofLength length: UInt64) {}

    func showDownloadDidStartExtractingUpdate() { progress(.checking) }

    func showExtractionReceivedProgress(_ progress: Double) {}

    func showReady(toInstallAndRelaunch reply: @escaping (SPUUserUpdateChoice) -> Void) { reply(.install) }

    func showInstallingUpdate(withApplicationTerminated applicationTerminated: Bool, retryTerminatingApplication: @escaping () -> Void) {
        guard !applicationTerminated else { return }
        progress(.closingApp)
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.quitTimeout) { [weak self] in
            self?.finish(
                AutomationError(.timeout, String(localized: "PassTunnel did not close. The update is installed as soon as you quit it.")))
        }
    }

    func showUpdateInstalledAndRelaunched(_ relaunched: Bool, acknowledgement: @escaping () -> Void) {
        installed = true
        acknowledgement()
    }

    func dismissUpdateInstallation() {}
}
