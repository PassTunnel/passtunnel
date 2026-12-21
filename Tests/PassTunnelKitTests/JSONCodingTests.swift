import Foundation
import PassTunnelKit
import XCTest

final class JSONCodingTests: XCTestCase {
    func testWritePermissions() throws {
        let files = FileManager.default
        let dir = files.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? files.removeItem(at: dir) }
        let url = dir.appendingPathComponent("test.json")

        #if os(Windows)
        XCTAssertThrowsError(try FileIO.makeDirectory(dir))
        for mode: PassTunnelFileMode in [0, 0o400, 0o600, 0o700] {
            XCTAssertThrowsError(try JSONCoding.write(1, to: url, mode: mode))
        }
        XCTAssertFalse(files.fileExists(atPath: dir.path))
        #else
        try JSONCoding.write(1, to: url, mode: 0o600)
        let attrs = try files.attributesOfItem(atPath: url.path)
        XCTAssertEqual(attrs[.posixPermissions] as? Int, 0o600)
        #endif

        try JSONCoding.write(2, to: url)
        #if os(Windows)
        XCTAssertThrowsError(try JSONCoding.write(3, to: url, mode: 0o600))
        #endif
        XCTAssertEqual(try JSONCoding.read(Int.self, from: url), 2)
    }
}
