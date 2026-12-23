import AppKit
import PassTunnelCLI
import PassTunnelCore
import Sparkle

/// `passtunnel update`: Sparkle's updater for this app bundle without its windows, as Sparkle's own command line tool
/// has it. Feed, key and checks are those of `AppUpdater`, from Info.plist; nothing here can change or skip them.
/// It runs in the process of the command, so the command also learns how it ended when the app is replaced.
@MainActor
final class CommandLineUpdater: NSObject, AppUpdating {
    private var updater: SPUUpdater?
    private var progress: (AppUpdateStep) -> Void = { _ in }
    private var continuation: CheckedContinuation<Void, Error>?
    private var found: SUAppcastItem?
    private var appcast: SUAppcast?
    private var watch = UpdateWatch()

    /// nil in copies without a feed (`swift run`, tests).
    static func make() -> AppUpdating? {
        AppUpdater.isConfigured ? CommandLineUpdater() : nil
    }

    func look() async throws -> String? {
        var failure: Error?
        do { try await run { $0.checkForUpdateInformation() } } catch { failure = error }
        // Sparkle's own answer leaves out a version the user skipped in the app, which `update` would install.
        if let appcast, let item = Self.newest(appcast.items) {
            if let refusal = Self.refusal(item) { throw refusal }
            return item.displayVersionString
        }
        if let failure { throw failure }
        return nil
    }

    var needsAdministrator: Bool { InstallerQuestions.needed(toReplace: Bundle.main.bundlePath) }

    func install(mayAsk: Bool, progress: @escaping (AppUpdateStep) -> Void) async throws -> String? {
        if !mayAsk, !InstallerQuestions.forbid() { throw UpdateConditions.questionForbidden }
        self.progress = progress
        var failure: Error?
        do { try await run { $0.checkForUpdates() } } catch { failure = error }
        // The app on the disk says how it ended. An installer that an earlier update left waiting for the app to quit
        // does its work, but Sparkle then reports a lost connection.
        if let found, Self.build(ofAppAt: Bundle.main.bundleURL) == found.versionString { return found.displayVersionString }
        if let failure {
            throw !mayAsk && (failure as? AutomationError)?.code == .authUnavailable ? UpdateConditions.questionForbidden : failure
        }
        guard let found else { return nil }
        throw AutomationError(.updateFailed, String(localized: "PassTunnel \(found.displayVersionString) was not installed."))
    }

    private func run(_ start: (SPUUpdater) -> Void) async throws {
        let updater = SPUUpdater(hostBundle: .main, applicationBundle: .main, userDriver: self, delegate: self)
        self.updater = updater
        do { try updater.start() } catch { throw Self.failure(error as NSError) ?? error }
        try await withCheckedThrowingContinuation {
            continuation = $0
            Task { await keepWatch() }
            start(updater)
        }
    }

    private func finish(_ error: Error?) {
        guard let continuation else { return }
        self.continuation = nil
        if let error { continuation.resume(throwing: error) } else { continuation.resume() }
    }

    /// Ends the command when Sparkle does not. While macOS asks for an administrator the main thread, and so this, waits.
    private func keepWatch() async {
        while continuation != nil {
            try? await Task.sleep(nanoseconds: 1_000_000_000)
            switch watch.tick(appRuns: watch.askedToQuit && Self.appRuns()) {
            case nil: break
            case .appStays:
                finish(AutomationError(.timeout, String(localized: "PassTunnel did not close. The update is installed as soon as you quit it.")))
            case .stalled:
                finish(
                    AutomationError(
                        .updateFailed,
                        String(localized: "The update did not go on, so the command stopped waiting. “passtunnel version” shows what is installed.")))
            }
        }
    }

