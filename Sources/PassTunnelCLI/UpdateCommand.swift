#if os(macOS)
import Foundation
import PassTunnelCore
import PassTunnelKit
import Security

/// What `passtunnel update` replaces the app with: Sparkle, given by the app target (`CommandLineUpdater`), so that
/// the command has the feed, the key and the checks of the app and none of its own.
@MainActor
public protocol AppUpdating: AnyObject {
    /// Only looks. The newer version there is, or nil. Failures are `AutomationError`s.
    func look() async throws -> String?
    /// This user cannot replace the app, so macOS asks for an administrator.
    var needsAdministrator: Bool { get }
    /// Looks and installs. Returns the version that is installed now, or nil when there is no newer one. Without
    /// `mayAsk` no question of macOS appears: it throws `UpdateConditions.questionForbidden` instead.
    func install(mayAsk: Bool, progress: @escaping (AppUpdateStep) -> Void) async throws -> String?
}

public enum AppUpdateStep: Equatable, Sendable {
    case found(String)
    case downloading
    case checking
    /// The app was asked to quit; it is replaced once it has.
    case closingApp
}

/// The result of `update --json` (docs/CLI-JSON.md, the same on Windows).
struct UpdateReport: Encodable, Equatable {
    enum Status: String, Encodable {
        case upToDate = "up_to_date"
        case available, installed
    }

    var status: Status
    var version: String
    var newVersion: String?
    var endsConnections: Bool?

    enum CodingKeys: String, CodingKey {
        case status, version
        case newVersion = "new_version"
        case endsConnections = "ends_connections"
    }

    init(_ status: Status, version: String, newVersion: String? = nil) {
        self.status = status
        self.version = version
        self.newVersion = newVersion
        // The helper runs the connections, and is replaced only after the last one ended (`HelperAutoUpdate`).
        endsConnections = newVersion == nil ? nil : false
    }
}

/// What is known before anything is downloaded, and why an update cannot be installed from here.
public struct UpdateConditions: Equatable {
    var isRoot = false
    /// Whether this login session has a desktop: Sparkle's installer and the question of macOS need one, and the
    /// app has to be closed on it.
    var hasDesktop = true

    @MainActor static func current() -> UpdateConditions {
        var session = SessionAttributeBits()
        let known = SessionGetInfo(callerSecuritySession, nil, &session) == errSessionSuccess
        return UpdateConditions(
            isRoot: geteuid() == 0, hasDesktop: known && session.contains(.sessionHasGraphicAccess))
    }

    public static var questionForbidden: AutomationError {
        AutomationError(
            .authUnavailable,
            String(localized: "macOS has to ask for an administrator to replace PassTunnel, and --no-auth-prompt forbids that. Nothing was changed."))
    }

    var refusal: AutomationError? {
        if isRoot {
            return AutomationError(
                .updateUnavailable,
                String(localized: "Run “passtunnel update” without sudo. macOS asks for an administrator if one is needed."))
        }
        if !hasDesktop {
            return AutomationError(
                .updateUnavailable,
                String(
                    localized:
                        "PassTunnel can be updated only in a session with a desktop, not over SSH. Nothing was changed. “passtunnel update --check” works here."
                ))
        }
        return nil
    }
}

extension CLIRunner {
    /// Asks nothing itself: the connections stay up (`UpdateReport`), so `--yes` has nothing to answer on the Mac.
    func update(check: Bool) async throws -> Int32 {
        guard let updater = updater?() else {
            throw AutomationError(
                .updateUnavailable, String(localized: "This copy of PassTunnel cannot update itself. Install PassTunnel.app and try again."))
        }
        let version = automation.versionReport().version
        if check {
            guard let new = try await updater.look() else { return try upToDate(version) }
            if json {
                try printJSON(UpdateReport(.available, version: version, newVersion: new))
            } else {
                CLITerminal.out(String(localized: "PassTunnel \(new) is available. Installed: \(version)."))
                CLITerminal.err(String(localized: "Run “passtunnel update” to install it."))
            }
            return AutomationExit.updateAvailable
        }

        if let refusal = updateConditions().refusal { throw refusal }
        let needsAdministrator = updater.needsAdministrator
        if needsAdministrator && options.noAuthPrompt { throw UpdateConditions.questionForbidden }
        guard let lock = try UpdateLock() else {
            throw AutomationError(.updateInProgress, String(localized: "Another “passtunnel update” is running."))
        }
        defer { lock.release() }
        // The app is open afterwards, as after `connect`: it brings the helper up to date.
        let reopen = appLauncher.reopening(optedOut: ProcessInfo.processInfo.environment["PASSTUNNEL_NO_APP"] == "1")
        var closedByInstaller = false
        let installed = try await updater.install(mayAsk: !options.noAuthPrompt) { step in
            switch step {
            case let .found(new):
                CLITerminal.err(String(localized: "PassTunnel \(new) is available. Installed: \(version)."))
                CLITerminal.err(String(localized: "PassTunnel closes if it is open. VPN connections stay up."))
            case .downloading: CLITerminal.err(String(localized: "Downloading…"))
            case .checking:
                CLITerminal.err(String(localized: "Checking the download…"))
                if needsAdministrator {
                    CLITerminal.err(String(localized: "macOS asks for an administrator to replace PassTunnel."))
                }
            case .closingApp:
                closedByInstaller = true
                CLITerminal.err(String(localized: "Waiting for PassTunnel to close…"))
            }
        }
        guard let installed else { return try upToDate(version) }
        await reopen(closedByInstaller)
        if json {
            try printJSON(UpdateReport(.installed, version: version, newVersion: installed))
        } else {
            CLITerminal.out(String(localized: "PassTunnel was updated from \(version) to \(installed)."))
        }
        return Exit.ok
    }

    private func upToDate(_ version: String) throws -> Int32 {
        if json {
            try printJSON(UpdateReport(.upToDate, version: version))
        } else {
            CLITerminal.out(String(localized: "PassTunnel \(version) is up to date."))
        }
        return Exit.ok
    }
}

/// One `passtunnel update` at a time for each user: a second one would take the installer away from the first.
struct UpdateLock {
    private let fd: Int32

    /// nil when another process has it.
    init?(paths: AppPaths = .default) throws {
        let path = paths.root.appendingPathComponent(".update.lock").path
        do { try paths.ensureDirectories() } catch { throw AutomationError(.updateFailed, error.localizedDescription) }
        fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0o600)
        guard fd >= 0 else { throw AutomationError(.updateFailed, PTError.fileError(path).localizedDescription) }
        guard flock(fd, LOCK_EX | LOCK_NB) == 0 else {
            let isTaken = errno == EWOULDBLOCK
            close(fd)
            if isTaken { return nil }
            throw AutomationError(.updateFailed, PTError.fileError(path).localizedDescription)
        }
    }

    func release() { close(fd) }
}
#endif
