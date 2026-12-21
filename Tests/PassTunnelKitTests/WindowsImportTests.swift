import Foundation
import PassTunnelVPNConfig
import XCTest

@testable import PassTunnelKit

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
            """)
        XCTAssertEqual(options.leftOut.map(\.line), [2, 9])
        XCTAssertEqual(options.leftOut.map(\.name), ["block-outside-dns", "register-dns"])
        XCTAssertEqual(options.withoutEffect, [2, 4, 5, 9], "the service follows a filter and DNS itself, so nothing is lost of them")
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
        let note = parent.resolvingSymlinksInPath().appendingPathComponent("note.txt").path
        let found = try outside("ca ca.crt", "cert ../note.txt", "ca \(note)")
        XCTAssertEqual(found.map(\.line), [2, 3], "each of them, also a second one of its kind")
        XCTAssertEqual(found.map(\.path), [note, note])
        #if !os(Windows)
        try FileManager.default.createSymbolicLink(
            at: folder.appendingPathComponent("link.crt"), withDestinationURL: parent.appendingPathComponent("note.txt"))
        XCTAssertEqual(try outside("ca link.crt").map(\.path), [note], "a link leads out, too")
        #endif
    }

    func testPlacesOnWindows() throws {
        let folder = try XCTUnwrap(WindowsPath(folder: #"C:\Users\alice\Downloads"#))
        for (path, place) in [
            "ca.crt": nil, #"keys\ca.crt"#: nil, #"C:\Users\alice\Downloads\ca.crt"#: nil,
            #"..\Documents\note.txt"#: #"C:\Users\alice\Documents\note.txt"#,
            "D:/note.txt": #"D:\note.txt"#, "/note.txt": #"C:\note.txt"#
        ] {
            XCTAssertEqual(OVPNInliner.windowsPlaceOutside(path, folder: folder), place, path)
        }
    }
}
