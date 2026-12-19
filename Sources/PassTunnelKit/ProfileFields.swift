import Foundation
import PassTunnelVPNConfig

/// Text access to the editable profile fields, keyed like the JSON file (`passtunnel set ID key=value`,
/// `passtunnel show ID`).
public enum ProfileFields {
    /// Settable keys in editor order. Aliases are accepted by `set` (see `canonicalKey`).
    public static let keys = [
        "name", "badge", "icon", "badge_style", "pinned", "group", "order",
        "username", "password_mode", "otp_mode", "digits", "period", "algorithm", "otp_delivery", "otp_template",
        "require_auth", "session_limit_min", "auto_reconnect", "connect_at_login", "health_host",
        "host", "port", "usergroup", "authgroup", "gateway", "skip_portal", "trusted_cert", "server_cert",
        "gateway_server_cert", "tls_only", "set_dns", "set_routes", "vpn_routes", "bypass_routes"
    ]

    /// Keys of one VPN type or a few; every other key applies to all types.
    static let typeKeys: [String: Set<VPNType>] = [
        "host": [.forti, .anyconnect, .globalprotect], "port": [.forti, .anyconnect, .globalprotect],
        "set_dns": [.forti, .anyconnect, .globalprotect], "set_routes": [.openvpn, .forti, .anyconnect, .globalprotect],
        "vpn_routes": [.openvpn], "bypass_routes": [.openvpn],
        "trusted_cert": [.forti], "usergroup": [.anyconnect], "authgroup": [.anyconnect],
        "server_cert": [.anyconnect, .globalprotect], "tls_only": [.anyconnect, .globalprotect],
        "gateway": [.globalprotect], "skip_portal": [.globalprotect], "gateway_server_cert": [.globalprotect]
    ]

    /// The only keys of a code-only profile (`VPNType.code`): its name and look, its credentials and the confirmation
    /// before using secrets. Everything about connecting is `.wrongProfileType` there.
    static let codeOnlyKeys: Set<String> = [
        "name", "badge", "icon", "badge_style", "pinned", "group", "order", "username", "password_mode", "otp_mode",
        "digits", "period", "algorithm", "require_auth"
    ]

    static let aliases = [
        "totp.digits": "digits", "totp_digits": "digits", "totp.period": "period", "totp_period": "period",
        "totp.algorithm": "algorithm", "totp_algorithm": "algorithm", "session_limit": "session_limit_min",
        "badge_letter": "badge", "user": "username", "template": "otp_template", "delivery": "otp_delivery",
        "dns": "set_dns", "routes": "set_routes", "health": "health_host", "cert": "trusted_cert",
        "auth": "require_auth", "user_group": "usergroup", "auth_group": "authgroup"
    ]

    /// Lowercased, dashes → underscores, aliases resolved; nil for unknown keys.
    public static func canonicalKey(_ key: String) -> String? {
        let k = key.lowercased().replacingOccurrences(of: "-", with: "_")
        let resolved = aliases[k] ?? k
        return keys.contains(resolved) ? resolved : nil
    }

    /// Keys that apply to a profile of `type`.
    public static func keys(for type: VPNType) -> [String] {
        keys.filter { applies($0, to: type) }
    }

    static func applies(_ key: String, to type: VPNType) -> Bool {
        if type.isCodeOnly { return codeOnlyKeys.contains(key) }
        return typeKeys[key]?.contains(type) ?? true
    }

