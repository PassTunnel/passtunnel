import Foundation
import PassTunnelCBoundary
import PassTunnelKit
import PassTunnelVPNConfig

/// The operations of `passtunnel_call`, named after a file and group of fixtures/, with the inputs and outputs of
/// fixtures/README.md. Where they differ, docs/WINDOWS_C_INTERFACE.md says so.
enum Operations {
    typealias Reply = [String: Output]

    static let all: [String: (Data) throws -> Reply] = [
        "totp/code": operation { (r: CodeRequest) in
            let params = TOTPParams(digits: r.digits, period: r.period, algorithm: r.algorithm)
            return ["code": .string(TOTP.code(secret: r.secretHex.data, params: params, at: Date(timeIntervalSince1970: r.time)))]
        },
        "totp/remaining": operation { (r: RemainingRequest) in
            ["remaining": .integer(TOTP.remaining(params: TOTPParams(period: r.period), at: Date(timeIntervalSince1970: r.time)))]
        },
        "totp/decode_secret": operation { (r: DecodeSecretRequest) in ["hex": .string(hex(try TOTP.decodeSecret(r.input)))] },
        "totp/base32_encode": operation { (r: Base32Request) in ["base32": .string(TOTP.base32Encode(r.hex.data))] },
        "otpauth/parse": operation { (r: OTPAuthRequest) in
            let uri = try OTPAuthURI(r.uri)
            return [
                "label": .string(uri.label), "account": .string(uri.account), "issuer": .string(uri.issuer),
                "secret_hex": .string(hex(uri.secret)), "digits": .integer(uri.params.digits),
                "period": .integer(uri.params.period), "algorithm": .string(uri.params.algorithm.rawValue)
            ]
        },
        "codes/presets": operation { (r: PresetRequest) in
            guard let preset = OTPTemplatePreset.allCases.first(where: { "\($0)" == r.preset }) else { throw CBoundary.Status.invalidRequest }
            return ["template": .string(preset.rawValue)]
        },
        "codes/validate_template": operation { (r: TemplateRequest) in
            try OTPComposer.validate(template: r.template)
            return ["valid": .bool(true)]
        },
        "codes/compose": operation(compose),
        "ovpn-sanitizer/tokens": operation { (r: TokensRequest) in
            ["tokens": OVPNSanitizer.tokens(of: r.line).map { .list($0.map { .string($0) }) } ?? .null]
        },
        "ovpn-analyzer/analyze": operation(analyze),
        "ovpn-inliner/inline": operation { (r: ConfigRequest) in
            guard let baseDir = try r.baseURL() else { throw CBoundary.Status.invalidRequest }
            return ["output": .string(try OVPNInliner.inline(r.config.text, baseDir: baseDir, maxFileBytes: maxFileBytes, maxFiles: maxFiles))]
        },
        "ovpn-inliner/prepare": operation { (r: ConfigRequest) in
            ["output": .string(try OVPNInliner.prepare(r.config.text, baseDir: r.baseURL(), maxFileBytes: maxFileBytes, maxFiles: maxFiles))]
        },
        "ovpn-inliner/strip_credentials": operation(stripCredentials),
        "ovpn-import/review": operation(review),
        "route-entries/parse_list": operation { (r: RoutesRequest) in
            ["entries": .list(try RouteEntry.parseList(r.lines, outside: r.outside).map { .string($0.text) })]
        },
        "tunnel-overlaps/find": operation(findOverlap),
        "share-files/decode": operation(decodeShareFile),
        "share-files/encode": operation { (r: ShareRequest) in
            let share = ShareFile(profile: r.profile, files: r.files.mapValues { Data($0.utf8) })
            return ["file": .string(String(decoding: try share.data(), as: UTF8.self))]
        },
        "slugs/make": operation { (r: SlugRequest) in
            // The transliteration in it takes time in proportion to the square of the length.
            guard r.profileName.utf8.count <= 16 << 10 else { throw CBoundary.Status.tooLarge }
            return ["id": .string(Slug.make(r.profileName, maxLength: r.maxLength ?? Slug.maxIDLength))]
        },
        "slugs/suffixed": operation { (r: SuffixRequest) in ["id": .string(Slug.suffixed(r.base, r.n))] },
        "slugs/is_valid": operation { (r: IDRequest) in ["valid": .bool(Slug.isValid(r.id))] },
        "profile-merge/merge": operation { (r: MergeRequest) in
            [
                "merged": .profile(try ProfileMerge.merge(original: r.original, edited: r.edited, current: r.current)),
                "changed_fields": .list(try ProfileMerge.changedFields(from: r.original, to: r.edited).map { .string($0) })
            ]
        },
        "profile-json/save": operation { (r: SaveRequest) in
            var profile = r.stored
            if let type = r.type { profile.type = type }
            for change in r.set ?? [] { try ProfileFields.set(&profile, key: change.key, value: change.value) }
            return ["saved": .profile(profile)]
        },
        "profile-json/check": operation { (r: CheckRequest) in
            // What the Mac's `ProfileStore` checks before it saves.
            try Profile.checkUsername(r.profile.username, type: r.profile.type)
            try r.profile.checkHosts()
            try r.profile.checkAnyConnectFields()
            return ["valid": .bool(true)]
        },
        "anyconnect-servers/parse": operation { (r: ServerRequest) in
            guard let server = AnyConnectServer.parse(r.url) else { return ["server": .null] }
            return [
                "server": .object(["host": .string(server.host), "port": .integer(server.port), "usergroup": .string(server.usergroup)])
            ]
        },
        "anyconnect-servers/problem": operation { (r: ServerRequest) in ["problem": .optional(AnyConnectServer.problem(of: r.url)?.rawValue)] },
        "anyconnect-servers/text": operation { (r: ServerTextRequest) in
            ["text": .string(AnyConnectServer.text(host: r.host, port: r.port, usergroup: r.usergroup))]
        },
        "profile-fields/set": operation { (r: FieldRequest) in
            var profile = Profile(id: "acme", name: "Acme", type: r.type)
            try ProfileFields.set(&profile, key: r.key, value: r.value)
            let key = ProfileFields.canonicalKey(r.key) ?? r.key
            return ["canonical_key": .string(key), "stored": .string(ProfileFields.value(profile, key: key))]
        }
    ]

