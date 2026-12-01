import Foundation

/// The server addresses a profile's openconnect tunnels (Cisco AnyConnect, Palo Alto GlobalProtect) came up
/// through since the computer started, as the helper (or passtunneld) itself saw them (#325). Its only use: a host
/// route to such an address that a session left behind may be removed (`HelperCore.removeServerRoute`), also when the
/// address is in none of the profile's files: a GlobalProtect gateway the portal chose, a Cisco AnyConnect server
/// behind a name that resolves to another address now, the last known address a try used (#292).
///
/// `<run root>/servers/<uid>/<profile ID>`: one address per line, newest first, at most `maxAddresses`, written only
/// by root, 0600, in root-owned 0700 directories, replaced atomically (a new file renamed over it), read back only
/// from a regular, single-link file root owns (`HelperCore.readOwnFile`), every line a strict IP address
/// (`HelperCore.serverAddress`). An address is added when the session's hook (root) reports its tunnel up for the
/// first time: the address openconnect was told to connect to (`OpenConnectStart.resolve`'s, or an IP-address host),
/// which a VPN server there then accepted. An unprivileged process cannot write it, and gets an address into it only
/// by having a tunnel actually come up through a server at that address, which it could connect to anyway. The run
/// root does not outlive a restart (`/var/run`, `/run`), and neither does a route left behind, so the two cover the
/// same time.
public enum ServerLedger {
    /// The directory below the run root.
    public static let dirName = "servers"
    /// The most addresses kept per profile.
    public static let maxAddresses = 16
    static let maxBytes = 4096

    public static func path(runRoot: String, uid: uid_t, profileID: String) -> String {
        runRoot + "/" + dirName + "/\(uid)/" + profileID
    }

    /// The address a session started with `start` connects to: `resolve`'s (`<host>:<address>`), or the host when it
    /// is an address; nil otherwise (openconnect then looks the name up itself, out of the helper's sight).
    public static func address(of start: OpenConnectStart) -> IPAddress? {
        if let resolve = start.resolve, let colon = resolve.firstIndex(of: ":") {
            var text = String(resolve[resolve.index(after: colon)...])
            if text.hasPrefix("["), text.hasSuffix("]") { text = String(text.dropFirst().dropLast()) }
            return try? HelperCore.serverAddress(text)
        }
        return try? HelperCore.serverAddress(start.host)
    }

    /// The addresses kept for the profile, newest first; empty when there are none or the file is not one root wrote
    /// (anything else fails as a whole: no line of it counts).
    public static func addresses(runRoot: String, uid: uid_t, profileID: String) -> [IPAddress] {
        guard HelperCore.isValidProfileID(profileID),
            let data = try? HelperCore.readOwnFile(path(runRoot: runRoot, uid: uid, profileID: profileID), maxBytes: maxBytes),
            let text = String(data: data, encoding: .utf8)
        else { return [] }
        var out: [IPAddress] = []
        for line in text.split(separator: "\n", omittingEmptySubsequences: false) where !line.isEmpty {
            guard let address = try? HelperCore.serverAddress(String(line)) else { return [] }
            if !out.contains(address) { out.append(address) }
        }
        return Array(out.prefix(maxAddresses))
    }

    /// Adds `address` for the profile (first, once), keeping the newest `maxAddresses`. Root only (the directories
    /// must be ours); a failure is thrown, and the caller only logs it.
    public static func record(_ address: IPAddress, runRoot: String, uid: uid_t, profileID: String) throws {
        guard HelperCore.isValidProfileID(profileID) else { throw HelperCore.Failure.invalidProfileID(profileID) }
        _ = try HelperCore.serverAddress(address.description)
        try HelperCore.ensureRootOwnedDir(runRoot)
        try HelperCore.ensureRootOwnedDir(runRoot + "/" + dirName, mode: 0o700)
        try HelperCore.ensureRootOwnedDir(runRoot + "/" + dirName + "/\(uid)", mode: 0o700)
        let kept = addresses(runRoot: runRoot, uid: uid, profileID: profileID).filter { $0 != address }
        let text = ([address] + kept).prefix(maxAddresses).map { $0.description + "\n" }.joined()
        try HelperCore.checkLines(text, count: min(kept.count + 1, maxAddresses), file: profileID)
        try OpenConnectJournal.replace(path(runRoot: runRoot, uid: uid, profileID: profileID), with: text)
    }
}
