import Foundation
import PassTunnelVPNConfig
import XCTest

@testable import PassTunnelKit

#if os(Windows)
import WinSDK
#endif

/// What the app for Windows shows before it adds a profile.
final class WindowsImportTests: XCTestCase {
    func testOptionsForWindowsHaveTheirLines() {
        let options = OVPNWindowsOptions(
            """
            client
            setenv opt block-outside-dns
            route-nopull
            pull-filter ignore route-ipv6
            dhcp-option DNS 10.8.0.1
            <ca>
            register-dns
            </ca>
            --Register-DNS
            redirect-gateway def1 block-local
            cryptoapicert SUBJ:alice
            route-delay 2
            """)
        XCTAssertEqual(options.leftOut.map(\.line), [2, 9, 12])
        XCTAssertEqual(options.leftOut.map(\.name), ["block-outside-dns", "register-dns", "route-delay"])
        XCTAssertEqual(options.withoutEffect, [2, 4, 5, 9, 12], "the service follows a filter and DNS itself, so nothing is lost of them")
        XCTAssertEqual(options.refused.map(\.line), [10, 11])
        XCTAssertTrue(options.pullsOptions && options.ignoresPushedRoutes)
        XCTAssertEqual(options.dnsOptions, [["dhcp-option", "DNS", "10.8.0.1"]])
    }

    func testFilesOutsideTheFolderAreNamedInFull() throws {
        let parent = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let folder = parent.appendingPathComponent("vpn"), keys = folder.appendingPathComponent("keys")
        try FileManager.default.createDirectory(at: keys, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: parent) }
        for file in [parent.appendingPathComponent("note.txt"), folder.appendingPathComponent("ca.crt"), keys.appendingPathComponent("alice.key")] {
            try Data("text\n".utf8).write(to: file)
        }
        func outside(_ lines: String...) throws -> [OVPNImportReport.OutsideFile] {
            try OVPNImportReport.make(lines.joined(separator: "\n"), baseDir: folder).outside
        }
        XCTAssertEqual(try outside("ca ca.crt", "key keys/alice.key", "cert keys/../ca.crt"), [])
        #if os(Windows)
        let note = try longName(parent) + #"\note.txt"#
        #else
        let note = parent.resolvingSymlinksInPath().appendingPathComponent("note.txt").path
        #endif
        let found = try outside("ca ca.crt", "cert ../note.txt", "ca '\(note)'")
        XCTAssertEqual(found.map(\.line), [2, 3], "each of them, also a second one of its kind")
        XCTAssertEqual(found.map(\.path), [note, note])
        #if !os(Windows)
        try FileManager.default.createSymbolicLink(
            at: folder.appendingPathComponent("link.crt"), withDestinationURL: parent.appendingPathComponent("note.txt"))
        XCTAssertEqual(try outside("ca link.crt").map(\.path), [note], "a link leads out, too")
        #endif
    }

    #if os(Windows)
    private func longName(_ url: URL) throws -> String { try name(url, GetLongPathNameW) }

    private func name(_ url: URL, _ call: (LPCWSTR?, LPWSTR?, DWORD) -> DWORD) throws -> String {
        let path = url.path.replacingOccurrences(of: "/", with: "\\")
        let name = [UInt16](unsafeUninitializedCapacity: 32768) { buffer, count in
            count = path.withCString(encodedAs: UTF16.self) { Int(call($0, buffer.baseAddress, DWORD(buffer.count))) }
        }
        return try XCTUnwrap(name.isEmpty ? nil : String(decoding: name, as: UTF16.self))
    }

    /// The folder and the file each with its long name, its short one, and other capitals.
    func testTheFolderIsTheSameHoweverItIsWritten() throws {
        // The drive of the runner gives new folders no short name. The user's has one, and so has this path.
        let parent = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let folder = parent.appendingPathComponent("vpn")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: parent) }
        for file in [parent.appendingPathComponent("note.txt"), folder.appendingPathComponent("ca.crt")] { try Data("text\n".utf8).write(to: file) }
        let long = try longName(folder), short = try name(folder, GetShortPathNameW)
        let note = try longName(parent) + #"\note.txt"#
        for base in [long, short, long.uppercased()] {
            for written in [long, short, long.uppercased()] {
                let config = "ca '\(written)\\ca.crt'\nca '\(written)\\..\\note.txt'"
                let found = try OVPNImportReport.make(config, baseDir: URL(fileURLWithPath: base)).outside
                XCTAssertEqual(found.map(\.path), [note], "\(written) from \(base)")
            }
        }
        try XCTSkipIf(long == short, "this drive has no short names, so they were not tried")
    }
    #endif

    func testPlacesOnWindows() throws {
        let folder = try XCTUnwrap(WindowsPath(folder: #"C:\Users\alice\Downloads"#))
        for (path, place) in [
            "ca.crt": nil, #"keys\ca.crt"#: nil, #"C:\Users\alice\Downloads\ca.crt"#: nil,
            #"..\Documents\note.txt"#: #"C:\Users\alice\Documents\note.txt"#,
            "D:/note.txt": #"D:\note.txt"#, "/note.txt": #"C:\note.txt"#
        ] {
            XCTAssertEqual(OVPNInliner.windowsPlaceOutside(try XCTUnwrap(WindowsPath(path, in: folder)), folder: folder), place, path)
        }
    }

    func testFinalNamesOfWindows() {
        for (name, text) in [
            #"\\?\C:\Users\alice\vpn"#: "C:/Users/alice/vpn", #"\\?\UNC\files\team\vpn"#: "//files/team/vpn",
            #"\\?\Volume{0a1b}\vpn"#: nil, #"C:\Users"#: nil, "": nil
        ] {
            XCTAssertEqual(WindowsPath(finalName: name)?.text, text, name)
        }
    }
}
