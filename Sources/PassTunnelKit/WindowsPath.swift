import Foundation

/// Where a path in a config leads on Windows, worked out from the text alone. Opening a path on another computer
/// offers the user's Windows sign-in to it, so a config must not be able to name one, however it writes it.
/// Foundation's path functions are no help: they already open what they are given.
///
/// Bytes, not characters: a slash before a combining accent is another Character, but still a slash for Windows.
package struct WindowsPath {
    /// Windows takes no path of 32767 or more UTF-16 units, some of which it needs for itself. Foundation 6.4 does not
    /// return an error for one, it ends the process.
    static let maxLength = 32000

    /// `C:`, or `//server/share`. Nothing in a config leads out of it, except to a drive letter.
    let root: String
    /// Never empty, "." or "..".
    let components: [String]

    /// `folder` is the config's own, chosen by the user: a full path on a drive or on a network share.
    package init?(folder: String) {
        guard folder.utf8.prefix(2).allSatisfy(Self.isSlash) else {
            self.init(driveAndPath: folder)
            return
        }
        let names = Self.split(folder)
        // As a name, the "?" or "." of a device path is refused.
        guard names.count >= 2, Self.isName(names[0]), Self.isName(names[1]) else { return nil }
        self.init(root: "//\(names[0])/\(names[1])", adding: names.dropFirst(2), to: [])
    }

    /// What `GetFinalPathNameByHandle` returns: `\\?\C:\acme`, or `\\?\UNC\server\share\acme`. nil for a volume without a letter.
    init?(finalName: String) {
        let device = #"\\?\"#, server = #"\\?\UNC\"#
        if finalName.hasPrefix(server) {
            self.init(folder: #"\\"# + finalName.dropFirst(server.count))
        } else if finalName.hasPrefix(device) {
            self.init(driveAndPath: String(finalName.dropFirst(device.count)))
        } else {
            return nil
        }
    }

    /// `path` as a config names it: a path from `folder`, one from the root of `folder` (`/keys/ca.crt`), or a drive letter
    /// and a full path. nil for anything else, such as a server (`\\server`), a device (`\\?\`, `/??/`) or a stream (`a:b`).
    init?(_ path: String, in folder: WindowsPath) {
        let start = Array(path.utf8.prefix(2))
        if start.count == 2, start.allSatisfy(Self.isSlash) { return nil }
        if start.last == UInt8(ascii: ":") {
            self.init(driveAndPath: path)
        } else {
            self.init(root: folder.root, adding: Self.split(path), to: start.first.map(Self.isSlash) == true ? [] : folder.components)
        }
    }

    private init?(driveAndPath path: String) {
        let start = Array(path.utf8.prefix(3))
        guard start.count == 3, (UInt8(ascii: "a")...UInt8(ascii: "z")).contains(start[0] | 0x20), start[1] == UInt8(ascii: ":"),
            Self.isSlash(start[2])
        else { return nil }
        self.init(root: String(decoding: start.prefix(2), as: UTF8.self).uppercased(), adding: Self.split(path).dropFirst(), to: [])
    }

    private init?(root: String, adding names: some Sequence<String>, to components: [String]) {
        var components = components
        for name in names where name != "." {
            if name == ".." {
                _ = components.popLast()
            } else {
                guard Self.isName(name) else { return nil }
                components.append(name)
            }
        }
        self.root = root
        self.components = components
        guard text.utf16.count <= Self.maxLength else { return nil }
    }

    private static func isSlash(_ byte: UInt8) -> Bool { byte == UInt8(ascii: "/") || byte == UInt8(ascii: "\\") }

    private static func split(_ path: String) -> [String] {
        path.utf8.split(whereSeparator: isSlash).map { String(decoding: $0, as: UTF8.self) }
    }

    /// Whether Windows takes `name` as it is. It drops a space or dot at the end, which gives the name another meaning.
    private static func isName(_ name: String) -> Bool {
        guard let last = name.utf8.last, last != UInt8(ascii: " "), last != UInt8(ascii: ".") else { return false }
        return !name.utf8.contains { $0 < 0x20 || "<>:\"|?*".utf8.contains($0) }
    }

    package var text: String { root + "/" + components.joined(separator: "/") }

    /// How many components it shares with `folder`, from the root.
    private func shared(with folder: WindowsPath) -> Int {
        root == folder.root ? zip(components, folder.components).prefix { $0.utf8.elementsEqual($1.utf8) }.count : 0
    }

    func isInside(_ folder: WindowsPath) -> Bool {
        root == folder.root && shared(with: folder) == folder.components.count && components.count > folder.components.count
    }

    /// The paths from the first component that `folder` does not have to the whole path.
    func steps(from folder: WindowsPath) -> some Sequence<String> {
        components.indices.dropFirst(shared(with: folder)).lazy.map { root + "/" + components[...$0].joined(separator: "/") }
    }
}