    /// Decodes the request, so that `run` only sees one with every field present and of its type.
    static func operation<Request: Decodable>(_ run: @escaping (Request) throws -> Reply) -> (Data) throws -> Reply {
        { data in
            guard !isNestedTooDeeply(data) else { throw CBoundary.Status.invalidRequest }
            let request: Request
            do {
                request = try JSONCoding.decoder().decode(Request.self, from: data)
            } catch is DecodingError {
                throw CBoundary.Status.invalidRequest
            }
            return try run(request)
        }
    }

    /// Whether `json` goes deeper than any real request or profile. Decoding is recursive: at the JSON decoder's own
    /// limit of 512 levels, a profile's unknown keys overflow a stack of 512 KB, which ends the process.
    static func isNestedTooDeeply(_ json: Data) -> Bool {
        var depth = 0
        var inString = false
        var escaped = false
        for byte in json {
            if escaped {
                escaped = false
            } else if inString {
                if byte == UInt8(ascii: "\\") { escaped = true } else if byte == UInt8(ascii: "\"") { inString = false }
            } else {
                switch byte {
                case UInt8(ascii: "\""): inString = true
                case UInt8(ascii: "["), UInt8(ascii: "{"): depth += 1
                case UInt8(ascii: "]"), UInt8(ascii: "}"): depth -= 1
                default: break
                }
                if depth > 64 { return true }
            }
        }
        return false
    }

    // MARK: requests

