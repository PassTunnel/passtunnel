#if os(Windows)
import Foundation
import PassTunnelVPNConfig
import WinSDK

extension OVPNInliner {
    static func readReferencedOnWindows(_ path: String, baseDir: URL, insideBaseDir: Bool) throws -> Data {
        guard let folder = WindowsPath(folder: baseDir.path), let file = WindowsPath(path, in: folder),
            !insideBaseDir || file.isInside(folder)
        else { throw PTError.ovpnReferencedFile(path) }
        // A link can lead to a server too. Each step is opened as itself, not as what it leads to, which holds as long as
        // nothing before it is a link. The links in `baseDir` are the user's.
        for step in file.steps(from: folder) {
            let isFile = step == file.text
            let handle = try open(step, access: isFile ? DWORD(GENERIC_READ) : DWORD(FILE_READ_ATTRIBUTES), as: path)
            defer { CloseHandle(handle) }
            var info = FILE_ATTRIBUTE_TAG_INFO()
            guard GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &info, DWORD(MemoryLayout<FILE_ATTRIBUTE_TAG_INFO>.size)),
                !isLink(info)
            else { throw PTError.ovpnReferencedFile(path) }
            if isFile { return try content(of: handle, info.FileAttributes, as: path) }
        }
        throw PTError.ovpnReferencedFile(path)  // the folder itself, or one above it
    }

    /// The path as Windows has it, with long names. Only for the config's folder, whose links are the user's and are followed, and for a file
    /// that `readReferencedOnWindows` has read: opening another one could lead to a server.
    static func finalPath(of place: WindowsPath, isFile: Bool) -> WindowsPath? {
        guard let handle = try? open(place.text, access: DWORD(FILE_READ_ATTRIBUTES), as: place.text, followingLinks: !isFile) else { return nil }
        defer { CloseHandle(handle) }
        let name = [UInt16](unsafeUninitializedCapacity: 32768) { buffer, count in
            // Too small a buffer gives the size it needs, an error 0.
            let length = Int(GetFinalPathNameByHandleW(handle, buffer.baseAddress, DWORD(buffer.count), DWORD(FILE_NAME_NORMALIZED)))
            count = length < buffer.count ? length : 0
        }
        return WindowsPath(finalName: String(decoding: name, as: UTF16.self))
    }

    /// Whether it stands for another file or folder: a symbolic link, a junction or a mounted volume. Other reparse points,
    /// such as the files OneDrive has yet to download, are files of their own. The bit is that of `IsReparseTagNameSurrogate`.
    private static func isLink(_ info: FILE_ATTRIBUTE_TAG_INFO) -> Bool {
        info.FileAttributes & DWORD(FILE_ATTRIBUTE_REPARSE_POINT) != 0 && info.ReparseTag & 0x2000_0000 != 0
    }

    private static let share = DWORD(FILE_SHARE_READ) | DWORD(FILE_SHARE_WRITE) | DWORD(FILE_SHARE_DELETE)

    private static func open(_ step: String, access: DWORD, as path: String, followingLinks: Bool = false) throws -> HANDLE {
        let flags = DWORD(FILE_FLAG_BACKUP_SEMANTICS) | (followingLinks ? 0 : DWORD(FILE_FLAG_OPEN_REPARSE_POINT))
        // With this prefix Windows takes the path as it is: no limit of 260 characters, and COM1 is a file like any other.
        let name = step.replacingOccurrences(of: "/", with: "\\")
        let full = name.hasPrefix("\\\\") ? "\\\\?\\UNC" + name.dropFirst() : "\\\\?\\" + name
        let (handle, error) = full.withCString(encodedAs: UTF16.self) {
            let handle = CreateFileW($0, access, share, nil, DWORD(OPEN_EXISTING), flags, nil)
            return (handle, GetLastError())
        }
        guard let handle, handle != INVALID_HANDLE_VALUE else {
            let isThere = error == DWORD(ERROR_ACCESS_DENIED) || error == DWORD(ERROR_SHARING_VIOLATION)
            throw isThere ? PTError.fileError(path) : PTError.ovpnReferencedFile(path)
        }
        return handle
    }

    private static func content(of file: HANDLE, _ attributes: DWORD, as path: String) throws -> Data {
        guard GetFileType(file) == DWORD(FILE_TYPE_DISK), attributes & DWORD(FILE_ATTRIBUTE_DIRECTORY) == 0 else {
            throw PTError.ovpnReferencedFile(path)
        }
        var size = LARGE_INTEGER()
        guard GetFileSizeEx(file, &size) else { throw PTError.fileError(path) }
        guard size.QuadPart <= Int64(maxReferencedFileSize) else { throw PTError.fileTooLarge(path) }

        // What is not on the disk yet is only sure to be fetched for a handle that does not ask for the reparse point.
        // This opens the same file again, not its path.
        guard attributes & (DWORD(FILE_ATTRIBUTE_REPARSE_POINT) | DWORD(FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS)) != 0 else {
            return try read(file, as: path)
        }
        guard let again = ReOpenFile(file, DWORD(GENERIC_READ), share, 0), again != INVALID_HANDLE_VALUE else { throw PTError.fileError(path) }
        defer { CloseHandle(again) }
        return try read(again, as: path)
    }

    /// The file may have grown since its size was read.
    private static func read(_ file: HANDLE, as path: String) throws -> Data {
        let limit = maxReferencedFileSize + 1
        let bytes = try [UInt8](unsafeUninitializedCapacity: limit) { buffer, count in
            while count < limit {
                var read: DWORD = 0
                guard ReadFile(file, buffer.baseAddress! + count, DWORD(limit - count), &read, nil) else { throw PTError.fileError(path) }
                if read == 0 { break }
                count += Int(read)
            }
        }
        guard bytes.count < limit else { throw PTError.fileTooLarge(path) }
        return Data(bytes)
    }
}
#endif
