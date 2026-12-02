import Foundation

#if os(macOS)
/// A directory's change events (an entry created, linked or renamed in it), on a queue: how the helper learns the
/// moment a session's route-up hook published `routes.env` (#325), for as long as the session runs, without polling.
public final class DirectoryWatch {
    private let source: DispatchSourceFileSystemObject

    /// Watches `path`; nil when it cannot be opened. `onChange` runs on `queue` after each change, and once when the
    /// watch is registered with the kernel (a change before that sends no event, so it is looked for then).
    public init?(path: String, queue: DispatchQueue, onChange: @escaping () -> Void) {
        let fd = open(path, O_EVTONLY | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        source = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .link, .rename], queue: queue)
        source.setEventHandler(handler: onChange)
        source.setRegistrationHandler(handler: onChange)
        source.setCancelHandler { close(fd) }
        source.resume()
    }

    public func cancel() { source.cancel() }

    deinit { source.cancel() }
}
#endif
