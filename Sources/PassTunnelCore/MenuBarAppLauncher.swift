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
