import Foundation
import PassTunnelKit
import XCTest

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

    #if os(Windows)
    /// The file exists and can be read through the runner's own administrative share, so only the check refuses it.
    func testNetworkPathsAreNotOpened() throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("passtunnel-share-\(UUID().uuidString).crt")
        try Data("certificate".utf8).write(to: file)
        defer { try? FileManager.default.removeItem(at: file) }
        let local = String(file.path.replacingOccurrences(of: "\\", with: "/").drop { $0 == "/" })
        let share = "//localhost/" + local.replacingOccurrences(of: ":", with: "$")
        try XCTSkipUnless(FileManager.default.fileExists(atPath: share), "no administrative share")
        for path in [share, share.replacingOccurrences(of: "/", with: "\\"), "/\\" + String(share.dropFirst(2))] {
            let written = path.replacingOccurrences(of: "\\", with: "\\\\")
            XCTAssertThrowsError(try OVPNInliner.inline("ca \"\(written)\"", baseDir: file.deletingLastPathComponent())) {
                XCTAssertEqual($0 as? PTError, .ovpnReferencedFile(path))
            }
        }
    }
    #endif
}
