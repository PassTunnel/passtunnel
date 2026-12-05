import Foundation
import PassTunnelKit
import XCTest

@testable import PassTunnelCore

/// The name suggested for a profile from its configuration file's name (`ProfileNameSuggestion`).
final class ProfileNameSuggestionTests: XCTestCase {
    private func suggest(_ fileName: String) -> String { ProfileNameSuggestion.name(fromFileName: fileName) }

    func testServerGeneratedPartsGo() {
        XCTAssertEqual(suggest("sslvpn-alice@example.com-client-config"), "alice")
        XCTAssertEqual(suggest("SSLVPN-Bob@Example.org-Client-Config"), "Bob")
        XCTAssertEqual(suggest("sslvpn_bob@vpn.example.com_client_config"), "bob")
        XCTAssertEqual(suggest("office-config"), "office")
        XCTAssertEqual(suggest("office-client"), "office")
        XCTAssertEqual(suggest("office.client.config"), "office")
        XCTAssertEqual(suggest("alice@example.com"), "alice")
        XCTAssertEqual(suggest("lab-client@example.com"), "lab")
    }

    func testUnderscoresBecomeSpaces() {
        XCTAssertEqual(suggest("home_vpn"), "home vpn")
        XCTAssertEqual(suggest("home__lab_config"), "home lab")
    }

    func testOrdinaryNamesStay() {
        XCTAssertEqual(suggest("Office"), "Office")
        XCTAssertEqual(suggest("vpn-eu-1"), "vpn-eu-1")
        XCTAssertEqual(suggest("client"), "client", "only an ending after a separator goes")
        XCTAssertEqual(suggest("sslvpn"), "sslvpn")
        XCTAssertEqual(suggest("ops@team"), "ops@team", "an @ without a dotted domain stays")
        XCTAssertEqual(suggest("alice@example.com-office"), "alice@example.com-office", "only a domain at the end goes")
        XCTAssertEqual(suggest("  Travel  "), "Travel")
    }

    func testFallsBackToTheFileNameWhenNothingIsLeft() {
        XCTAssertEqual(suggest("sslvpn-client-config"), "client", "the prefix goes, then -config; client stays")
        XCTAssertEqual(suggest("sslvpn-@example.com-config"), "sslvpn-@example.com-config")
        XCTAssertEqual(suggest("-config"), "-config")
        XCTAssertEqual(suggest("client-config"), "client-config")
        XCTAssertEqual(suggest(""), "")
    }

    func testFromAURL() throws {
        let url = URL(fileURLWithPath: "/tmp/sslvpn-alice@example.com-client-config.ovpn")
        XCTAssertEqual(ProfileNameSuggestion.name(for: url), "alice")
        let report = try OVPNImportReport.make("client\nremote vpn.example.com 1194\n", baseDir: nil)
        XCTAssertEqual(ImportDraft(source: url, report: report).suggestedName, "alice")
    }
}
