import Foundation
import PassTunnelKit

/// Bytes a tunnel interface has sent and received since it came up (`ConnectionManager.tunnelTraffic(for:)`).
public struct TunnelTraffic: Equatable, Sendable {
    public var sent: Int64
    public var received: Int64

    public init(sent: Int64, received: Int64) {
        self.sent = sent
        self.received = received
    }

    /// One count as the panel shows it: `ByteCountFormatter`, `.file` count style ("276 KB").
    public static func format(_ bytes: Int64) -> String {
        let formatter = ByteCountFormatter()
        formatter.countStyle = .file
        formatter.allowsNonnumericFormatting = false
        return formatter.string(fromByteCount: max(0, bytes))
    }

    /// The panel's words: "↑ 276 KB ↓ 481 KB".
    public var text: String { "↑ \(Self.format(sent)) ↓ \(Self.format(received))" }

    /// For VoiceOver: "sent 276 KB, received 481 KB".
    public var spoken: String {
        String(localized: "sent \(Self.format(sent)), received \(Self.format(received))")
    }
}
