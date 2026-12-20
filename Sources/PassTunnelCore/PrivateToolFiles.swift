import Foundation

#if canImport(Glibc)
import Glibc
#endif

/// Holds an exclusive lock on each temporary directory until its last file is unlinked.
/// Creation and shutdown share a lock so a worker cannot publish another key after cleanup.
public final class PrivateToolFiles: @unchecked Sendable {
    public static let shared = PrivateToolFiles()

    enum Purpose: String, CaseIterable {
        case signin, `import`

        var prefix: String { "passtunnel-\(rawValue)-" }
        var files: [String] {
            switch self {
            case .signin: return ["client.key", "client.pem", "openconnect.conf"]
            case .import: return ["input"]
            }
        }
    }

    private let lock = NSLock()
    private var active: [String: (Int32, Purpose)] = [:]
    private var stopping = false

    func create(_ purpose: Purpose, in base: String) throws -> String {
        lock.lock()
        defer { lock.unlock() }
        guard !stopping else { throw CancellationError() }
        var template = Array((base + (base.hasSuffix("/") ? "" : "/") + purpose.prefix + "XXXXXX").utf8CString)
        guard let made = mkdtemp(&template) else { throw CocoaError(.fileWriteUnknown) }
        let path = String(cString: made)
        guard let fd = Self.acquire(path) else {
            rmdir(path)
            throw CocoaError(.fileWriteUnknown)
        }
        active[path] = (fd, purpose)
        return path
    }

    private static func acquire(_ path: String) -> Int32? {
        let fd = open(path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_uid == geteuid(), info.st_mode & 0o777 == 0o700,
            flock(fd, LOCK_EX | LOCK_NB) == 0, info.st_nlink > 0
        else {
            close(fd)
            return nil
        }
        return fd
    }

    private static func clean(_ path: String, _ fd: Int32, _ purpose: Purpose) {
        defer { close(fd) }
        for name in purpose.files { unlinkat(fd, name, 0) }
        rmdir(path)
    }

    func write(_ data: Data, in path: String, file: String) throws {
        lock.lock()
        defer { lock.unlock() }
        guard let (_, purpose) = active[path], purpose.files.contains(file) else { throw CancellationError() }
        try AnyConnectSignIn.writeNewFile(path + "/" + file, data)
    }

    func remove(_ path: String) {
        lock.lock()
        defer { lock.unlock() }
        if let (fd, purpose) = active.removeValue(forKey: path) { Self.clean(path, fd, purpose) }
    }

    public func shutdown() {
        lock.lock()
        defer { lock.unlock() }
        stopping = true
        for (path, entry) in active { Self.clean(path, entry.0, entry.1) }
        active.removeAll()
    }

    public static func sweep() {
        guard geteuid() != 0 else { return }
        sweep(in: NSTemporaryDirectory(), purpose: .signin)
        sweep(in: "/tmp", purpose: .import)
    }

    static func sweep(in base: String, purpose: Purpose) {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: base) else { return }
        for name in names where name.hasPrefix(purpose.prefix) {
            let suffix = name.dropFirst(purpose.prefix.count)
            guard suffix.count == 6, suffix.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber) }) else { continue }
            let path = (base as NSString).appendingPathComponent(name)
            guard let fd = acquire(path) else { continue }
            clean(path, fd, purpose)
        }
    }
}