    /// Sets one field from text. Throws `PTError.invalidField(key)` for unknown keys or bad values and
    /// `.wrongProfileType` for a key of another VPN type (`host` on an OpenVPN profile, `server_cert` on a
    /// FortiGate one, `gateway` on a Cisco AnyConnect one, `authgroup` on a Palo Alto GlobalProtect one). Range checks that need the whole profile happen in `ProfileStore.save`.
    public static func set(_ p: inout Profile, key rawKey: String, value raw: String) throws {
        guard let key = canonicalKey(rawKey) else { throw PTError.invalidField(rawKey) }
        if !applies(key, to: p.type) { throw PTError.wrongProfileType(p.id) }
        let value = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        func bad() -> PTError { .invalidField(key) }
        func int() throws -> Int { guard let v = Int(value) else { throw bad() }; return v }
        func bool() throws -> Bool { guard let v = parseBool(value) else { throw bad() }; return v }
        func choice<E: RawRepresentable>(_: E.Type) throws -> E where E.RawValue == String {
            guard let v = E(rawValue: value.lowercased()) else { throw bad() }
            return v
        }

        switch key {
        case "name":
            guard !value.isEmpty else { throw PTError.emptyName }
            p.name = value
        case "badge": p.badge = value
        case "icon": p.icon = value
        case "badge_style": p.badgeStyle = try choice(BadgeStyle.self)
        case "pinned": p.pinned = try bool()
        case "group":
            guard raw.isEmpty || ProfileGroups.clean(raw) != nil else { throw bad() }
            p.group = value
        case "order": p.order = try int()
        case "username":
            if p.type.usesOpenConnect { try Profile.checkUsername(value, type: p.type) }  // FortiGate's limit: in save
            p.username = value
        case "password_mode":
            let mode = try choice(PasswordMode.self)
            if p.type.isCodeOnly ? mode == .ask : (mode == .none && p.type != .openvpn) { throw bad() }
            p.passwordMode = mode
        case "otp_mode":
            let mode = try choice(OTPMode.self)
            if p.type.isCodeOnly && mode == .ask { throw bad() }
            p.otpMode = mode
        case "digits":
            let v = try int()
            guard (6...8).contains(v) else { throw bad() }
            p.totp.digits = v
        case "period":
            let v = try int()
            guard (1...600).contains(v) else { throw bad() }
            p.totp.period = v
        case "algorithm":
            guard let v = TOTPAlgorithm(rawValue: value.lowercased().replacingOccurrences(of: "-", with: "")) else { throw bad() }
            p.totp.algorithm = v
        case "otp_delivery": p.otpDelivery = try choice(OTPDelivery.self)
        case "otp_template":
            let preset = OTPTemplatePreset.allCases.first { "\($0)" == value.lowercased() }
            let template = preset?.rawValue ?? raw
            try OTPComposer.validate(template: template)
            if p.type.usesOpenConnect && !Profile.isValidAnyConnectTemplate(template) { throw bad() }
            p.otpTemplate = template
        case "require_auth":
            let requirement = try choice(AuthRequirement.self)
            // A code-only profile never connects: only off or always.
            if p.type.isCodeOnly && requirement == .connect { throw bad() }
            p.requireAuth = requirement
        case "session_limit_min":
            let v = try int()
            guard v >= 0 else { throw bad() }
            p.sessionLimitMin = v
        case "auto_reconnect": p.autoReconnect = try bool()
        case "connect_at_login": p.connectAtLogin = try bool()
        case "health_host":
            guard value.isEmpty || HealthCheck.parse(value) != nil else { throw bad() }
            p.healthHost = value
        case "host":
            guard value.isEmpty || Profile.isValidHost(value, type: p.type) else { throw bad() }
            p.host = value
        case "port":
            let v = try int()
            guard (1...65535).contains(v) else { throw bad() }
            p.port = v
        case "usergroup":
            guard value.isEmpty || OpenConnectAuthConfig.isValidUsergroup(value) else { throw bad() }
            p.usergroup = value
        case "authgroup":
            guard value.isEmpty || OpenConnectAuthConfig.isValidAuthgroup(value) else { throw bad() }
            p.authgroup = value
        case "gateway":
            guard value.isEmpty || OpenConnectAuthConfig.isValidGateway(value) else { throw bad() }
            p.gateway = value
        case "skip_portal": p.skipPortal = try bool()
        case "trusted_cert": p.trustedCert = value
        case "server_cert", "gateway_server_cert":
            var pin = ""
            if !value.isEmpty {
                guard let normalized = OpenConnectPin.normalize(value) else { throw bad() }
                pin = normalized
            }
            if key == "server_cert" { p.serverCert = pin } else { p.gatewayServerCert = pin }
        case "tls_only": p.tlsOnly = try bool()
        case "set_dns": p.setDNS = try bool()
        case "set_routes": p.setRoutes = try bool()
        case "vpn_routes", "bypass_routes":
            let outside = key == "bypass_routes"
            let lines = value.isEmpty ? [] : value.components(separatedBy: ",")
            do {
                let routes = try RouteEntry.parseList(lines, outside: outside).map(\.text)
                if outside { p.bypassRoutes = routes } else { p.vpnRoutes = routes }
            } catch is RouteEntry.ListError {
                throw PTError.invalidField(key)
            }
        default: throw bad()
        }
    }

    /// Current value of a canonical key as text (as `set` accepts it).
    public static func value(_ p: Profile, key: String) -> String {
        switch key {
        case "name": return p.name
        case "badge": return p.badge
        case "icon": return p.icon
        case "badge_style": return p.badgeStyle.rawValue
        case "pinned": return String(p.pinned)
        case "group": return p.group
        case "order": return String(p.order)
        case "username": return p.username
        case "password_mode": return p.passwordMode.rawValue
        case "otp_mode": return p.otpMode.rawValue
        case "digits": return String(p.totp.digits)
        case "period": return String(p.totp.period)
        case "algorithm": return p.totp.algorithm.rawValue
        case "otp_delivery": return p.otpDelivery.rawValue
        case "otp_template": return p.otpTemplate
        case "require_auth": return p.requireAuth.rawValue
        case "session_limit_min": return String(p.sessionLimitMin)
        case "auto_reconnect": return String(p.autoReconnect)
        case "connect_at_login": return String(p.connectAtLogin)
        case "health_host": return p.healthHost
        case "host": return p.host
        case "port": return String(p.port)
        case "usergroup": return p.usergroup
        case "authgroup": return p.authgroup
        case "gateway": return p.gateway
        case "skip_portal": return String(p.skipPortal)
        case "trusted_cert": return p.trustedCert
        case "server_cert": return p.serverCert
        case "gateway_server_cert": return p.gatewayServerCert
        case "tls_only": return String(p.tlsOnly)
        case "set_dns": return String(p.setDNS)
        case "set_routes": return String(p.setRoutes)
        case "vpn_routes": return p.vpnRoutes.joined(separator: ",")
        case "bypass_routes": return p.bypassRoutes.joined(separator: ",")
        default: return ""
        }
    }

    public static func parseBool(_ s: String) -> Bool? {
        switch s.lowercased() {
        case "true", "yes", "on", "1", "y": return true
        case "false", "no", "off", "0", "n": return false
        default: return nil
        }
    }
}
