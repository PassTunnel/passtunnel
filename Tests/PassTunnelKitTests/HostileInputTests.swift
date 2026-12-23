import Foundation
import XCTest

@testable import PassTunnelKit
@testable import PassTunnelVPNConfig

/// Values only a caller of the C interface (docs/WINDOWS_C_INTERFACE.md) could pass: none may stop the process.
final class HostileInputTests: XCTestCase {
    func testRemainingWithAnAbsurdPeriodBefore1970() {
        for period in [Int.max, Int.max - 1, 1 << 60] {
            let params = TOTPParams(period: period)
            XCTAssertEqual(TOTP.remaining(params: params, at: Date(timeIntervalSince1970: -1)), 1)
            XCTAssertEqual(TOTP.remaining(params: params, at: Date(timeIntervalSince1970: 0)), period)
        }
        XCTAssertEqual(TOTP.remaining(params: TOTPParams(period: 30), at: Date(timeIntervalSince1970: -1)), 1)
        XCTAssertEqual(TOTP.remaining(params: TOTPParams(period: 30), at: Date(timeIntervalSince1970: -30)), 30)
    }

    func testSlugWithoutRoom() {
        XCTAssertEqual(Slug.make("Acme VPN", maxLength: -1), "")
        XCTAssertEqual(Slug.make("Acme VPN", maxLength: 0), "")
        XCTAssertEqual(Slug.make("Acme VPN", maxLength: 5), "acme")
    }

    func testInlinedFilesTogetherCanBeLimited() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("passtunnel-inline-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        try Data("0123456789".utf8).write(to: dir.appendingPathComponent("ca.crt"))
        let config = "remote vpn.example.com\nca ca.crt\nextra-certs ca.crt"

        let whole = try OVPNInliner.inline(config, baseDir: dir)
        XCTAssertEqual(try OVPNInliner.inline(config, baseDir: dir, maxFileBytes: 20), whole)
        for run in [
            { _ = try OVPNInliner.inline(config, baseDir: dir, maxFileBytes: 19) },
            { _ = try OVPNInliner.prepare(config, baseDir: dir, maxFileBytes: 19) },
            { _ = try OVPNImportReport.make(config, baseDir: dir, maxFileBytes: 19) }
        ] {
            XCTAssertThrowsError(try run()) { XCTAssertEqual($0 as? PTError, .fileTooLarge("ca.crt")) }
        }
    }

    func testReferencesToFilesCanBeLimited() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("passtunnel-inline-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        try Data().write(to: dir.appendingPathComponent("ca.crt"))
        let config = "remote vpn.example.com\nca ca.crt\nca [inline]\nextra-certs ca.crt"

        XCTAssertNoThrow(try OVPNInliner.inline(config, baseDir: dir, maxFiles: 2))
        for run in [
            { _ = try OVPNInliner.inline(config, baseDir: dir, maxFiles: 1) },
            { _ = try OVPNInliner.prepare(config, baseDir: dir, maxFiles: 1) },
            { _ = try OVPNImportReport.make(config, baseDir: dir, maxFiles: 1) }
        ] {
            XCTAssertThrowsError(try run()) { XCTAssertEqual($0 as? PTError, .ovpnNotAllowed(["line 4: extra-certs (more than 1 files)"])) }
        }
    }

