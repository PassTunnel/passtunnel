import Foundation
import PassTunnelKit
import PassTunnelVPNConfig

#if canImport(Glibc)
import Glibc
#endif

/// Import runs as the user. The passphrase unlocks the input once and is never retained.
public enum ClientCertificate {
    typealias Failure = ClientIdentity.Failure
    private static let limit = 256 * 1024

    /// Read only a bounded regular file. Neither its name nor a tool diagnostic reaches an error.
    private static func read(_ url: URL) throws -> Data {
        guard geteuid() != 0, url.isFileURL else { throw Failure.malformed }
        let fd = open(url.path, O_RDONLY | O_CLOEXEC | O_NONBLOCK | O_NOFOLLOW)
        guard fd >= 0 else { throw Failure.malformed }
        let file = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? file.close() }
        var st = stat()
        guard fstat(fd, &st) == 0, st.st_mode & S_IFMT == S_IFREG, st.st_size > 0, st.st_size <= limit,
            let data = try? file.read(upToCount: limit + 1), data.count == st.st_size
        else { throw Failure.malformed }
        return data
    }

    private static func convert(_ args: [String], input: Data, failure: Failure = .malformed) throws -> Data {
        guard geteuid() != 0 else { throw Failure.unavailable }
        guard
            var run = try? SystemToolRunner(timeoutStop: .kill).run(
                "/usr/bin/openssl", args, environment: ["LC_ALL": "C", "OPENSSL_CONF": "/dev/null"], input: input, timeout: 10)
        else { throw Failure.unavailable }
        defer { run.wipe() }
        #if os(Linux)
        // OpenSSL 3 moved RC2 to the legacy provider. Retry only an unsupported
        // algorithm, never a MAC failure, and never expose the diagnostic.
        if run.status != 0, args.first == "pkcs12", !args.contains("-legacy"),
            run.errorOutput.range(of: Data(":unsupported:".utf8)) != nil
        {
            return try convert(args + ["-legacy"], input: input, failure: .unavailable)
        }
        #endif
        guard run.status == 0, run.output.count < SystemToolRunner.maxOutput else { throw failure }
        return run.output
    }

    public static func load(_ file: URL, keyFile: URL? = nil, passphrase: String) throws -> ClientIdentity {
        guard passphrase.utf8.count <= 512, !passphrase.utf8.contains(where: { [0, 10, 13].contains($0) }) else {
            throw Failure.passphrase
        }
        var input = try read(file)
        defer { input.wipe() }
        var password = Data((passphrase + "\n").utf8)
        defer { password.wipe() }
        guard let dir = try? PrivateToolFiles.shared.create(.import, in: "/tmp") else { throw Failure.unavailable }
        defer { PrivateToolFiles.shared.remove(dir) }
        let source = dir + "/input"

        // Pass only the private copy's generated path. The passphrase travels on stdin.
        let bundle = input.first == 0x30
        if bundle {
            guard keyFile == nil else { throw Failure.malformed }
            try PrivateToolFiles.shared.write(input, in: dir, file: "input")
            let args = ["pkcs12", "-nodes", "-in", source, "-passin", "stdin"]
            input = try convert(args, input: password, failure: .passphrase)
        } else if let keyFile {
            input.append(10)
            input.append(try read(keyFile))
        }
        // Bag metadata may contain arbitrary bytes. Only ASCII PEM blocks are retained.
        let pem = String(decoding: input, as: UTF8.self)
        let lines = pem.components(separatedBy: .newlines)
        let keys = lines.filter { $0.hasPrefix("-----BEGIN ") && $0.hasSuffix("PRIVATE KEY-----") }
        guard keys.count == 1 else { throw Failure.malformed }
        var certificates: [String] = []
        var block: String?
        for line in lines {
            if line == "-----BEGIN CERTIFICATE-----" {
                guard block == nil else { throw Failure.malformed }
                block = line + "\n"
            } else if block != nil && !line.isEmpty {
                block?.append(line + "\n")
                if line == "-----END CERTIFICATE-----", let cert = block {
                    guard certificates.count < 8 else { throw Failure.malformed }
                    let canonical = try convert(["x509", "-outform", "PEM"], input: Data(cert.utf8))
                    certificates.append(String(decoding: canonical, as: UTF8.self))
                    block = nil
                }
            }
        }
        guard block == nil, !certificates.isEmpty else { throw Failure.malformed }
        let key: Data
        if bundle {
            key = try convert(["pkcs8", "-topk8", "-nocrypt", "-passin", "pass:"], input: input)
        } else {
            try PrivateToolFiles.shared.write(input, in: dir, file: "input")
            key = try convert(["pkcs8", "-topk8", "-nocrypt", "-in", source, "-passin", "stdin"], input: password, failure: .passphrase)
        }
        let pub = try publicKey(key)
        guard let index = try certificates.firstIndex(where: { try matches(Data($0.utf8), pub) }) else { throw Failure.mismatch }
        let leaf = certificates.remove(at: index)
        try checkExpiry(Data(leaf.utf8))
        return try ClientIdentity(certificates: leaf + certificates.joined(), key: String(decoding: key, as: UTF8.self))
    }

    static func check(_ identity: ClientIdentity) throws {
        let chain = Data(identity.certificates.utf8)
        guard try matches(chain, publicKey(Data(identity.key.utf8))) else { throw Failure.mismatch }
        try checkExpiry(chain)
    }

    private static func publicKey(_ key: Data) throws -> Data {
        try convert(["pkey", "-pubout", "-passin", "pass:"], input: key)
    }

    private static func matches(_ chain: Data, _ pub: Data) throws -> Bool {
        let leaf = try convert(["x509", "-noout", "-pubkey"], input: chain)
        return !leaf.isEmpty && leaf == pub
    }

    private static func checkExpiry(_ chain: Data) throws {
        _ = try convert(["x509", "-noout", "-checkend", "0"], input: chain, failure: .expired)
    }

    static func resolve(_ revision: UUID, stored: String?) throws -> ClientIdentity {
        guard let stored, stored.hasPrefix(revision.uuidString + "\n"),
            let identity = try? JSONDecoder().decode(ClientIdentity.self, from: Data(stored.dropFirst(revision.uuidString.count + 1).utf8))
        else { throw Failure.missing }
        try check(identity)
        return identity
    }

    /// A new revision invalidates cached confirmations in other processes. Stale pairs fail closed.
    @MainActor
    public static func save(_ identity: ClientIdentity?, id: String, store: ProfileStore, vault: SecretVault) throws {
        if let identity { try check(identity) }
        try store.update(id) { p in
            guard p.type == .forti || p.type.usesOpenConnect else { throw PTError.invalidField("client_identity") }
            if let identity {
                let revision = UUID()
                p.clientIdentity = revision
                let value = revision.uuidString + "\n" + String(decoding: try JSONEncoder().encode(identity), as: UTF8.self)
                try vault.store(p, .identity, value)
            } else {
                try Secrets.deleteChecked(id, .identity)
                vault.reset(id)
                p.clientIdentity = nil
            }
        }
    }
}
