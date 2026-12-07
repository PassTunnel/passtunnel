import PassTunnelVPNConfig
import XCTest

final class RouteEntryTests: XCTestCase {
    func testNumericAndHostArguments() throws {
        let network = try XCTUnwrap(RouteEntry.parse(" 10.2.3.4/8 "))
        XCTAssertEqual(network.text, "10.0.0.0/8")
        XCTAssertEqual(network.openVPNArguments(outside: false), ["--route", "10.0.0.0", "255.0.0.0"])
        XCTAssertEqual(network.openVPNArguments(outside: true), ["--route", "10.0.0.0", "255.0.0.0", "net_gateway"])

        let host = try XCTUnwrap(RouteEntry.parse("203.0.113.10"))
        XCTAssertEqual(host.openVPNArguments(outside: false), ["--route", "203.0.113.10", "255.255.255.255"])
        XCTAssertEqual(host, RouteEntry.parse("203.0.113.10/32"))

        let ipv6 = try XCTUnwrap(RouteEntry.parse("2001:0DB8:1234::1/32"))
        XCTAssertEqual(ipv6.text, "2001:db8::/32")
        XCTAssertEqual(ipv6.openVPNArguments(outside: false), ["--route-ipv6", "2001:db8::/32"])
        XCTAssertEqual(RouteEntry.parse("2001:DB8::1")?.openVPNArguments(outside: false), ["--route-ipv6", "2001:db8::1/128"])

        let name = try XCTUnwrap(RouteEntry.parse("INTRANET.Example.COM"))
        XCTAssertEqual(name.text, "intranet.example.com")
        XCTAssertEqual(name.openVPNArguments(outside: false), ["--route", "intranet.example.com"])
        XCTAssertEqual(name.openVPNArguments(outside: true), ["--route", "intranet.example.com", "255.255.255.255", "net_gateway"])
    }

    func testRefusesMalformedEntries() {
        let invalid = [
            "", "10.0.0.0/0", "10.0.0.0/33", "10.0.0.0/+8", "10.0.0.0/8/8", "010.0.0.0", "10.0.256.0", "10.0",
            "2001:db8::/0", "2001:db8::/129", "2001:db8::1%en0", "2001:::db8", "2001:db8::1\0",
            "vpn", "vpn.example.com.", "vpn..example.com", "_vpn.example.com", "-vpn.example.com", "vpn-.example.com",
            "vpn.example.com/32", "vpn.example.com:443", "vpn.example.com;route", "vpn.example.com route",
            "vpn.example.com'route", "vpn.example.com\"route", "vpn.example.com\\route", "vpn.example.com$route"
        ]
        for entry in invalid { XCTAssertNil(RouteEntry.parse(entry), entry) }
        let label = String(repeating: "a", count: 63)
        XCTAssertNil(RouteEntry.parse("a" + label + ".example.com"))
        XCTAssertNotNil(RouteEntry.parse([label, label, label, String(label.prefix(61))].joined(separator: ".")))
        XCTAssertNil(RouteEntry.parse(Array(repeating: label, count: 4).joined(separator: ".")))
    }

    func testListsNormalizeInOrderAndKeepLineNumbers() throws {
        let entries = try RouteEntry.parseList(
            ["  ", "10.0.0.5/8", "VPN.Example.COM", "10.0.0.0/8", "203.0.113.10", "vpn.example.com"],
            outside: true, ignoreBlankLines: true)
        XCTAssertEqual(entries.map(\.text), ["10.0.0.0/8", "vpn.example.com", "203.0.113.10"])
        XCTAssertThrowsError(try RouteEntry.parseList(["203.0.113.10", "", "bad"], outside: true, ignoreBlankLines: true)) {
            XCTAssertEqual($0 as? RouteEntry.ListError, .invalid(line: 3))
        }
        XCTAssertThrowsError(try RouteEntry.parseList(["2001:db8::1"], outside: true)) {
            XCTAssertEqual($0 as? RouteEntry.ListError, .outsideIPv6(line: 1))
        }
        XCTAssertThrowsError(try RouteEntry.parseList([""], outside: true)) {
            XCTAssertEqual($0 as? RouteEntry.ListError, .invalid(line: 1))
        }
        let limit = Array(repeating: "10.0.0.0/8", count: RouteEntry.maxEntries)
        XCTAssertEqual(try RouteEntry.parseList(limit, outside: false).count, 1)
        XCTAssertThrowsError(try RouteEntry.parseList(limit + ["10.0.0.0/8"], outside: false)) {
            XCTAssertEqual($0 as? RouteEntry.ListError, .tooMany(line: RouteEntry.maxEntries + 1))
        }
    }
}
