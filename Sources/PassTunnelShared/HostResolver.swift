import Foundation

/// Name lookups for the client (`ConnectionManager.lookUp`, `diagnose`): numeric results only, bounded in time. Root never
/// looks a name up to decide about a route.
public enum HostResolver {
    /// The addresses `name` resolves to now (IPv4 and IPv6), empty when it does not or not within `timeout`: the
    /// lookup runs on its own thread, which is left to finish on its own after the time limit.
    public static func addresses(of name: String, timeout: TimeInterval = 5) -> [IPAddress] {
        final class Box: @unchecked Sendable {
            let lock = NSLock()
            var value: [IPAddress] = []
        }
        let box = Box()
        let done = DispatchSemaphore(value: 0)
        let thread = Thread {
            let found = lookup(name)
            box.lock.lock()
            box.value = found
            box.lock.unlock()
            done.signal()
        }
        thread.start()
        guard done.wait(timeout: .now() + timeout) == .success else { return [] }
        box.lock.lock()
        defer { box.lock.unlock() }
        return box.value
    }

    /// Synchronous system lookup for callers that provide their own deadline. The limit counts unique addresses.
    public static func lookup(_ name: String, limit: Int = .max) -> [IPAddress] {
        guard limit > 0 else { return [] }
        var hints = addrinfo()
        hints.ai_family = AF_UNSPEC
        #if os(Linux)
        hints.ai_socktype = Int32(SOCK_STREAM.rawValue)
        #else
        hints.ai_socktype = SOCK_STREAM
        #endif
        var first: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(name, nil, &hints, &first) == 0 else { return [] }
        defer { freeaddrinfo(first) }
        var out: [IPAddress] = []
        var seen = Set<IPAddress>()
        var cursor = first
        while out.count < limit, let entry = cursor?.pointee {
            defer { cursor = entry.ai_next }
            guard let sa = entry.ai_addr else { continue }
            let length = Int(entry.ai_addrlen)
            let bytes = [UInt8](UnsafeRawBufferPointer(start: UnsafeRawPointer(sa), count: length))
            var address: IPAddress?
            switch Int32(sa.pointee.sa_family) {
            case AF_INET where bytes.count >= 8: address = IPAddress(bytes: Array(bytes[4..<8]))
            case AF_INET6 where bytes.count >= 24: address = IPAddress(bytes: Array(bytes[8..<24]))
            default: break
            }
            if let address, seen.insert(address).inserted { out.append(address) }
        }
        return out
    }
}
