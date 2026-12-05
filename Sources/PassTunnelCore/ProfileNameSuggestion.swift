import Foundation

/// The profile name to suggest for a configuration file, from its name. VPN servers often hand out files named after
/// the server software, the user and the file's role, such as `sslvpn-alice@example.com-client-config.ovpn`; that
/// whole name is long and repeats what the profile already says. The suggestion drops those parts and stays
/// editable wherever it is offered (the import review, the editor's name field).
///
/// The rules, applied to the file's name without its extension and compared without regard to case:
/// - a leading `sslvpn-` (or `sslvpn_`) goes;
/// - trailing `-client-config`, `-config` and `-client` (also after `_` or `.`) go, as often as they repeat;
/// - an `@domain` at the end (`@example.com`) goes, then the endings above once more;
/// - underscores become spaces, and runs of spaces, and separators left at either end, are tidied away.
///
/// When nothing would be left, the plain file name is the suggestion.
public enum ProfileNameSuggestion {
    /// The suggestion for `url`'s file, without its extension.
    public static func name(for url: URL) -> String {
        name(fromFileName: url.deletingPathExtension().lastPathComponent)
    }

    /// The suggestion for a file name without its extension.
    public static func name(fromFileName fileName: String) -> String {
        let plain = fileName.trimmingCharacters(in: .whitespacesAndNewlines)
        if suffixes.contains(where: { plain.caseInsensitiveCompare($0) == .orderedSame }) { return plain }
        var name = plain
        for prefix in prefixes {
            if let r = name.range(of: prefix, options: [.anchored, .caseInsensitive]) {
                name = String(name[r.upperBound...])
                break
            }
        }
        name = droppingSuffixes(name)
        if let at = name.range(of: domainPattern, options: [.regularExpression, .caseInsensitive]) {
            name = droppingSuffixes(String(name[..<at.lowerBound]))
        }
        name = name.replacingOccurrences(of: "_", with: " ")
            .replacingOccurrences(of: " {2,}", with: " ", options: .regularExpression)
            .trimmingCharacters(in: separators)
        return name.isEmpty ? plain : name
    }

    private static let prefixes = ["sslvpn-", "sslvpn_"]
    /// Longest first, so `-client-config` goes as one.
    private static let suffixes = ["client-config", "config", "client"]
    /// A trailing email domain ending in an alphabetic top-level domain.
    private static let domainPattern = "@[a-z0-9-]+(?:\\.[a-z0-9-]+)*\\.[a-z]{2,}$"
    private static let separators = CharacterSet(charactersIn: "-_. ").union(.whitespacesAndNewlines)

    private static func droppingSuffixes(_ name: String) -> String {
        var name = name
        var changed = true
        while changed {
            changed = false
            for suffix in suffixes {
                for separator in ["-", "_", "."] {
                    if let r = name.range(of: separator + suffix, options: [.anchored, .backwards, .caseInsensitive]) {
                        name = String(name[..<r.lowerBound])
                        changed = true
                    }
                }
            }
        }
        return name
    }
}