    struct CodeRequest: Decodable { let secretHex: Hex, digits: Int, period: Int, algorithm: TOTPAlgorithm, time: Double }
    struct RemainingRequest: Decodable { let period: Int, time: Double }
    struct DecodeSecretRequest: Decodable { let input: String }
    struct Base32Request: Decodable { let hex: Hex }
    struct OTPAuthRequest: Decodable { let uri: String }
    struct PresetRequest: Decodable { let preset: String }
    struct TemplateRequest: Decodable { let template: String }
    struct ComposeRequest: Decodable { let password: String, otp: String?, delivery: OTPDelivery, template: String, type: VPNType }
    struct TokensRequest: Decodable { let line: String }
    struct ConfigRequest: Decodable {
        let config: Config
        let baseDir: String?
        func baseURL() throws -> URL? {
            guard let baseDir else { return nil }
            #if os(Windows)
            guard let folder = WindowsPath(folder: baseDir) else { throw PTError.ovpnReferencedFile(baseDir) }
            return URL(fileURLWithPath: folder.text, isDirectory: true)
            #else
            return URL(fileURLWithPath: baseDir, isDirectory: true)
            #endif
        }
    }
    struct StripRequest: Decodable { let config: Config, blocks: [String]? }
    struct RoutesRequest: Decodable { let lines: [String], outside: Bool }
    struct OverlapRequest: Decodable { let config: Config, last: TunnelNetwork?, other: TunnelNetwork, otherConfig: Config? }
    struct ShareTextRequest: Decodable { let file: String }
    struct ShareRequest: Decodable { let profile: Profile, files: [String: String] }
    struct SlugRequest: Decodable { let profileName: String, maxLength: Int? }
    struct SuffixRequest: Decodable { let base: String, n: Int }
    struct IDRequest: Decodable { let id: String }
    struct MergeRequest: Decodable { let original: Profile, edited: Profile, current: Profile }
    struct SaveRequest: Decodable {
        struct Change: Decodable { let key: String, value: String }
        let stored: Profile, type: VPNType?, set: [Change]?
    }
    struct CheckRequest: Decodable { let profile: Profile }
    struct ServerRequest: Decodable { let url: String }
    struct ServerTextRequest: Decodable { let host: String, port: Int, usergroup: String }
    struct FieldRequest: Decodable { let type: VPNType, key: String, value: String }

    /// An OpenVPN config that is not too large to be run (`HelperCore.maxConfigBytes`).
    struct Config: Decodable {
        let text: String
        init(from decoder: Decoder) throws {
            text = try decoder.singleValueContainer().decode(String.self)
            guard text.utf8.count <= 1 << 20 else { throw CBoundary.Status.tooLarge }
        }
    }

    struct Hex: Decodable {
        let data: Data
        init(from decoder: Decoder) throws {
            let text = try decoder.singleValueContainer().decode(String.self)
            guard let data = text.isEmpty ? Data() : TOTP.hex(text) else { throw CBoundary.Status.invalidRequest }
            self.data = data
        }
    }

    static func hex(_ data: Data) -> String { data.map { String(format: "%02x", $0) }.joined() }

    // MARK: longer operations

    /// All files a config refers to, together.
    static let maxFileBytes = 8 << 20
    /// How often a config may refer to a file. Real ones do so a handful of times; every time takes a while, even for an empty file.
    static let maxFiles = 256
    /// The longest secret a template may expand to.
    static let maxSecretBytes = 8 << 20

    static func compose(_ r: ComposeRequest) throws -> Reply {
        // A template can name both values over and over; "{otp}" is its shortest placeholder.
        let longest = max(r.password.utf8.count, r.otp?.utf8.count ?? 0)
        guard r.template.utf8.count / 5 * longest <= maxSecretBytes else { throw CBoundary.Status.tooLarge }
        let sent = OTPComposer.compose(password: r.password, otp: r.otp, delivery: r.delivery, template: r.template, type: r.type)
        return ["secret": .string(sent.secret), "separate_otp": .optional(sent.separateOTP)]
    }

    static func analyze(_ r: ConfigRequest) -> Reply {
        let a = OVPNAnalyzer.analyze(r.config.text)
        return [
            "password_mode": .string(a.passwordMode.rawValue), "otp_mode": .string(a.otpMode.rawValue),
            "otp_delivery": .string(a.otpDelivery.rawValue), "remote": .string(a.remote),
            "remotes": .list(a.remotes.map { .string($0) }),
            "server_description": .string(OVPNAnalyzer.serverDescription(a.remotes)),
            "redirects_gateway": OVPNAnalyzer.redirectsGateway(r.config.text).map { .bool($0) } ?? .null
        ]
    }