    /// Spellings that reach, or could reach, a server or a device on Windows.
    static let networkPaths = [
        #"\\server\share\x"#, "//server/share/x", #"/\server\share\x"#, #"\/server/share/x"#, "///server/share/x", "////server/share/x",
        #"\\server@SSL\share\x"#, #"\\server@SSL@8443\DavWWWRoot\x"#, #"\\server@80\share\x"#, #"\\192.0.2.1\share\x"#,
        #"\\2001-db8--1.ipv6-literal.net\share\x"#, #"\\server\pipe\x"#, "//./../server/share/x", "//../server/share/x",
        #"\\?\UNC\server\share\x"#, "//?/UNC/server/share/x", #"\\.\UNC\server\share\x"#, #"\??\UNC\server\share\x"#,
        "/??/UNC/server/share/x", "/./??/UNC/server/share/x", "x/../../??/UNC/server/share/x", "??/UNC/server/share/x",
        #"\\?\GLOBALROOT\Device\Mup\server\share\x"#, #"\\.\GLOBALROOT\Device\LanmanRedirector\server\share\x"#,
        #"\\?\C:\x"#, #"\\.\C:\x"#, #"\\.\PhysicalDrive0"#, "/C://server/share/x", "/C:/x", "/C:/../../server/share/x",
        "file://server/share/x", "file:////server/share/x", "http://server/x", "C:x", "C:", ":/x", "1:/x", "é:/x", "x:stream", "x/y:$DATA",
        "x/.. /x", "x/.../x", "x/ /x", "x.", "x ", "*.crt", "x\u{1}", "//\u{301}server/share/x", "\\\\\u{301}server\\share\\x"
    ]

    /// Spellings that only look as if they left the computer: the slashes are not at the start, so Windows takes them as one.
    static let localPaths = [
        "x": "C:/acme/vpn/x", "./x": "C:/acme/vpn/x", "../keys/x": "C:/acme/keys/x", #"..\keys\.\x"#: "C:/acme/keys/x",
        "../../../../server/share/x": "C:/server/share/x", "/server/share/x": "C:/server/share/x", #"\server\share\x"#: "C:/server/share/x",
        "/.//server/share/x": "C:/server/share/x", "/x/..//server/share/x": "C:/server/share/x", "x/..//server/share/x": "C:/acme/vpn/server/share/x",
        ".//server/share/x": "C:/acme/vpn/server/share/x", #".\\server\share\x"#: "C:/acme/vpn/server/share/x",
        "UNC/server/share/x": "C:/acme/vpn/UNC/server/share/x", "GLOBALROOT/Device/Mup/server/x": "C:/acme/vpn/GLOBALROOT/Device/Mup/server/x",
        "server@SSL/share/x": "C:/acme/vpn/server@SSL/share/x", "/\u{301}server/x": "C:/\u{301}server/x",
        "C:/keys/x": "C:/keys/x", #"d:\keys\..\x"#: "D:/x", "C://server/share/x": "C:/server/share/x", "C:/../../x": "C:/x",
        #"C:\\server\share\x"#: "C:/server/share/x"
    ]

    func testWindowsPathsOnServersAreRefused() throws {
        for base in ["C:/acme/vpn", #"\\files\team\acme"#] {
            let folder = try XCTUnwrap(WindowsPath(folder: base))
            for path in Self.networkPaths {
                XCTAssertNil(WindowsPath(path, in: folder)?.text, "\(path) in \(base)")
            }
        }
    }

