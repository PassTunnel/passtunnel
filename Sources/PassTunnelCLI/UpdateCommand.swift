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
    /// Looks and installs. Returns the version that is installed now, or nil when there is no newer one.
    func install(progress: @escaping (AppUpdateStep) -> Void) async throws -> String?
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
struct UpdateConditions: Equatable {
    var isRoot = false
    /// Whether this login session has a desktop: Sparkle's installer and the question of macOS need one, and the
    /// app has to be closed on it.
    var hasDesktop = true
    /// This user cannot replace the app, so macOS asks for an administrator.
    var needsAdministrator = false

    @MainActor static func current() -> UpdateConditions {
        var session = SessionAttributeBits()
        let known = SessionGetInfo(callerSecuritySession, nil, &session) == errSessionSuccess
        return UpdateConditions(
            isRoot: geteuid() == 0, hasDesktop: known && session.contains(.sessionHasGraphicAccess),
            needsAdministrator: !canReplace(Bundle.main.bundleURL))
    }

    /// As Sparkle decides it: the app and its folder can be written, and a new copy can get the same owner.
    static func canReplace(_ app: URL) -> Bool {
        let folder = app.deletingLastPathComponent()
        guard access(app.path, W_OK) == 0, access(folder.path, W_OK) == 0 else { return false }
        var info = stat()
        return stat(app.path, &info) == 0 && info.st_uid == geteuid()
    }

    func refusal(noAuthPrompt: Bool) -> AutomationError? {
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
        if needsAdministrator && noAuthPrompt {
            return AutomationError(
                .authUnavailable,
                String(
                    localized: "macOS has to ask for an administrator to replace PassTunnel, and --no-auth-prompt forbids that. Nothing was changed.")
            )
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

        let conditions = updateConditions()
        if let refusal = conditions.refusal(noAuthPrompt: options.noAuthPrompt) { throw refusal }
        guard let lock = try UpdateLock() else {
            throw AutomationError(.updateInProgress, String(localized: "Another “passtunnel update” is running."))
        }
        defer { lock.release() }
        // An app that was closed is opened in the menu bar, as `connect` does: it brings the helper up to date.
        let reopen = appLauncher.reopening(optedOut: ProcessInfo.processInfo.environment["PASSTUNNEL_NO_APP"] == "1")
        let installed = try await updater.install { step in
            switch step {
            case let .found(new):
                CLITerminal.err(String(localized: "PassTunnel \(new) is available. Installed: \(version)."))
                CLITerminal.err(String(localized: "PassTunnel closes if it is open. VPN connections stay up."))
            case .downloading: CLITerminal.err(String(localized: "Downloading…"))
            case .checking:
                CLITerminal.err(String(localized: "Checking the download…"))
                if conditions.needsAdministrator {
                    CLITerminal.err(String(localized: "macOS asks for an administrator to replace PassTunnel."))
                }
            case .closingApp: CLITerminal.err(String(localized: "Waiting for PassTunnel to close…"))
            }
        }
        guard let installed else { return try upToDate(version) }
        await reopen()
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
        try paths.ensureDirectories()
        let path = paths.root.appendingPathComponent(".update.lock").path
        fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, 0o600)
        guard fd >= 0 else { throw PTError.fileError(path) }
        guard flock(fd, LOCK_EX | LOCK_NB) == 0 else {
            close(fd)
            return nil
        }
    }

    func release() { close(fd) }
}
#endif