    /// Whether this copy of the app is open for this user, as Sparkle's installer looks for it.
    private static func appRuns() -> Bool {
        let app = Bundle.main.bundleURL.resolvingSymlinksInPath().path
        return NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "").contains {
            !$0.isTerminated && $0.processIdentifier != getpid() && $0.bundleURL?.resolvingSymlinksInPath().path == app
        }
    }

    /// The version `update` installs, chosen as Sparkle chooses it (`SUAppcastDriver`) when the user asks for updates:
    /// for this Mac, on the default channel, the highest, and one that needs no major upgrade first.
    static func newest(
        _ items: [SUAppcastItem], above current: String = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? ""
    ) -> SUAppcastItem? {
        let comparator = SUStandardVersionComparator.default
        let suitable = items.filter {
            $0.isMacOsUpdate && !$0.isDeltaUpdate && $0.channel == nil && $0.minimumUpdateVersionIsOK && $0.minimumOperatingSystemVersionIsOK
                && $0.maximumOperatingSystemVersionIsOK && $0.arm64HardwareRequirementIsOK
                && comparator.compareVersion(current, toVersion: $0.versionString) == .orderedAscending
        }
        func highest(_ items: [SUAppcastItem]) -> SUAppcastItem? {
            items.max { comparator.compareVersion($0.versionString, toVersion: $1.versionString) == .orderedAscending }
        }
        return highest(suitable.filter { !$0.isMajorUpgrade }) ?? highest(suitable)
    }

    /// Sparkle shows some versions only to have the user decide; the command has nobody to ask. After a feed was wrongly
    /// signed for weeks, Sparkle takes it all the same, for a lost key, and leaves the rest to the user's click.
    static func refusal(_ item: SUAppcastItem) -> AutomationError? {
        if item.signingValidationStatus == .failed {
            return AutomationError(
                .updateFailed, String(localized: "The list of updates is not signed as it should be. PassTunnel was not updated."))
        }
        if item.isInformationOnlyUpdate {
            return AutomationError(
                .updateUnavailable,
                String(localized: "PassTunnel \(item.displayVersionString) can only be installed by hand. PassTunnel was not updated."))
        }
        return nil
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
            case .systemIsTooOld, .systemIsTooNew, .hardwareDoesNotSupportARM64:
                // The suggestion says it all; the description is only its title.
                return AutomationError(.updateUnavailable, error.localizedRecoverySuggestion ?? message)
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
            // Of a wrong signature Sparkle's sentence says enough, and the cause speaks to developers.
            var cause = error
            var wrongSignature = false
            // What lies under a URL error is only a number.
            while cause.domain != NSURLErrorDomain, let next = cause.userInfo[NSUnderlyingErrorKey] as? NSError {
                cause = next
                let codes = [SUError.signatureError, .validationError].map { Int($0.rawValue) }
                if next.domain == SUSparkleErrorDomain, codes.contains(next.code) { wrongSignature = true }
            }
            let isWhole = cause === error || wrongSignature
            return AutomationError(.updateFailed, isWhole ? message : message + " " + cause.localizedDescription)
        }
    }
}

extension CommandLineUpdater: SPUUpdaterDelegate {
    /// The command never asks about automatic checks, and so never changes that setting.
    func updaterShouldPromptForPermissionToCheck(forUpdates updater: SPUUpdater) -> Bool { false }

    /// Only the feed in Info.plist: Sparkle would let one in the stored settings, which any program can write, go first.
    func feedURLString(for updater: SPUUpdater) -> String? { Bundle.main.object(forInfoDictionaryKey: "SUFeedURL") as? String }

    func updater(_ updater: SPUUpdater, shouldProceedWithUpdate updateItem: SUAppcastItem, updateCheck: SPUUpdateCheck) throws {
        if let refusal = Self.refusal(updateItem) { throw refusal }
    }

    func updater(_ updater: SPUUpdater, didFinishLoading appcast: SUAppcast) { self.appcast = appcast }

    func updater(_ updater: SPUUpdater, shouldDownloadReleaseNotesForUpdate updateItem: SUAppcastItem) -> Bool { false }

    func updater(_ updater: SPUUpdater, didFinishUpdateCycleFor updateCheck: SPUUpdateCheck, error: Error?) {
        finish(error.flatMap { ($0 as? AutomationError) ?? Self.failure($0 as NSError) })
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
        // The installer of an earlier update still waits for the app to quit. It asks the app again, and says nothing here.
        if state.stage == .installing { askedToQuit() }
        reply(.install)
    }

    func showUpdateReleaseNotes(with downloadData: SPUDownloadData) {}

    func showUpdateReleaseNotesFailedToDownloadWithError(_ error: Error) {}