    func testWindowsPathsStayOnTheirDrive() throws {
        let folder = try XCTUnwrap(WindowsPath(folder: #"c:\acme\.\vpn\"#))
        for (path, expected) in Self.localPaths {
            XCTAssertEqual(WindowsPath(path, in: folder)?.text, expected, path)
        }
        XCTAssertEqual(WindowsPath("../keys/x", in: folder).map { Array($0.steps(from: folder)) }, ["C:/acme/keys", "C:/acme/keys/x"])
        XCTAssertEqual(WindowsPath("D:/acme/x", in: folder).map { Array($0.steps(from: folder)) }, ["D:/acme", "D:/acme/x"])
        XCTAssertEqual(WindowsPath("..", in: folder).map { Array($0.steps(from: folder)) }, [])
        for (path, inside) in ["x": true, "a/../x": true, "..": false, ".": false, "../vpn2/x": false, "../vpn/x": true, "D:/acme/vpn/x": false] {
            XCTAssertEqual(WindowsPath(path, in: folder)?.isInside(folder), inside, path)
        }
    }

    func testWindowsPathsHaveALimit() throws {
        let folder = try XCTUnwrap(WindowsPath(folder: "C:/acme"))
        let room = WindowsPath.maxLength - "C:/acme/".count
        for unit in ["a", "é", "\u{1F511}"] {
            let longest = String(repeating: unit, count: room / unit.utf16.count)
            XCTAssertNotNil(WindowsPath(longest, in: folder))
            XCTAssertNil(WindowsPath(longest + "aa", in: folder))
            XCTAssertNil(WindowsPath(folder: "C:/acme/" + longest + "aa"))
        }
        XCTAssertEqual(WindowsPath(String(repeating: "a/../", count: 100_000) + "x", in: folder)?.text, "C:/acme/x")
    }

    #if canImport(Darwin)
    func testRouteTrimsWhatFoundationTrims() {
        for scalar in (0...0x10FFFF).lazy.compactMap({ Unicode.Scalar(UInt32($0)) }) {
            let isSpace = CharacterSet.whitespacesAndNewlines.contains(scalar)
            XCTAssertEqual(RouteEntry.trim("\(scalar)a\(scalar)a\(scalar)").unicodeScalars.count, isSpace ? 3 : 5, String(scalar.value, radix: 16))
        }
    }
    #endif

    /// The user may keep a config on a share. It can name the files of that share, and of no other.
    func testWindowsFolderOnAShare() throws {
        for base in ["//files/team/acme/vpn", #"\\files\team\acme\vpn\"#] {
            let folder = try XCTUnwrap(WindowsPath(folder: base))
            for (path, expected) in [
                "x": "//files/team/acme/vpn/x", "../keys/x": "//files/team/acme/keys/x", "/x": "//files/team/x",
                "../../../../../server/share/x": "//files/team/server/share/x", "C:/x": "C:/x"
            ] {
                XCTAssertEqual(WindowsPath(path, in: folder)?.text, expected, path)
            }
        }
        for base in ["", "acme", "/acme", "C:", "C:acme", "//files", "//?/C:/acme", #"\\?\UNC\files\team"#, "//./pipe/x", "//../files/team"] {
            XCTAssertNil(WindowsPath(folder: base)?.text, base)
        }
    }

    #if os(Windows)
    /// The same through the whole import, with a server that answers: the runner's own administrative share. That nothing
    /// is opened is proven by Tests/windows/core-interface.
    func testReferencedFilesOnWindows() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("passtunnel-share-\(UUID().uuidString)", isDirectory: true)
        let config = folder.appendingPathComponent("config", isDirectory: true)
        try FileManager.default.createDirectory(at: config, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        for file in [folder.appendingPathComponent("above.crt"), config.appendingPathComponent("ca.crt")] {
            try Data("certificate".utf8).write(to: file)
        }
        let drive = String(config.path.replacingOccurrences(of: "\\", with: "/").drop { $0 == "/" })
        let share = "//localhost/" + drive.replacingOccurrences(of: ":", with: "$")
        XCTAssertTrue(FileManager.default.fileExists(atPath: share + "/ca.crt"), "no administrative share")
        func inline(_ path: String, _ base: String, _ directive: String = "ca") throws -> String {
            let written = path.replacingOccurrences(of: "\\", with: "\\\\")
            return try OVPNInliner.inline("\(directive) \"\(written)\"", baseDir: URL(fileURLWithPath: base, isDirectory: true))
        }

        for base in [drive, share, share.replacingOccurrences(of: "/", with: "\\")] {
            for path in ["ca.crt", "../above.crt", #"..\config\ca.crt"#, "\(drive)/ca.crt"] {
                XCTAssertEqual(try inline(path, base), "<ca>\ncertificate\n</ca>", "\(path) in \(base)")
            }
            XCTAssertNoThrow(try inline("ca.crt", base, "http-proxy-user-pass"), base)
            XCTAssertThrowsError(try inline("../above.crt", base, "http-proxy-user-pass"), base)
            let tail = share.dropFirst(2)
            for path in ["//\(tail)/ca.crt", "/\\\(tail)/ca.crt", "//?/UNC/\(tail)/ca.crt", "/??/UNC/\(tail)/ca.crt", "//?/\(drive)/ca.crt"] {
                XCTAssertThrowsError(try inline(path, base), "\(path) in \(base)") { XCTAssertEqual($0 as? PTError, .ovpnReferencedFile(path)) }
            }
        }
    }
    #endif
}
