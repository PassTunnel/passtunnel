#if os(Windows)
import FoundationEssentials
#else
import Foundation
#endif

/// An OpenVPN profile route, parsed without DNS. Only these normalized values reach OpenVPN's argument list.
public struct RouteEntry: Hashable, Sendable {
    public static let maxEntries = 100

    public enum ListError: Error, Equatable {
        case invalid(line: Int)
        case notRoutable(line: Int)
        case outsideIPv6(line: Int)
        case tooMany(line: Int)

        public func message(outside: Bool) -> String {
            let list =
                outside
                ? NSLocalizedString("Outside the VPN", comment: "OpenVPN bypass routes")
                : NSLocalizedString("Through the VPN", comment: "OpenVPN tunnel routes")
            switch self {
            case .invalid(let line):
                return String(format: NSLocalizedString("%@, line %lld: not an address, network or host name", comment: ""), list, line)
            case .notRoutable(let line):
                return String(format: NSLocalizedString("%@, line %lld: not a routable address", comment: ""), list, line)
            case .outsideIPv6(let line):
                return String(format: NSLocalizedString("%@, line %lld: IPv6 bypass routes are not supported", comment: ""), list, line)
            case .tooMany(let line):
                return String(format: NSLocalizedString("%@, line %lld: use at most %lld entries", comment: ""), list, line, RouteEntry.maxEntries)
            }
        }
    }

    public let network: IPNetwork?
    private let host: String

    public static func parse(_ text: String) -> RouteEntry? {
        try? parse(text, line: 1)
    }

    /// `trimmingCharacters(in: .whitespacesAndNewlines)`, which FoundationEssentials does not have.
    static func trim(_ text: String) -> String {
        func isSpace(_ scalar: Unicode.Scalar) -> Bool { scalar.properties.isWhitespace || scalar == "\u{200B}" }
        var scalars = text.unicodeScalars[...]
        while let first = scalars.first, isSpace(first) { scalars.removeFirst() }
        while let last = scalars.last, isSpace(last) { scalars.removeLast() }
        return String(scalars)
    }

    private static func parse(_ text: String, line: Int) throws -> RouteEntry {
        let text = trim(text)
        guard text.utf8.count <= 253 else { throw ListError.invalid(line: line) }
        if let network = IPNetwork.parse(text, allowHostBits: true) {
            guard network.prefixLength > 0 else { throw ListError.invalid(line: line) }
            guard !network.address.isSpecial, !network.address.isIPv4Embedded else { throw ListError.notRoutable(line: line) }
            return RouteEntry(network: network, host: "")
        }
        // The DNS helper also accepts underscores, a final dot and single-label names. Route names are stricter.
        guard text.contains("."), !text.hasSuffix("."), !text.contains("_"),
            !text.utf8.allSatisfy({ IPAddress.isDigit($0) || $0 == 0x2E }),
            let name = DomainName.normalize(text)
        else { throw ListError.invalid(line: line) }
        return RouteEntry(network: nil, host: name)
    }

    /// Validate each submitted entry before dropping repeats, in the order entered. The editor omits blank
    /// lines but keeps their positions for errors. A blank entry in a start request is an invalid argument.
    public static func parseList(_ lines: [String], outside: Bool, ignoreBlankLines: Bool = false) throws -> [RouteEntry] {
        var count = 0
        var seen = Set<RouteEntry>()
        var routes: [RouteEntry] = []
        for (index, text) in lines.enumerated() {
            if ignoreBlankLines && trim(text).isEmpty { continue }
            let line = index + 1
            count += 1
            guard count <= maxEntries else { throw ListError.tooMany(line: line) }
            let entry = try parse(text, line: line)
            if outside && entry.network?.family == .ipv6 { throw ListError.outsideIPv6(line: line) }
            if seen.insert(entry).inserted { routes.append(entry) }
        }
        return routes
    }

    /// Storage form. A bare address and an explicit host prefix describe the same route.
    public var text: String {
        guard let network else { return host }
        return network.prefixLength == network.family.bits ? network.address.description : network.description
    }

    /// The outside list has already been checked by `parseList`. OpenVPN 2.7's IPv6 route gateway parser
    /// accepts a numeric address only, so there is no outside argument for an IPv6 network.
    public func openVPNArguments(outside: Bool) -> [String] {
        if let network {
            if network.family == .ipv6 { return outside ? [] : ["--route-ipv6", network.description] }
            let mask = IPAddress.mask(family: .ipv4, length: network.prefixLength)
            return ["--route", network.address.description, mask.description] + (outside ? ["net_gateway"] : [])
        }
        return ["--route", host] + (outside ? ["255.255.255.255", "net_gateway"] : [])
    }
}

#if os(Windows)
// FoundationEssentials has neither. There are no translations on Windows yet.
private func NSLocalizedString(_ key: String, comment: String) -> String { key }

extension String {
    /// `format` with each `%@` and `%lld` in turn replaced by an argument.
    fileprivate init(format: String, _ arguments: Any...) {
        let parts = format.components(separatedBy: "%lld").joined(separator: "%@").components(separatedBy: "%@")
        self = zip(parts, arguments.map { "\($0)" } + [""]).map { $0 + $1 }.joined()
    }
}
#endif
