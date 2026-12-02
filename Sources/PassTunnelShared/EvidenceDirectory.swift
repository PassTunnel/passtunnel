import Foundation

#if canImport(Glibc)
import Glibc
#endif

/// A session directory as one launch's route evidence uses it (#325, `SessionRoutes`): opened once and checked (a
/// directory, not a link, owned by root, writable by nobody else), then every read and every publication goes through
/// that descriptor (`openat`, `fstatat`, `renameatx_np`), never the path again. A directory made anew at that path for a
/// later launch is another directory: nothing of this launch's reads it or writes into it.
public final class EvidenceDirectory: @unchecked Sendable {
    public let fd: Int32
    /// For messages only.
    public let path: String

    /// Opens and checks `path`; nil when it is not such a directory.
    public init?(path: String) {
        let fd = open(path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        var st = stat()
        guard fstat(fd, &st) == 0, (st.st_mode & S_IFMT) == S_IFDIR, st.st_uid == geteuid(), st.st_mode & 0o022 == 0 else {
            close(fd)
            return nil
        }
        self.fd = fd
        self.path = path
    }

    deinit { close(fd) }

    /// The entry's status, not following a link; nil when it is not there.
    public func status(_ name: String) -> stat? {
        var st = stat()
        return fstatat(fd, name, &st, AT_SYMLINK_NOFOLLOW) == 0 ? st : nil
    }

    public func exists(_ name: String) -> Bool { status(name) != nil }

    /// The text of the entry when it is a regular file of root's (the caller's), of one link, at most `maxBytes`; nil
    /// otherwise.
    public func text(_ name: String, maxBytes: Int) -> String? {
        let file = openat(fd, name, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        guard file >= 0 else { return nil }
        defer { close(file) }
        return Self.read(file, maxBytes: maxBytes)
    }

    /// The text of an open file, checked as `text` checks it (one link; none once a clean-up removed it after it was
    /// opened, which leaves what was opened).
    static func read(_ file: Int32, maxBytes: Int) -> String? {
        var st = stat()
        guard fstat(file, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG, st.st_uid == geteuid(), st.st_nlink <= 1,
            st.st_size <= maxBytes
        else { return nil }
        var bytes = [UInt8](repeating: 0, count: maxBytes + 1)
        var count = 0
        while count < bytes.count {
            let n = bytes.withUnsafeMutableBytes { pread(file, $0.baseAddress! + count, $0.count - count, off_t(count)) }
            if n < 0, errno == EINTR { continue }
            guard n >= 0 else { return nil }
            if n == 0 { break }
            count += n
        }
        guard count <= maxBytes else { return nil }
        return String(data: Data(bytes[..<count]), encoding: .utf8)
    }

    /// Publishes `text` as `name` only once it is written whole: into a temporary name of this writer's own
    /// (`.<name>.<pid>.<random>.new`, a new file, never followed), then renamed to `name` only when no such name exists
    /// (`renameatx_np` with `RENAME_EXCL` on the Mac: one name at every moment, also after a crash; Linux, which
    /// publishes nothing of this, links and unlinks). Not synced: the run directory does not outlive a restart, and a
    /// stalled disk must not hold a session up. False when the name existed already (the caller reads the winner back)
    /// or `gate` refused.
    public func publish(_ text: String, as name: String, gate: SessionRoutes.PublishGate? = nil) throws -> Bool {
        let temporary = "." + name + ".\(getpid()).\(String(UInt64.random(in: 0...UInt64.max), radix: 16)).new"
        defer { unlinkat(fd, temporary, 0) }
        let file = openat(fd, temporary, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard file >= 0 else { throw HelperCore.Failure.system("create \(path)/\(temporary)", errno) }
        var written = 0
        let bytes = Array(text.utf8)
        while written < bytes.count {
            let n = bytes.withUnsafeBytes { write(file, $0.baseAddress! + written, bytes.count - written) }
            if n < 0, errno == EINTR { continue }
            guard n > 0 else {
                let failure = errno
                close(file)
                throw HelperCore.Failure.system("write \(path)/\(temporary)", failure)
            }
            written += n
        }
        _ = fchmod(file, 0o600)
        close(file)
        if let gate, !gate.begin() { return false }
        #if os(macOS)
        let published = renameatx_np(fd, temporary, fd, name, UInt32(RENAME_EXCL)) == 0
        #else
        let published = linkat(fd, temporary, fd, name, 0) == 0
        #endif
        if !published {
            if errno == EEXIST { return false }
            throw HelperCore.Failure.system("publish \(path)/\(name)", errno)
        }
        return true
    }
}
