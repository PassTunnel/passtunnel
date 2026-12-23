import Foundation

#if os(macOS)
import AppKit
import PassTunnelShared
#endif

/// Opens the app bundled with the command, without bringing it to the foreground.
public struct MenuBarAppLauncher {
    let appURL: @MainActor () -> URL?
    let isRunning: @MainActor (URL) -> Bool
    let open: @MainActor (URL) -> Void

    static func shouldLaunch(appURL: URL?, isRunning: Bool, optedOut: Bool) -> Bool {
        appURL != nil && !isRunning && !optedOut
    }

    @MainActor func launchIfNeeded(optedOut: Bool) {
        let url = appURL()
        if Self.shouldLaunch(appURL: url, isRunning: url.map(isRunning) ?? false, optedOut: optedOut),
            let url
        {
            open(url)
        }
    }

    /// For a command that replaces the app: notes now where the app is and whether it runs, and returns what
    /// opens it afterwards. Afterwards this process's own path leads to the replaced copy. Waits until it runs: a
    /// command that ends right after `open` opens nothing.
    @MainActor public func reopening(optedOut: Bool) -> @MainActor () async -> Void {
        let url = appURL()
        guard let url, Self.shouldLaunch(appURL: url, isRunning: isRunning(url), optedOut: optedOut) else { return {} }
        return {
            open(url)
            for _ in 0..<50 where !isRunning(url) { try? await Task.sleep(nanoseconds: 100_000_000) }
        }
    }

    #if os(macOS)
    public static let system = Self(
        appURL: {
            guard let path = HelperBuild.currentExecutablePath,
                let url = enclosingApp(for: URL(fileURLWithPath: path)),
                Bundle(url: url)?.bundleIdentifier != nil
            else { return nil }
            return url
        },
        isRunning: { url in
            guard let bundleID = Bundle(url: url)?.bundleIdentifier else { return false }
            return NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
                .contains { !$0.isTerminated && $0.processIdentifier != getpid() }
        },
        open: { url in
            let configuration = NSWorkspace.OpenConfiguration()
            configuration.activates = false
            configuration.arguments = [LoginItem.backgroundArgument]
            configuration.addsToRecentItems = false
            NSWorkspace.shared.openApplication(at: url, configuration: configuration, completionHandler: nil)
        })

    static func enclosingApp(for executable: URL) -> URL? {
        var directory = executable.resolvingSymlinksInPath().deletingLastPathComponent()
        while directory.path != "/" && !directory.path.isEmpty {
            if directory.pathExtension == "app" { return directory }
            directory.deleteLastPathComponent()
        }
        return nil
    }
    #else
    public static let system = Self(appURL: { nil }, isRunning: { _ in false }, open: { _ in })
    #endif
}