    func showUpdateNotFoundWithError(_ error: Error, acknowledgement: @escaping () -> Void) { acknowledgement() }

    func showUpdaterError(_ error: Error, acknowledgement: @escaping () -> Void) { acknowledgement() }

    func showDownloadInitiated(cancellation: @escaping () -> Void) {
        watch.heard()
        progress(.downloading)
    }

    func showDownloadDidReceiveExpectedContentLength(_ expectedContentLength: UInt64) {}

    func showDownloadDidReceiveData(ofLength length: UInt64) { watch.heard() }

    func showDownloadDidStartExtractingUpdate() {
        watch.heard()
        progress(.checking)
    }

    func showExtractionReceivedProgress(_ progress: Double) { watch.heard() }

    func showReady(toInstallAndRelaunch reply: @escaping (SPUUserUpdateChoice) -> Void) { reply(.install) }

    func showInstallingUpdate(withApplicationTerminated applicationTerminated: Bool, retryTerminatingApplication: @escaping () -> Void) {
        watch.heard()
        if !applicationTerminated { askedToQuit() }
    }

    private func askedToQuit() {
        guard !watch.askedToQuit else { return }
        watch.asked()
        progress(.closingApp)
    }

    func showUpdateInstalledAndRelaunched(_ relaunched: Bool, acknowledgement: @escaping () -> Void) { acknowledgement() }

    func dismissUpdateInstallation() {}
}

/// When the command stops waiting for Sparkle, counted in seconds.
struct UpdateWatch: Equatable {
    enum Verdict { case appStays, stalled }

    /// An app that is asked to quit may stay, for example with an open question. Sparkle's installer goes on waiting.
    static let quitLimit = 60
    /// Nothing was heard of Sparkle. An app that has quit is being replaced, which may take a while on a slow disk.
    static let silenceLimit = 300

    private(set) var askedToQuit = false
    private var open = 0
    private var silent = 0

    mutating func heard() { silent = 0 }

    mutating func asked() {
        askedToQuit = true
        silent = 0
    }

    /// Once a second.
    mutating func tick(appRuns: Bool) -> Verdict? {
        silent += 1
        if askedToQuit, appRuns {
            open += 1
            if open >= Self.quitLimit { return .appStays }
        }
        return silent >= Self.silenceLimit ? .stalled : nil
    }
}

/// Whether Sparkle's installer has macOS ask for an administrator, which only its own code knows.
@MainActor
enum InstallerQuestions {
    /// Sparkle's own answer, given again when it starts the installer. Yes when it cannot be asked.
    static func needed(toReplace app: String) -> Bool {
        typealias Needs = @convention(c) (NSString) -> ObjCBool
        let anywhere = UnsafeMutableRawPointer(bitPattern: -2)  // RTLD_DEFAULT
        guard let needs = dlsym(anywhere, "SPUSystemNeedsAuthorizationAccessForBundlePath") else { return true }
        return unsafeBitCast(needs, to: Needs.self)(app as NSString).boolValue
    }

    /// From now on Sparkle ends an update with `SUInstallationAuthorizeLaterError` where it would ask, whatever it
    /// finds when it starts the installer. Its launcher has a parameter for that, but an updater the user started cannot
    /// set it, so it is set here on the way. False when the pinned Sparkle has no such launcher (`CommandLineUpdaterTests`).
    static func forbid(in launcher: String = "SUInstallerLauncher") -> Bool {
        typealias Launch = @convention(c) (AnyObject, Selector, NSString?, NSString?, NSString?, ObjCBool, AnyObject?) -> Void
        guard let method = NSClassFromString(launcher).flatMap({ class_getInstanceMethod($0, launch) }) else { return false }
        let original = unsafeBitCast(method_getImplementation(method), to: Launch.self)
        let silent: @convention(block) (AnyObject, NSString?, NSString?, NSString?, ObjCBool, AnyObject?) -> Void = {
            original($0, launch, $1, $2, $3, false, $5)
        }
        method_setImplementation(method, imp_implementationWithBlock(silent))
        return true
    }

    static let launch = NSSelectorFromString(
        "launchInstallerWithHostBundlePath:mainBundlePath:installationType:allowingDriverInteraction:completion:")
}
