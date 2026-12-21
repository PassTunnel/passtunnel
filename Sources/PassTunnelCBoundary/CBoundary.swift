#if os(Windows)
import FoundationEssentials
#else
import Foundation
#endif

/// What both C libraries share: how bytes come in and go out (docs/WINDOWS_C_INTERFACE.md).
package enum CBoundary {
    /// Raised with every change a caller has to follow; `PassTunnelCore.cs` refuses any other number.
    package static let version: Int32 = 1

    /// What a call returns. The numbers are part of the interface.
    package enum Status: Int32, Error {
        case ok = 0
        case invalidArgument = 1
        case tooLarge = 2
        case invalidUTF8 = 3
        case invalidRequest = 4
        case unknownOperation = 5
        case failed = 6
    }

    /// The UTF-8 text at `start`. Refuses invalid UTF-8 instead of repairing it, and keeps a byte order mark.
    package static func text(_ start: UnsafePointer<UInt8>?, _ length: Int, limit: Int) throws -> String {
        guard length >= 0, start != nil || length == 0 else { throw Status.invalidArgument }
        guard length <= limit else { throw Status.tooLarge }
        let bytes = UnsafeBufferPointer(start: start, count: length)
        let text = String(decoding: bytes, as: UTF8.self)
        guard text.utf8.elementsEqual(bytes) else { throw Status.invalidUTF8 }
        return text
    }

    /// Runs `body` and hands its result to the caller, who gives it back with `free`.
    package static func reply(
        _ result: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>?, _ resultLength: UnsafeMutablePointer<Int>?,
        _ body: () throws -> Data
    ) -> Int32 {
        guard let result, let resultLength else { return Status.invalidArgument.rawValue }
        result.pointee = nil
        resultLength.pointee = 0
        do {
            var data = try body()
            let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: data.count)
            data.copyBytes(to: buffer, count: data.count)
            result.pointee = buffer
            resultLength.pointee = data.count
            data.resetBytes(in: data.startIndex..<data.endIndex)
            return Status.ok.rawValue
        } catch {
            return (error as? Status ?? .failed).rawValue
        }
    }

    /// Wipes and frees what `reply` handed out.
    package static func free(_ buffer: UnsafeMutablePointer<UInt8>?, _ length: Int) {
        guard let buffer else { return }
        buffer.update(repeating: 0, count: max(0, length))
        buffer.deallocate()
    }
}
