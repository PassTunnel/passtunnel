import Foundation
import PassTunnelKit
import PassTunnelShared
import PassTunnelVPNConfig

/// A host route to a VPN server that an earlier session left behind through a router of a network the Mac is no
/// longer on (`ServerRoute`, #325): every connection to that server fails on the Mac itself ("Can't assign requested
/// address") until it is gone. `ConnectionManager` has the helper remove one to the profile's server before each try
/// (`repairServerRoutes`); `diagnose` reports every one there is, and a failure the one the helper could not remove.
public struct ServerRouteLeftBehind: Codable, Equatable, Sendable {
    /// The server's address ("203.0.113.10").
    public var address: String
    /// The router it goes through, on a network the Mac is not on ("192.168.1.1").
    public var gateway: String
    /// The interface it names ("en0").
    public var interface: String
    /// `diagnose`: the profiles whose server has that address now (by the address, or what the name resolves to); empty
    /// when it is none of theirs.
    public var profiles: [String]?
    /// A failure: why the helper did not remove it before the try, in its words; nil when it was not asked.
    public var notRemoved: String?

    public init(address: String, gateway: String, interface: String, profiles: [String]? = nil, notRemoved: String? = nil) {
        self.address = address
        self.gateway = gateway
        self.interface = interface
        self.profiles = profiles
        self.notRemoved = notRemoved
    }

    public init(_ route: ServerRoute, profiles: [String]? = nil, notRemoved: String? = nil) {
        self.init(address: route.address, gateway: route.gateway, interface: route.interface, profiles: profiles, notRemoved: notRemoved)
    }

    public var route: ServerRoute { ServerRoute(address: address, gateway: gateway, interface: interface) }

    /// This computer's routes of that kind now (`ServerRoutes.leftBehind`, from the routing table, the interfaces and,
    /// on Linux, the links' kinds, all read only: `MacOpenConnectSystem` on the Mac, `LinuxNetwork` on Linux); nil when
    /// the routing table cannot be read, empty when there is none.
    public static func current() -> [ServerRoute]? {
        #if os(macOS)
        return ServerRoutes.leftBehind(on: MacOpenConnectSystem())
        #elseif os(Linux)
        guard let routes = LinuxNetwork.kernelRoutes() else { return nil }
        let addresses = LinuxNetwork.interfaceAddresses()
        return ServerRoutes.leftBehind(
            routes: routes, attached: LinuxNetwork.attached(addresses),
            tunnels: LinuxNetwork.tunnels(addresses: addresses, links: LinuxNetwork.links()))
        #else
        return nil
        #endif
    }

    /// "A route to the server (203.0.113.10) that an earlier VPN session left behind is still in the routing table. It
    /// goes through 192.168.1.1, a router of a network this Mac is no longer on, so nothing can reach the server from
    /// here." Then what happens to it.
    /// On Linux "this computer" in place of "this Mac".
    public var sentence: String {
        let why = notRemoved.map { $0.isEmpty ? "" : " (\($0))" }
        #if os(Linux)
        let what = String(
            localized:
                "A route to the server (\(address)) that an earlier VPN session left behind is still in the routing table. It goes through \(gateway), a router of a network this computer is no longer on, so nothing can reach the server from here."
        )
        if let why { return what + " " + String(localized: "PassTunnel could not remove it\(why). Restarting the computer removes it.") }
        return what + " " + String(localized: "PassTunnel removes it before it connects; restarting the computer removes it too.")
        #else
        let what = String(
            localized:
                "A route to the server (\(address)) that an earlier VPN session left behind is still in the routing table. It goes through \(gateway), a router of a network this Mac is no longer on, so nothing can reach the server from here."
        )
        if let why { return what + " " + String(localized: "PassTunnel could not remove it\(why). Restarting the Mac removes it.") }
        return what + " " + String(localized: "PassTunnel removes it before it connects; restarting the Mac removes it too.")
        #endif
    }
}

/// The servers of a profile as `ConnectionManager` and `diagnose` look for routes to them: the hosts the helper reads
/// from the profile's files too (`HelperCore.serverHosts`): every `remote` of an OpenVPN profile's config, the `host`
/// of the others (FortiGate, Cisco AnyConnect, Palo Alto GlobalProtect's portal).
enum ServerHosts {
    static func of(_ p: Profile, store: ProfileStore) -> [String] {
        var hosts: [String] = []
        func add(_ raw: String) {
            var host = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
            if !host.isEmpty, !hosts.contains(host) { hosts.append(host) }
        }
        if p.type == .openvpn, let data = try? FileIO.read(store.ovpnURL(p.id), maxSize: ProfileStore.maxOVPNSize) {
            OVPNSanitizer.remoteHosts(of: String(decoding: data, as: UTF8.self)).forEach(add)
        }
        if p.type != .code { add(p.host) }
        return hosts
    }

    /// The routes of `routes` to an address of `hosts`: the address itself, or a name `resolve` finds it for (only
    /// looked up when there are routes, at most `HelperCore.maxServerHosts` names).
    static func matching(
        _ routes: [ServerRoute], hosts: [String], resolve: (String) async -> [IPAddress]
    ) async -> [ServerRoute] {
        guard !routes.isEmpty, !hosts.isEmpty else { return [] }
        var addresses = Set(hosts.compactMap(IPAddress.init))
        for name in hosts.filter({ IPAddress($0) == nil }).compactMap(DomainName.normalize).prefix(HelperCore.maxServerHosts) {
            addresses.formUnion(await resolve(name))
        }
        return routes.filter { IPAddress($0.address).map(addresses.contains) ?? false }
    }
}