    static func stripCredentials(_ r: StripRequest) throws -> Reply {
        let blocks = try r.blocks?.map {
            guard let block = OVPNInliner.CredentialBlock(rawValue: $0) else { throw CBoundary.Status.invalidRequest }
            return block
        }
        let stripped = OVPNInliner.strippingCredentials(r.config.text, blocks: Set(blocks ?? OVPNInliner.CredentialBlock.allCases))
        return [
            "output": .string(stripped.text), "username": .optional(stripped.username), "password": .optional(stripped.password),
            "removed": .list(stripped.removed.map(\.rawValue).sorted().map { .string($0) })
        ]
    }

    static func review(_ r: ConfigRequest) throws -> Reply {
        let report = try OVPNImportReport.make(r.config.text, baseDir: r.baseURL(), maxFileBytes: maxFileBytes, maxFiles: maxFiles)
        func line(_ number: Int, _ directive: String, _ text: String, _ reason: String) -> Output {
            .object(["line": .integer(number), "directive": .string(directive), "text": .string(text), "reason": .string(reason)])
        }
        // Read from the file as the user wrote it, so that the lines have their numbers. What it refers to is certificates and keys.
        let windows = OVPNWindowsOptions(r.config.text)
        let texts = OVPNInliner.lines(r.config.text)
        func text(_ number: Int) -> String { OVPNSkipRules.displayText(texts[number - 1], firstLine: number == 1) }
        return [
            "windows": .object([
                "left_out": .list(
                    windows.leftOut.map {
                        .object(["line": .integer($0.line), "directive": .string($0.name), "text": .string(text($0.line))])
                    }),
                "refused": .list(windows.refused.map { line($0.line, $0.directive, text($0.line), $0.reason) }),
                "outside": .list(
                    report.outside.map {
                        .object([
                            "line": .integer($0.line), "directive": .string($0.directive), "text": .string(OVPNSkipRules.displayText($0.path))
                        ])
                    })
            ]),
            "stored": .optional(report.config),
            "skipped": .list(report.skipped.map { line($0.line, $0.directive, $0.text, $0.reason.rawValue) }),
            "blocking": .list(report.blocking.map { line($0.line, $0.directive, $0.text, $0.reason) }),
            "servers": .list(report.servers.map { .object(["host": .string($0.host), "port": .string($0.port), "tcp": .bool($0.tcp)]) }),
            "certificates": .list(report.certificates.map { .object(["name": .string($0.name), "file": .optional($0.file)]) }),
            "password_mode": .string(report.passwordMode.rawValue), "otp_mode": .string(report.otpMode.rawValue),
            "otp_delivery": .string(report.otpDelivery.rawValue), "username": .optional(report.username),
            "password": .optional(report.password), "needs": .list(report.needs.map { .string($0.rawValue) })
        ]
    }

    static func findOverlap(_ r: OverlapRequest) -> Reply {
        let overlap = TunnelOverlap(config: r.config.text, last: r.last, other: r.other, otherConfig: r.otherConfig?.text)
        return [
            "routes": .list(overlap.routes.map { .string($0.description) }), "domains": .list(overlap.domains.map { .string($0) }),
            "every_name": .bool(overlap.everyName), "takes_all_traffic": .bool(overlap.takesAllTraffic),
            "other_takes_all_traffic": .bool(overlap.otherTakesAllTraffic),
            "traffic_conflict": .bool(overlap.trafficConflict),
            "address_network": .optional(overlap.addressNetwork?.description),
            "dns_servers": .list(overlap.dnsServers.map { .string($0) }),
            "other_dns_servers": .list(overlap.otherDNSServers.map { .string($0) })
        ]
    }

    static func decodeShareFile(_ r: ShareTextRequest) throws -> Reply {
        let file = Data(r.file.utf8)
        guard !isNestedTooDeeply(file) else { throw PTError.unsupportedShareFile }
        let share = try ShareFile.decode(file)
        var files: Reply = [:]
        for (name, content) in share.files {
            guard let text = String(data: content, encoding: .utf8) else { throw PTError.invalidFile(name) }
            files[name] = .string(text)
        }
        return ["profile": .profile(share.profile), "files": .object(files)]
    }
}
