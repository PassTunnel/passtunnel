# PassTunnel app & CLI specification

Companion to ARCHITECTURE.md (core, helper, storage). This document is the spec for the
`PassTunnel` executable target: SwiftUI app, menu bar, CLI, and `ConnectionManager`.

Product promise: **you never type a one-time code again.** Every screen should make the live
code and "connect with it filled in" the obvious thing.

## Process model

One binary, two modes:
- **GUI**: launched as an app (no arguments, or `-psn_…`). SwiftUI `App` with a main `Window`,
  a `MenuBarExtra`, and a `Settings` scene. Dock icon shown while a window is open; when the last
  window closes the app keeps running in the menu bar (`NSApp.setActivationPolicy(.accessory)`),
  and opening the main window from the menu bar switches back to `.regular`.
- **CLI**: when invoked as `passtunnel` (argv[0] basename) or with a first argument that is a known
  command. The app installs the symlink `/usr/local/bin/passtunnel` (or `~/.local/bin` if not
  writable, with a hint to add it to PATH) from Settings → General → "Install command-line tool".
- Single instance for GUI (`NSRunningApplication` check → activate the existing one and exit).
- Opened files (`.passtunnel`, below) arrive as Apple events to the GUI only: CLI mode returns
  before `NSApplication` starts, and the app never treats its arguments as files to open.
- Resources: use `Bundle.main` (never `Bundle.module`, it crashes in a signed .app).

## ConnectionManager (Core, `Sources/PassTunnelCore/ConnectionManager.swift`)

`@MainActor final class ConnectionManager: ObservableObject`
- `@Published private(set) var states: [String: ConnectionState]` and `lastError: [String: String]`.
- Polls every 3 s while the app runs (and immediately after wake, after any action). OpenVPN state
  from `ManagementSocket` (unix socket in the helper's run directory); Forti from helper `status` + log parsing.
  Every poll (and `AppModel.reload`) also runs `revalidateDestinations` (see step 0 below).
  Apply results with a monotonically increasing sequence number so stale polls never overwrite newer
  state.
- `connect(_ id:, given: [CredentialField: String]) async throws`:
  0. "Confirm with Touch ID" (`Profile.requireAuth`, see below): when a secret the connect uses is stored
     encrypted and not unlocked, `vault.unlock` asks (Touch ID / Mac password) before anything starts;
     a cancel throws `PTError.userConfirmationCancelled` (no helper call, no `lastError`), a failure is
     recorded in `lastError` like any connect failure. Not asked when the profile is already
     connecting or connected. The prompt names the server (`UserPresenceAction.reason(name, host:)`:
     "connect to “Acme VPN” (vpn.example.com)"). Decrypted values are bound to the profile's
     `ProfileDestination` (fingerprint of `config.ovpn`, or Forti host, port and trusted cert) when the
     user confirms; values confirmed for another destination are dropped first
     (`vault.forgetUnlessBound`), so a changed server always asks again.
  1. read profile; check `Secrets.has` for keychain password / TOTP secret → precise error if missing
  2. TOTP: if this window's code was already sent (by the app or the CLI, `profiles/<id>/.last-otp`),
     always wait for the next one, whatever the setting below (a server rejects a reused code); with
     `Preferences.waitForFreshCode` (Settings → "Wait for a fresh code", default on), also when 5 s or
     less remain in the window (`Preferences.freshCodeSeconds`). "Waiting for a fresh code…", at most
     one window, not counted against the timeout; `disconnect` ends the wait at once. The setting is
     read from `config.json` at every connect: the app, the CLI and `passtunnel mcp` follow the same one
  3. `OTPComposer.compose` → helper `startOpenVPN` (with `configSHA256` of the `config.ovpn` read for the
     destination; a `config.ovpn` the app cannot read fails the connect with `missingConfig` before any
     secret is read; a helper reply `config_changed` → `DestinationChangedError`, not retried) / `startForti`
  4. wait until connected (timeout 60 s OpenVPN, 120 s Forti); on auth failure read the log tail and throw
     `PTError.authFailed(details)`; on timeout stop the process. When the tool exits or the time is up,
     the log decides (`VPNLog.verdict`): a name that did not resolve is `PTError.hostNotFound`, a server
     that never answered (refused, timed out, no route, no TLS answer; or nothing at all in time after the
     tool tried) `PTError.serverUnreachable` with the tool's reason, else `connectFailed` / `connectTimeout`.
     Cisco AnyConnect, and Palo Alto GlobalProtect with `skip_portal`: a name that did not resolve before anything was
     sent is tried once more at the address it had at the last connection by it (`LastKnownAddress`,
     docs/ARCHITECTURE.md, "Last known server address"; the certificate is still checked against the name); when that
     fails too with nothing sent, the failure stays `host_not_found` (`PTError.knownAddressFailed`) and says which
     address, confirmed when, was tried and what happened there. Only that try may read a timeout as no answer (the
     run killed, its whole output read: nothing sent, no TLS session), and then its code goes back; a timeout by the
     name stays a timeout with its code spent. A name not found after the sign-in went out is
     `hostNotFoundAfterSignIn`, shown with its own message (sign-in sent, code used up, the name), never a rejection,
     never retried.
     OpenVPN (#298), for a config with one `remote` host name, no `<connection>` block or proxy, and an explicit
     identity of that server (`verify-x509-name` with a name or subject, or `peer-fingerprint`; `remote-cert-tls`
     alone is not one), a numeric port and no `preresolve`: a run
     whose log shows only that name not resolved and no TLS session is followed by one run the helper starts with
     `--management-query-remote` (`OpenVPNStart.queryRemote`); every management client answers `remote MOD <address>
     <port>` for that name (`OpenVPNRemoteAnswer`), and the config's checks stay as they are. FortiGate has no such
     fallback.
  5. any failure is kept typed in `failures[id]` (`ConnectionFailure`: kind, the server's reply, the tool's
     reason, whether the sign-in reached the server, or may have (`VPNLog.credentialsSent`), and whether a code went
     with it and with how many seconds left, tries); a cancelled attempt too, though it sets no
     `lastError`. When the sign-in never reached the server, the `.last-otp` record this attempt wrote is
     put back as it was (unless another process wrote one since; never after a cancel, whose tool may still
     be on its way), so the next connect does not wait for a fresh code. A rejected sign-in is never retried (decision D-7): neither by an automatic reconnect nor
     by a health-forced one.
  6. clock check (decision D-16): after a FortiGate rejected a sign-in this manager sent, it asks the
     gateway for its time in the background (`ServerClock.gateway`: one `HEAD /` over TLS to host:port,
     accepted when the certificate's SHA-256 is the profile's trusted certificate or the system trusts it
     (no network fetch for that), as openfortivpn decides; no credentials or cookies; the `Date` header
     against the middle of the exchange; 5 s at most). The result (`ClockOffset`) goes to
     `clockOffsets[id]`, to `profiles/<id>/clock.json` (0600; `lastClock` reads it for other processes)
     and to `failures[id].clock` if that failure is still the last one. `clockCheckFinished(id)` waits for
     it (`AutomationService.connect` does before reporting a failure). Never at launch, never for another
     failure, never for OpenVPN (no reliable server time); Linux does not ask the gateway. `checkClock()`
     (the app's Check button, `diagnose --check-clock`, on request only) asks the time server
     (`ServerClock.timeServer`: SNTP to `time.apple.com`; on Linux the configured NTP server), keeps it in
     `timeServerClock` and adds it to each rejected sign-in's failure that has no newer measurement.
     Off by 15 s or more (`ClockOffset.isWrong`) makes codes fail.
- A server that did not answer (`unreachable`: refused, timed out, no route, no TLS answer; nothing was
  sent, so the code's period was given back) is tried again, by the app only (`retriesUnreachable`; the CLI
  and the MCP server report the failure): after a connect (manual or at login) and after a drop's automatic
  reconnects (decision D-7), every 30 s, at most 10 tries in all (`UnreachableRetry`:
  `unreachableRetries[id]` with the tries, when the first and the last failed and `nextTryAt`; shared in
  `profiles/<id>/.retry` for `status --json` / `get_status`). Never after `host_not_found`, a rejected
  sign-in or any other failure. Each try connects with `interactive: false` and a fresh code: a protected
  profile uses the session's or the reuse window's secrets, else the tries stop with
  `confirmationRequired`. OpenVPN gives each try 10 s (`--server-poll-timeout 10`) and makes one try per
  run (`--remap-usr1 SIGTERM`). "Try now" is `retryNow(id)`; Stop is `disconnect(id)` (from the CLI too,
  seen on the next poll); a manual connect replaces them. The manager watches the network path while it
  runs (`networkStatus`, `NetworkPath`: online or not and Wi-Fi / Ethernet / cellular / other, for "This
  Mac is online · Wi-Fi"; never a probe): offline the tries wait, online again or on another network they
  start over after 2 s with the count at zero. After a drop the end is the reconnect's (`reconnected`,
  `reconnectFailed`); a manual connect's tries send no events. `failureDetails(id)` is "Copy details":
  plain text (profile name, server with port and UDP/TCP, what went wrong and the tool's reason, whether the
  sign-in was sent, the tries and their times, the next try, the network, the app version; no password,
  code or user name) that the app puts on the pasteboard as ordinary text.
- `disconnect(_ id:)` → helper `stop`; marks the profile *user-stopped* so it is not treated as a drop.
- Drop detection: only `connected → disconnected` with no action in flight and not user-stopped.
  Then: notification (if enabled, see Notifications) and, if `profile.autoReconnect && profile.unattended`
  and secrets exist, reconnect with backoff 5 s / 15 s / 45 s (generation counter; any manual action cancels).
  Automatic and health-forced reconnects never prompt (`interactive: false`): they use the decrypted
  secrets the manager keeps for a session it connected (dropped, overwritten, on user disconnect, final
  reconnect failure or when the profile is forgotten) or the reuse window; otherwise they fail with
  `PTError.confirmationRequired` (not retried; "Could not reconnect" with a Connect action), e.g. for a
  session the CLI started. When the destination of a protected profile changed after the user
  confirmed the session, its secrets are dropped and it is not reconnected (drop or forced health
  reconnect): the event `destinationChanged` becomes the notification "“Acme VPN” was not
  reconnected" / "Its server settings changed after you confirmed the connection. Click to connect
  and confirm again." (shown even with drop notifications off; Connect action like
  `droppedWhileAsleep`). A reconnect already running stops with `DestinationChangedError` the same way.
  On the health path the tunnel is not stopped (`destinationChanged(stillConnected: true)`): the
  notification is "“Acme VPN” server settings changed" / "It is still connected to the server you
  confirmed, which is not responding. Reconnect to confirm the new settings." (no Connect action, a
  click shows the profile; the badge is not marked as dropped).
- Health: every 30 s for connected profiles with `healthHost`; 2 consecutive failures → "connected
  but unreachable" (amber) + one notification per outage; if auto-reconnect, one forced reconnect per
  outage. Success clears the outage.
- Wake (`NSWorkspace.didWakeNotification`): poll after 4 s, health-check, reconnect eligible profiles
  that were connected before sleep. Sleep ends the reuse window (`vault.reset()`). A profile whose
  connect needs a confirmation (`vault.requiresConfirmation`) is not reconnected and nobody is prompted
  out of the blue: the event `droppedWhileAsleep` becomes the notification "“Acme VPN” disconnected
  while the Mac was asleep." / "Click to reconnect." (shown even with drop notifications off, as it
  replaces the automatic reconnect); clicking it or its Connect action runs `AppModel.connect`, which asks.
- Disconnect never asks.
- Session limit: notification `sessionNotifyMin` before `sessionLimitMin` elapses (once per session).
- Activity log (`ActivityLog`, `profiles/<id>/activity.jsonl`): typed events, never sentences, so the app
  also shows what the CLI or `passtunnel mcp` did. A connect this manager starts records `connecting`
  (OpenVPN's first `remote` with its port and UDP/TCP; Forti host and port), `waiting_for_code` (`used` or
  `expiring`, the seconds to wait), `sending` once the helper has the credentials (user name, whether a
  password and a code went, the code's seconds left and template or `separate`), `auth_accepted`
  (OpenVPN `PUSH_REPLY` or a management state past AUTH, openfortivpn "Authenticated."; at the latest
  when connected), `connected` (address), or its failure: `rejected` (the server's `AUTH_FAILED…` reply),
  `unreachable` (tries, reason) or `failed` (the `ConnectionFailure` kind, reason, whether the sign-in was
  sent; nothing for a cancel, which `disconnect` records). A try at the server's last known address after its name failed
  records `trying_last_known_address` (host, server address, confirmed when) before that try's events; its `connected`
  then has `via_server_address`, and its failure is `last_known_address_failed` (the `KnownAddressTry`) instead of
  `failed`. A session it
  only follows records nothing (its owner does). Drops record `link_dropped` (whether it reconnects),
  automatic attempts `reconnecting` (attempt of total) and, after a failed one, `next_try`;
  `disconnect` records `disconnected_by_user` when the session was up (for a session this process has
  not seen, from the tool's log) and `stopped_by_user` for a connect, a code wait or pending reconnects
  it ended. What the helper wrote into an OpenVPN profile's log about the Mac's DNS after a session
  (docs/ARCHITECTURE.md, "DNS script (macOS)") becomes `dns_restored` (a network service got its own DNS
  back: its name and what of the VPN's was still set) or `dns_left_behind` (a VPN's DNS is still set there:
  the helper tries again, or nothing showed that PassTunnel set it), recorded before a connect (what a retry
  added to the last session's log), when a connect ends, after a disconnect and after a drop, each once since
  the last `connecting`; only the helper's lines before the tool's first line and after its last one count,
  and only OpenVPN logs are read (the tools print a server's words into the same log). A `host_not_found`
  failure while a VPN's DNS is left behind on the service the Mac uses records `dns_left_behind` before
  `failed` and says so on the failure card (`ConnectionFailure.dnsLeftBehind`); when the server's last known
  address is tried, `dns_left_behind` comes before `trying_last_known_address`, once, whether the try connects
  or ends in `last_known_address_failed`, and the card says what was tried, then the DNS. Before each try, a route an ended
  OpenVPN session of the user's added (the helper saw it) and left through a router of a network the Mac is no longer on
  is removed by the helper and recorded as `server_route_removed` or `network_route_removed`; a host route to the
  profile's server that is still there is recorded as `server_route_left_behind` with why, and records that were full as
  `routes_not_recorded` (docs/ARCHITECTURE.md, "A server's route left behind"); a failure with nothing sent then carries it
  (`ConnectionFailure.serverRouteLeftBehind`) and its card says so. The password is never recorded; a code at most as its first three digits (never more than
  half of it), which only the app may show (`ActivityEvent.sentence(showingCodeDigits:)`); the CLI and
  MCP leave them out (`withoutCodeDigits`). `activity(id)` reads the file, `lastSending(id)` gives "sent
  at 09:41:02" / "Sent with 22 s left", and the `activity` publisher sends each event this process records.
  The file keeps the last 500 events (mode 0600); writers take `.activity.lock` (flock) and replace the
  file atomically, readers skip lines they cannot decode. The file watcher ignores both.

## Main window

The main window (`MainSplitView`, decision D-23) is a `NavigationSplitView`, about 1080×700 by default and at least
820×560:
- **Sidebar** (236–320 pt, 272 ideal): the search field, always there; the section "Profiles" with one row per
  profile (`SidebarRow`): the name, the short status in the state's color with its dot (`ProfileStatusRow`) and the
  live code in 13 pt SF Mono on the right ("••• •••" while the detail masks it, below). No icons, no buttons in the
  rows. Drag to reorder (`order`), the context menu below, Return and double-click run the detail's main button. A
  bottom bar holds `+`, which opens the add view below (the File menu keeps the six add and import items), and a
  gear that opens Settings. Without profiles the section says "No profiles yet." / "Add one to get started."
- **Sidebar groups** appear below "Profiles" in the order of their first member. "Profiles" holds ungrouped
  profiles followed by unsupported ones. Its header stays visible even when every profile is grouped. Click a group
  header to expand or collapse it. It shows the name and count, plus the most urgent status dot while collapsed.
  Closing a group keeps its selected profile in the detail. Search includes group names, opens matching sections
  temporarily and disables reordering and folding. Whitespace alone leaves search inactive. The header menu offers Rename Group… (an existing name merges
  groups and keeps the destination’s expanded or collapsed state) and Ungroup. Both preserve profile order.
  - Drag onto a group header or the middle of a grouped row to join it, or onto "Profiles" to leave a group.
    These moves and the Move to Group menu append the profile after the destination’s last member.
    Dropping onto the middle of an ungrouped row asks for a name for both profiles. A new group takes the
    target’s place with the dragged profile second. Cancel keeps both where they were.
  - The top and bottom quarters of a row show an insertion line for a move before or after it, adopting the
    target group. A filled highlight indicates a drop onto a row or header. VoiceOver offers Move Up and
    Move Down within a section. Files and images dropped over rows and headers still import. Unsupported
    rows take no part in dragging. Groups are local to the sidebar and leave the menu bar panel unchanged.
- **Detail** (`ProfileDetailView`): the name (28 bold), where it connects (`vpn.example.com:1194 · OpenVPN · UDP`
  from the first `remote` of `config.ovpn`, `OVPNAnalyzer.endpoint`, with "+N more" when there are several;
  `gw.example.net:443 · FortiGate`; `vpn.example.com:8443/engineering · Cisco AnyConnect` with the user group), the
  main button on the right and the long status line below
  (`ProfileStatusLine`); then the code cards below. The main button is `DisplayStatus.action`: Connect
  (also after a drop), Cancel while connecting or waiting for a fresh code, Disconnect once connected, Stop during
  an automatic reconnect, Try again after a failure; Connect, Disconnect and Try again are primary capsules, Cancel
  and Stop secondary, all as wide as the widest label. The toolbar has Edit and ⋯ (Copy Code, Copy Password +
  Code, Share…, Show Log, Pin to Menu Bar / Unpin from Menu Bar, Default Profile, Move to Group, Delete…). The window shows the default profile (else the first) when
  nothing is selected and the add view is closed.
- **Code cards** (`Views/CodeCards.swift`; their rules are `CodeCard` and `ServerReceives` in Core): two hairline cards
  in equal columns of the same height, stacked at full width when a column is too narrow for them (`CardColumns`).
  - **Current code** (`CurrentCodeCard`, profiles with a TOTP secret): the code in 44 pt SF Mono, the 26 pt
    countdown ring with the seconds beside it (in the text color; amber in the last 5 s and while a connect waits for
    a fresh code; red is kept for errors), "Next 771 204" under it (the next window's code,
    `CodeCard.nextWindow`), then the secondary capsules Copy code and, with the password in the Keychain, Copy
    password + code (`copyCode`, `copyPasswordAndCode`, with every safeguard below). A copy from them, the Profile
    menu or ⋯ turns the button's label into "Copied ✓" for 1.6 s, cleared early when the code changes
    (`AppModel.lastCopy`, `CodeCard.Copy`); the buttons keep the width of the wider label. A click on the code
    copies it. VoiceOver reads the code as one element ("Current code, 4 8 2, 9 1 3, 12 seconds left, next code 7 7
    1, 2 0 4") whose action is the click.
  - **What the server receives** (`ServerReceivesCard`, `ServerReceives`): one row per field in 13 pt SF Mono,
    built from the profile's real format (`OTPComposer.parts`) and user name with a placeholder password, never the
    real one: `user name  alice` ("asked when connecting" when it is asked), `password  ••••••••482913` (always eight
    bullets, never the password's length, then the code where the format puts it); sent separately, `password
    ••••••••` and a `code  482913` row. Footer: "Format: Append · preview with the current code", or "· will send
    the next code" with the next code in the rows while a connect waits for a fresh one; for a code asked each time
    "· asks for the code when connecting" and dimmed example digits, as without a secret ("· no secret added yet");
    "Password only, no one-time code"; a certificate-only OpenVPN profile shows only "Certificate only: …". The
    footer of a profile that is connected says when the sign-in was sent instead of "preview with the current code":
    "Format: Append · sent at 09:41:02" (the last `sending` of the activity log, taken only when it came shortly
    before the tunnel did, `ActivityEvent.sentAt(connectedSince:in:)`; the rows still show the current code). A
    connect that waits keeps "will send the next code". VoiceOver reads the card as one element.
  - **Activity** (`ActivityCard` in `Views/ActivityViews.swift`, under the code cards, full width): the last six events
    of the profile's activity log (`ActivityLog`, written by the app and the CLI), oldest first, each as the time
    (`HH:mm:ss`, `fg3`; an event of an earlier day says which, "Yesterday 17:09:07" or "Fri, Oct 23 17:09:07",
    `ActivityEvent.timeLabel`, with the sentences kept in line) and the sentence in 11.5 pt SF Mono (`ActivityEvent.sentence(showingCodeDigits: true)`:
    the password as eight bullets, a code as its first three digits and bullets, "Sending sam / ••••••••+604 •••").
    Errors are red (`ActivityEvent.tone`: link dropped, no answer, sign-in rejected, failed), waits for a code amber,
    the rest in the text color; the card is live while a session runs (`ActivityFeed`: the app's own events at once,
    the file's changes, such as a session the CLI runs, within a second). Without events it says "Not connected yet".
    VoiceOver reads each entry as one element, hidden values as "hidden". "Show all" opens the log window.
  - **Activity window** (`ActivityLogWindow`, the `Window` scene `activity-log`, not in the Window menu): the window
    of the profile in `AppModel.activityLogProfile`, titled with its name; its whole activity under day headings
    (Today, Yesterday, then the date), scrolled to the latest, with the text selectable. "Errors only" shows the red
    entries; "Show raw log" opens the VPN tool's `vpn.log` as ⋯ → Show Log does (disabled without one). The footnote
    says passwords are never shown and codes only by their first three digits.
  - **Masked codes** (decision D-5, `CodeCard.isMasked`, `AppModel.codesMasked`): codes hidden in Settings
    (`hideCodes`) and codes whose TOTP secret is stored encrypted ("Confirm with Touch ID"), unlocked or not, show as
    "••• •••" for the current and the next code, as bullets in "What the server receives" and in the sidebar row.
    A click on the code shows them for 20 s (`AppModel.revealCodes`), after the confirmation when they are locked;
    copying never shows them. The menu bar panel keeps hidden codes hidden.
- **Client certificate** (`Views/CertificateViews.swift`): "What the server receives" starts with who the certificate is
  issued to ("saved", dimmed, while it is encrypted and locked). From 30 days before its end
  (`ClientCertificateDetails.warningDays`) a notice under the status line says so and links to the editor; not while it
  is locked, as reading it would ask.
- **Error states** (`Views/FailureCards.swift`, `ClockBanner.swift`, `OverlapSheet.swift`; the facts are Core's:
  `ConnectionManager.failures`, `unreachableRetries`, `networkStatus`, `clockOffsets`, `overlaps(for:)`). After a
  failure the detail shows a card instead of the code cards, above the activity; `DisplayStatus` words the status
  (`failed` with a reason: `signInRejected`, `hostNotFound`, `unreachable`, else the error's message), which the sidebar
  shows short ("Sign-in rejected", "Server not found", "Unreachable, retrying", "Couldn’t connect"):
  - **Sign-in rejected** (`RejectedCard`): the main button is Try again. "The server answered AUTH_FAILED. PassTunnel
    stopped instead of retrying, so your account won’t get locked." (the server's reply, in SF Mono), then facts, each
    with a glyph and words: "The code was fresh / Sent with 22 s left" (more than `Preferences.freshCodeSeconds` left;
    else "about to expire"), the clock when it was measured ("The clock is off by 48 s / Most likely cause. Fix the
    clock, then try again.", or "The clock is right / Within 2 s of time.apple.com"), and, for a password in the
    Keychain, "Changed your password at work? / Update it in PassTunnel" (opens the editor). "Check the clock" runs the
    on-request check with Apple's time server (`ConnectionManager.checkClock`, decision D-16; the card says what it
    asks and that nothing about the user is sent) and shows the result in the clock row.
  - **Clock banner** (`ClockBanner`), above the detail of any profile while the newest clock measurement of any
    profile or the time server is under an hour old and off by 15 s or more (`ClockOffset.recentWarning`): "This Mac’s
    clock is 48 s behind. Codes are worked out from the time, so every code will be wrong until it’s fixed." with
    Open Date & Time (`x-apple.systempreferences:com.apple.Date-Time-Settings.extension`) and Check again (the same
    check; a newer right measurement ends the banner).
  - **Server unreachable** (`UnreachableCard`): while the tries go on the status is "Can’t reach the server · next try
    in 18 s" (or "waiting for the network", "trying again…") and the main button Stop; once they ended, Try again.
    "No answer after 3 tries. Your password and code were not sent." with "This Mac is online · Wi-Fi" (or offline;
    only the system's own view of the network, never a claim that other sites answer, decision D-13), "203.0.113.10:443
    didn’t answer" with the tool's reason, "On a guest or hotel network?", Try now (`retryNow`, while tries go on) and
    Copy details (`ConnectionManager.failureDetails`, ordinary text on the pasteboard, "Copied ✓" for 1.6 s).
  - **Server not trusted** (`ServerTrustCard`, Cisco AnyConnect: openconnect did not trust the certificate and named
    the key, `ConnectionFailure.serverCert`; status "Server not trusted"): "This Mac doesn’t trust the server’s
    certificate (signer not found). Your password and code were not sent.", the key's `pin-sha256:…` in SF Mono
    (selectable), "Check the fingerprint first", and **Trust This Server…** (primary) with Copy details. The button
    asks first, naming the server and the full pin ("Trust vpn.example.com:8443/engineering?" / "PassTunnel will accept
    only the server key with this fingerprint: …"; Trust Server, Cancel), then saves only the pin in `server_cert`
    (`AppModel.trustServer`, `ConnectionManager.trustServer`); Try again then uses it ("This profile trusts this key
    now"). It is offered only while the profile still names the server of the failed sign-in with the pin it had
    (`ServerTrustOffer`). A profile whose pinned key the server no longer presents gets "The server presented another
    key than the one this profile trusts.", a warning that someone may be intercepting the connection, and **Trust the
    New Key…**, whose confirmation shows the key it replaces too.
  - **Host scan required** (`HostScanCard`, Cisco AnyConnect, status "Host scan required"): the server asked for a host
    scan (Cisco Secure Desktop), which PassTunnel never runs; the line "Your password and code were not sent." appears only when the sign-in form had not been sent yet (a server can ask for the scan after it); "Ask your IT team"
    and Copy details.
  - **Client certificate** (`CertificateFailureCard`; FortiGate, Cisco AnyConnect, Palo Alto GlobalProtect): the server
    requires or refused one, the gateway asked for it again while the tunnel was set up, or the saved one has expired, is
    missing or cannot be used (`ClientCertificateProblem`, told from Core's fixed reasons). The status line says which,
    the card names the certificate and its end when they show without asking, and **Add Certificate…** / **Change
    Certificate…** (primary) opens the editor at the certificate (`EditorRequest.field`); not for a gateway that asks
    twice, where another certificate would not help. After a certificate was added: "This profile has a valid
    certificate now".
  - **Host not found and other failures** (`MessageCard`): the tool's reason, and that the password and code were not
    sent; a name that was not found also points to the profile's address.
  - **Overlapping tunnels** (`OverlapSheet`): connecting a profile whose routes or DNS names overlap with a connected
    one (`ConnectionManager.overlaps(for:)`, before any prompt for secrets; `AppModel.connect`) asks first: "Lab
    overlaps with Work", a table per connected profile (networks, DNS names and all traffic: Yes or —, Overlap), then
    Cancel, Connect both and Switch to Lab (primary; disconnects the others first). It says only that the shared
    traffic can go through just one of the two tunnels, not which one (decision D-22: not verified on a Mac). The
    CLI and the MCP server warn and go on.
- **First run and add view** (`FirstRunView`, decisions D-13 and D-18): without profiles the detail shows the app
  icon, "Add your first VPN" and "PassTunnel works out the one-time code and sends it with your password when you
  connect. No account. Your passwords and secrets stay on this Mac."; the sidebar's `+` shows the same view titled
  "Add a VPN", with no profile selected (selecting one, an import or Escape closes it). Then:
  - a dashed drop zone, "Drop a .passtunnel or .ovpn file here" with Choose File… (`ImportActions.importFile`: an
    `.ovpn`/`.conf` or `.passtunnel` file, imported as File → Import .ovpn… / Import Shared Profile… do); a drop on it
    is the window's drop, outlining the zone instead of the window;
  - one tile per other way in, as wide as each other (`AddOption`): "Scan a QR code on screen" / "Select the
    authenticator QR open in your browser." (macOS 14 and later, hidden on macOS 13; the editor's Scan QR on screen,
    `ScreenQRScanner`, then like a QR image, `ImportActions.newProfileFromScreen`), "Use a QR image" (an image file;
    its code is read as everywhere, then "What is this code for?" offers Account and the VPN types
    (`ImportActions.typeAlert`) and a new
    profile's editor opens with the code filled in and the issuer as its name, `ImportActions.startProfile`) and
    "Enter details by hand" ("What would you like to add?", then the editor). No footnote about Screen Recording: the picker
    needs no permission, and the fallback that does explains itself first;
  - while the helper is not installed, a card that says what it is for, with Install Helper
    (`AppModel.installHelper` → `HelperInstaller.registerRetrying`, as Settings → Helper; Login Items open when macOS
    asks for the approval) and, for a bundled copy in `/Applications`, the checkbox "Install and repair the helper
    automatically" / "macOS still asks you to approve it in Login Items." (`autoInstallHelper`, off by default, see
    Settings → Helper; checking it installs at once). With it on, the first-run screen installs a missing helper by
    itself while it is the frontmost window (`HelperAutoInstall`, trigger `firstRun`). Then "Open Login Items…" while the
    approval is pending (with "Turn on PassTunnel in System Settings → General → Login Items. Acme VPN connects if you do
    within 5 minutes." and Cancel Connecting while a connect waits for it), "Checking that the helper answers…" until it has, "The
    helper is turned on but does not answer. Repair it in Settings → Helper." (Open Helper Settings) when it does not,
    and "The helper is installed and running." once it answers, until the view goes. The card follows the status
    every 2 s.
- **Open at login**: once there is a profile, the detail ends with "Open PassTunnel at login?" / "Starts quietly in
  the menu bar, without opening the window." and Not Now / Open at Login (the buttons go under the words when the
  window is narrow), until it is answered (`AppModel.answerOpenAtLogin`: Open at Login registers the login item, Not Now
  turns launch at login off; either sets `PTOnboardingDone`, which the onboarding sheet of earlier versions set too,
  so a Mac that went through it is not asked again). Not asked when PassTunnel already opens at login or
  does not run as an app.
- **Profile menu**: ⌘↩ runs the main button, ⌘C copies the code (in a text field ⌘C stays the field's), ⇧⌘C the
  password and code, ⌘E edits; off while a sheet is open.
- **Import review** (`ImportReviewView` + `ImportReviewModel`, Editor): every way an `.ovpn` comes in (a drop,
  Import .ovpn… in the File menu, the first-run and add view, a file opened from Finder, AirDrop or `open`) reads it
  with `ProfileStore.analyzeOVPN` and shows the review in the detail instead of a profile
  (`AppModel.importReview`; the sidebar has no selection, and choosing a profile leaves the review like Cancel:
  nothing was written). A file with a blocking line never gets there: an alert lists every such line.
  Title "Review work.ovpn" (22 bold), "From Downloads · OpenVPN · name it below". Left, "Found in the file": Server
  (the first `remote` in SF Mono, "+N more", transport), Certificates ("CA, client certificate, and key, inside the
  file" / "from files next to it"), Sign-in ("Certificate only", "User name and password", "…, plus a one-time
  code" with a `static-challenge` or a code secret added); a green check, or an amber warning when there is no
  server. Then, when lines are skipped, an amber "2 lines will be skipped" card with the lines in SF Mono (the
  reason as a tooltip and VoiceOver hint) and why that is safe. Right, "Needs you" with "1 of 4 missing" /
  "Nothing missing": Name (the file name), and when the file signs in with a password, User name and Password
  (filled from an inline `<auth-user-pass>`; "Saved in Keychain.") and Code secret: Paste (a secret, an otpauth
  link or a QR image, `CodeSecretInput`, shared with the editor) and Choose image…; a QR image dropped on the
  row or anywhere on the window fills it too. Its live code shows once added. The code secret is required (dashed
  amber field) with a `static-challenge`, optional otherwise. Footer: the first thing missing ("Add the code
  secret to finish."), Cancel (Escape) and Add Profile (Return; off at 38 % until nothing is missing), which runs
  `ProfileStore.commit` and selects the new profile. The two columns stack when the detail is narrow. Accessibility
  identifiers `import.name|username|password|pasteSecret|chooseImage|cancel|add`.
- **Copying and protected codes**: every copied code and password + code goes through `Pasteboard.copySecret`:
  `.currentHostOnly` (no Universal Clipboard), marked `org.nspasteboard.ConcealedType` and `…TransientType`, and
  cleared after `Preferences.clearClipboardAfter` (Settings → "Clear copied code": 30 s, 1 minute (default) or
  2 minutes) unless the pasteboard's change count moved meanwhile. When the TOTP secret is stored encrypted
  ("Confirm with Touch ID": `always`, or `connect` without a saved password), Copy code, Copy password + code, ⌘C,
  the menu bar's copy items and auto-type ask first (`whenUnlocked`); a cancel does nothing, a failure shows an
  alert. A profile that needs input (`needs`) opens a compact sheet on Connect (`CredentialSheet`) asking only those
  fields, with the TOTP pre-filled when available.
- **Context menu** of a sidebar row (`ProfileMenuItems`): Edit…, Copy Code, Copy Password + Code, Share… (export
  `.passtunnel`), Show Log, Pin to Menu Bar, Default Profile, Move to Group, Delete…. An account has Copy User Name and
  Copy Password instead of Copy Password + Code, and no Show Log (Accounts, below).
  Move to Group lists the groups with a checkmark on the current one, New Group… and, for a grouped profile,
  No Group. Names are trimmed, up to 60 characters, with no controls or line breaks. Typing an existing name with
  different case or accents keeps its spelling.
- **Cisco AnyConnect** (user-facing summary; the design is in
  [ARCHITECTURE.md](ARCHITECTURE.md#cisco-anyconnect-backend), the threat model in
  [SECURITY.md](../SECURITY.md#cisco-anyconnect)): a profile has a server (host, port, user group), an
  optional group, an optional pinned server key, the user name, the password and the one-time code. Connect
  signs in first, as the user, with the stored password and code (the code goes as the answer to the server's
  second field unless the Code format joins it to the password), and gives the helper only the session
  cookie that results. The server is trusted by the system's certificate authorities or, when the profile
  has a pin, by that key alone: **Fetch Fingerprint** in the editor and **Trust This Server…** on the failure
  card (see Failures above) are the two ways to set it, both asking first. What it does not do: sign in
  through a web page (SAML / single sign-on), run a host scan (Cisco Secure Desktop, HIP, TNCC; the failure
  card says so), use client certificates or RSA SecurID tokens, or follow the server to
  another host. The tunnel takes the server's address, routes and DNS servers (with Routes and DNS
  on); routes that lie inside a network the Mac is attached to stay local (the log line counts them), and
  when all traffic goes through the tunnel and the server assigns no IPv6 address, IPv6 is blocked. It is
  available on macOS 15.4 and later (next item) and, as `passtunneld`, on Linux with the distribution's
  `openconnect` 9.01 or later ([LINUX.md](LINUX.md#cisco-anyconnect)).
- **Cisco AnyConnect below macOS 15.4** (`AppModel.connectRefusal`, `DisplayStatus.unavailable`; owner decision in
  #2): the app runs on macOS 13, but the bundled openconnect needs 15.4. A Cisco AnyConnect profile is listed with
  "Requires macOS 15.4 or later" in amber and no code; its detail says "Cisco AnyConnect requires macOS 15.4 or
  later." with a card that it can still be shared or deleted, and Connect (also Return, ⌘↩ and the menu bar switch)
  and Edit are disabled. Connecting, editing or creating one is refused with that message before Touch ID, the
  Keychain or the helper is asked anything; none of its secrets is read or unlocked (`profilesWithUsableSecrets`: no
  code in the window, the menu bar or the copy items, Copy Code and Copy Password + Code disabled and refused); an imported one is selected instead of opened in the editor, and scanned
  codes never go to it. The type question of the add view shows Cisco AnyConnect disabled, with the sentence under
  the question, and File → New Cisco AnyConnect Profile… is disabled with the note as its tooltip.
- **Accounts** ([design](ARCHITECTURE.md#code-only-profiles)). Choose File → New Account…, select Account
  when adding a profile or scanning a QR code, or run `passtunnel add NAME --type code`. Enter a user
  name and password, scan or paste a TOTP secret, or do both. Advanced offers None and Generate for the
  one-time code, plus its secret, digits, period and algorithm. Require Touch ID protects both the password
  and the code. The user name remains ordinary profile data. Leave a saved password blank to keep it.
  Select **Remove saved password** and save to delete it from the Keychain.
  An account has no connection, so nothing about it looks connected or disconnected. Its sidebar row has a small
  person mark (`AccountMark`, `fg3`) in the status dot's place and the user name (“Account” without one) instead of a
  status, and the current code on the right when it has one. The detail shows the name, “Account” under it, no status
  line, and two cards in the code cards' columns (`AccountCards`): **Sign-in** (“User name” and “Password”, one row
  each with a small Copy capsule that says “Copied ✓” for a moment; the password is eight bullets and is never read for
  display; a field the account does not keep says “Not saved” and has no button; a hairline between the rows; at the
  bottom “The password is kept in the Keychain.”, or with Require Touch ID “The password is encrypted. Copying it asks
  for Touch ID.”), and the **current code** card as for a VPN, without Copy password + code. Without a TOTP secret
  a **One-time code** card takes the code card's place: “No one-time code”, a hint, and Add code…, which opens the
  editor. An account with a code but no user name or password shows the code card alone. There is no activity card.
  Copy User Name, Copy Password and Copy Code (when it has a code) are in its toolbar ⋯ menu and the row's context
  menu, which leave out Show Log. A saved TOTP secret also adds support for Type Code. The menu bar row has the same
  mark and user name and no switch. Clicking it copies the code when available or opens the account otherwise. There
  is no server, connection setting, Connect button or Server receives card.
  Connection attempts from the CLI or MCP fail with `PTError.codeOnlyProfile` (`invalid_argument`)
  before a confirmation, secret read or helper request.
- **Palo Alto GlobalProtect** (user-facing summary; the design is in
  [ARCHITECTURE.md](ARCHITECTURE.md#palo-alto-globalprotect-backend), the threat model in
  [SECURITY.md](../SECURITY.md#palo-alto-globalprotect)): a profile has a portal (or, with Skip portal, one
  gateway), an optional gateway name, optional pinned keys for the portal and the gateway, the user name, the
  password and the one-time code. Connect signs in first, as the user, to the portal and then to the gateway it
  names (the code goes to whichever asks for it, the second one from the next time window), and gives the helper
  only the session cookie that results. Needs macOS 15.4 or later, and on Linux `openconnect` 9.11 or later
  ([LINUX.md](LINUX.md#palo-alto-globalprotect)). What it does not do: sign in through a web page (SAML / single
  sign-on), send a host information report (HIP; the connection goes on and a notice says access may be limited),
  or use client certificates. The details of the UI follow (#233): offered and refused below macOS 15.4 exactly
  as Cisco AnyConnect (the type question, File → New Palo Alto GlobalProtect Profile…, the detail's
  "Palo Alto GlobalProtect requires macOS 15.4 or later." card). The type was labelled experimental until #314, which
  removed its badge, the "(Experimental)" in menus and the "Report how it works…" links. A connected profile whose
  gateway asked for a host information report shows the notice under the status line (`StatusNoticeRow`,
  `ConnectionManager.notices`, read again only when the log or the activity changes): "The gateway asked for a host information report, which PassTunnel
  does not send. Access may be limited." A Cisco AnyConnect, Palo Alto GlobalProtect or OpenVPN connection made at the server's
  last known address shows "The server’s name could not be found when connecting, so its last known address was used.
  This network’s DNS may not be working." the same way; a failed try there shows, on the `host_not_found` card, which
  address, confirmed when, was tried and what happened (`KnownAddressTry.addressSentences`; the status line says that
  the name was not found). Failures:
  - **Choose a gateway** (`GatewayChoiceCard`, `DisplayStatus.Failure.gatewayRequired`): the portal lists more than
    one gateway and the profile names none (or one it does not list). The portal's labels as Core read them
    (`GatewayChoice`: printable ASCII, 1–64 bytes, at most 32, only those `gateway` takes) under **Choose Gateway**,
    which writes only `gateway` (`ConnectionManager.chooseGateway`), then "This profile uses the gateway “US East”
    now / Connect again to use it." Bound to the portal they came from: none once the profile names another host or
    port or skips the portal. Without readable labels, Show Log and the editor.
  - **Single sign-on required** (`SingleSignOnCard`): the server signs in with SAML in a web page; whether the password
    and code were sent, and "Ask your IT team".
  - **Not a GlobalProtect server** (`ConnectionFailure.detail`, typed by the sign-in, so in any language): "Your
    password and code were not sent." and "Is the server’s address right?" (`MessageCard`).
  - **Server not trusted** for the portal (or the only server) is Cisco AnyConnect's card. For the gateway the portal
    sent the sign-in to (`ConnectionManager.failedGateway`) it names the gateway and offers **Trust This Gateway…**,
    whose sheet (`GatewayTrustSheet`, rules in `GatewayTrust`) shows the gateway and its full pin and, when the profile
    pins no portal key, reads the portal's key at once (`TLSFingerprint.fetchServerKeyPin` for the offer's host and
    port; Try again after a failure) and shows it too: **Trust Both Keys** stays disabled until it is shown, and a key
    read for another offer is dropped. Both keys are saved together (`trustServer(_:portalPin:)`), and the sheet says
    so and disables Trust when the profile's server or pins changed since the failure (`ServerTrustOffer.matches`).
- **A profile of a newer VPN type** (`UnsupportedProfile`: its `type` is not one this version knows) is listed under the
  others with "Needs a newer PassTunnel" in amber (`UnsupportedSidebarRow`). Its detail says so and offers only
  Delete… (so does its context menu); it is not in the menu bar, cannot be edited, shared, made the default or
  connected, and its file is kept as it is.
- **Drag & drop** onto the window: `.ovpn`, `.conf`, `.passtunnel`, or an image containing a QR code (while an import
  is under review, its code secret). A QR code that no profile can take (dropped, or File → Add Code from QR…)
  starts a new profile like "Use a QR image" in the add view (`ScannedCodeTarget`).
- **Opening files** (double-click in Finder, AirDrop, the Dock icon, `open`): `AppDelegate.application(_:open:)`
  hands them to `ImportActions.open` (`OpenedFiles.route`, Core), one file at a time like the import panels, so
  several files import nothing and say so. A `.passtunnel` file is imported exactly like Import Shared Profile…
  (`ImportActions.importShared(at:)`: `ProfileStore.importShare` with all its checks, then the new profile's editor),
  with the main window brought forward; an `.ovpn` or `.conf` goes to the import review (below); anything else is
  refused with a message. Files that start the app wait until launch has finished. Info.plist:
  - the app exports `com.furkanprlk.passtunnel.profile` (`ShareFile.typeIdentifier`, conforms to `public.json`,
    extension `passtunnel`) in `UTExportedTypeDeclarations` and claims it in `CFBundleDocumentTypes` as Viewer with
    `LSHandlerRank` Owner: PassTunnel imports the file and never edits it in place;
  - `.ovpn` is not PassTunnel's format and has no system type (other VPN clients claim the extension): the app
    imports `com.furkanprlk.passtunnel.ovpn` (extension `ovpn`, MIME `application/x-openvpn-profile`, conforms to
    `public.data`, so no text editor becomes its default) in `UTImportedTypeDeclarations`, where an exported
    declaration of another app would win, and claims it as Viewer with `LSHandlerRank` Alternate: PassTunnel is in
    Open With and can be made the default, but does not take over from a VPN client that is installed;
  - `.conf` is claimed by neither a type nor a document: many programs use the extension, and a type would relabel
    every `.conf` file as an OpenVPN configuration and make PassTunnel their handler where nothing else claims them.
    An OpenVPN `.conf` comes in through Open With → Other…, `open -a`, a drop or File → Import .ovpn….

  The save panel of Share… and the import panels use these types (the extensions' dynamic types in an unbundled
  `swift run`).
- No toast (the copy buttons say "Copied ✓", VoiceOver still announces "Code copied"), no window subtitle and no
  onboarding sheet.

## Profile editor (sheet)

About 660 × 700 pt, shared by every window that edits profiles (`ProfileEditorView`, built from the design
system below). Title "Edit “Work”" / "New OpenVPN Profile" / "New FortiGate Profile" / "New Cisco AnyConnect
Profile" (File → New Cisco AnyConnect Profile…, ⌥⌘N). Four hairline cards with the
labels right-aligned in a 150 pt column (they wrap, never truncate), then an **Advanced** disclosure; the cards
scroll above the footer, with a hairline between them when they do not fit. Footer: **Delete Profile…** (red, on
the left, saved profiles only, `editor.delete`: the row menu's confirmation, `profileDeleteConfirmation`, then
the sheet closes and `AppModel.delete` runs), Cancel, Save (Add Profile for a new profile).
1. **First card** (it has no heading; the only "Sign-in" label is under Advanced): name. OpenVPN → Configuration: the file name, under it the first server with its port and
   transport (`OVPNAnalyzer.endpointDescription`: "vpn.example.com:1194 · UDP", "vpn.example.com:1194 +1 more ·
   UDP"; from the `remote` line, else `port` / `rport` / `proto`, else 1194 and UDP), and Choose… / Replace… (an
   inline `<auth-user-pass>` block is removed from the file, `OVPNInliner.strippingCredentials`, and its user name
   and password fill empty fields, saved to the profile and the Keychain on Save). FortiGate (interim, decision
   D-19) → Gateway, Port, Trusted certificate (with "Fetch Fingerprint" that reads the server cert SHA-256 via a
   TLS handshake and asks to confirm), DNS and Routes checkboxes. User name (empty = ask; FortiGate: at most 64
   bytes, openfortivpn's limit, checked inline). Cisco AnyConnect → Server: one field for the address as users get
   it, `https://vpn.example.com[:port][/group]` (`editor.server`; pasted or typed, `https://` optional), which sets
   the host, port and user group as soon as it is one (`AnyConnectServer.parse`, `AnyConnectEditing.applyServer`);
   otherwise one line says what is wrong (another scheme, a user name, a query or fragment, percent escapes, the
   host, the port, the path), never repeating what was typed. Group (`authgroup`, "Server’s default" when empty,
   blanks dropped on save), Server key (`server_cert`, optional, `pin-sha256:…` in small SF Mono, normalized with
   `OpenConnectPin`) with **Fetch Fingerprint**, which reads the key's pin with the same aborted TLS handshake
   (`TLSFingerprint.fetchServerKeyPin`: the SHA-256 of the certificate's SubjectPublicKeyInfo, `ServerKeyPin`) and asks
   "Trust this server’s key?" with the server and the full pin first; DTLS ("Use TLS only (no DTLS)", `tls_only`);
   DNS and Routes as for FortiGate. User name: at most 255 bytes, no control characters, no leading "=". Nothing is
   fetched without the click. A fetched fingerprint (FortiGate's too) is bound to the server it was read from
   (`FingerprintFetch`: type, host, port, user group): editing any of them while the fetch runs ends it, a result for
   another server than the one the profile names is dropped, and the confirmation names the server the key came
   from. Save checks everything again (`checkAnyConnectFields` in `ProfileStore.save`). Palo Alto GlobalProtect →
   Server (`[https://]host[:port]`, `GlobalProtectEditing`: a path such as `/global-protect/…` is refused with its own
   line; the portal's address, or the gateway's with Skip portal), Gateway (`gateway`, "Portal’s choice" when empty;
   after a failure for want of one, **Portal’s Gateways** beside it lists the portal's labels while the profile names
   that portal; disabled with Skip portal), Portal ("Skip the portal and sign in to the gateway directly",
   `skip_portal`), Portal key (`server_cert`, "Server key" with Skip portal) with Fetch Fingerprint, Gateway key
   (`gateway_server_cert`, no fetch: the editor does not know the gateway's host; "Trust This Gateway…" sets it, and
   with only it set an amber line says the portal must then present that key too), ESP ("Use TLS only (no ESP)",
   `tls_only`), DNS and Routes; `checkGlobalProtectFields` on save. Password: one secure field when it is kept in the Keychain (no
   confirm field; placeholder "Saved in Keychain" when one is saved, and empty keeps it), else the words for "Ask
   each time" or "None — certificate only".
   Client certificate (`CertificateRows`, `CertificateInput`; FortiGate, Cisco AnyConnect and Palo Alto GlobalProtect,
   optional; OpenVPN's is in its configuration): "None" with **Choose…** (`editor.certificate.choose`), else who it is
   issued to and "Valid until 3 Oct 2027" (amber from 30 days before, red once expired) with **Remove** and
   **Replace…**. A chosen .p12, .pfx or PEM file is tried without a passphrase first; a locked one adds the Passphrase
   row with **Unlock**, a PEM file without a key the Private key row. `ClientCertificate.load` checks it off the main
   thread; a wrong passphrase, a key that does not belong to it, an expired certificate and an unusable file show under
   the field they are about. Save (or Return in the field) opens it too. Remove marks the saved one, with **Undo**.
   Nothing is stored before Save, which writes it together with the other new secrets; the passphrase is never stored.
   With "Confirm with Touch ID" it is encrypted like them, so its name and end show only once unlocked (Show in the
   One-time code card). GlobalProtect adds that gateways asking for it again while the tunnel is set up are not supported.
2. **One-time code** (the hero card): with a secret, "Secret added · 6 digits · 30 s" (the issuer · account of a
   scanned link under it) and the live code with a small countdown ring, so the user can compare it with their
   phone; an encrypted saved secret shows "••• •••" with **Show** (`editor.revealCode`) instead. Without one, what
   the profile does instead (Generate without a secret yet, Ask each time, None). **Scan QR on screen** (below),
   **Choose image…** and **Paste secret** (from the clipboard: a secret in Base32 or hex or an `otpauth://` link as
   text, an image, or an image file), or an image dropped on the card; QR codes are read with Vision
   `VNDetectBarcodesRequest`, and an `otpauth://` link also sets digits, period and algorithm (HOTP and
   `otpauth-migration://` links are refused). Adding a secret selects Generate. The three buttons wrap onto two
   rows when they do not fit. Certificate-only profiles say they use no code.

   **Scan QR on screen** (`editor.scanScreen`, macOS 14 and later; hidden on macOS 13, decision D-20;
   `ScreenQRScanner`): the system's content picker (`SCContentSharingPicker`, a single window or a single display,
   PassTunnel's own windows left out) asks which window shows the QR code, for example the browser page of the
   authenticator setup ("Choose the window or screen that shows the QR code." under the buttons meanwhile). What
   the user picks is captured once with `SCScreenshotManager` at full resolution, which needs no Screen Recording
   permission, and read like an image (`QRDecoder`); the picture stays in memory and is never written anywhere.
   Cancelling the picker changes nothing. Only when the picker does not start or macOS refuses to capture the pick
   does the sheet explain "Scan your screens instead?" (one picture of each display needs Screen Recording
   permission, which macOS asks for the first time; the pictures stay in memory); Scan Screens then asks macOS
   for the permission (`CGRequestScreenCaptureAccess`) and, once allowed, captures every display without
   PassTunnel's windows and takes the first `otpauth://` link found (`QRDecoder.otpAuth(inAny:)`). Without the
   permission it says where to allow it. Nothing found: "No QR code was found on the screen. Make sure the whole
   code is visible, then scan again."
3. **Code format** (when a code is used): one popup, Append, Prepend, password:code, password,code, Custom
   template (a monospaced field validated with `OTPComposer.validate`; for Cisco AnyConnect also one line of at most
   4,095 bytes) and Sent separately (Cisco AnyConnect's default: the answer to the server's next prompt; `otpDelivery`
   `.separate`: the OpenVPN static challenge or the FortiGate OTP field; the template is kept for switching back).
   **Server receives**: what the sign-in sends, from `OTPComposer.parts` and the profile's real user name: the
   password always as eight bullets (the editor never has it to show), the live code, or example digits dimmed when
   the code is asked or locked; a code sent separately goes on a second line. Hidden while a custom template is
   invalid.
4. **Switches**: "Require Touch ID before connecting" ("Require your Mac password before connecting" on a Mac
   without Touch ID, `ConfirmationWording.hasTouchID`, where `LAContext.biometryType == .none`; `editor.requireAuth`),
   shown only when the profile uses a stored secret (`usesStoredSecrets`), disabled with a footnote on a Mac
   without a Secure Enclave. On is `requireAuth` `always`, off is `off` (decision D-4). A profile at `connect`
   (still set with `passtunnel set ID require_auth=connect`) shows as on with a footnote: showing codes does not
   ask, or, without a saved password, that the TOTP secret is encrypted and showing the code asks too; switching it
   off and on makes it `always`. "Connect at login" (`connectAtLogin`, `editor.connectAtLogin`; see Launch at
   login), with a footnote while it is on and PassTunnel itself does not open at login ("Turn on “Open at login, in the menu
   bar” in Settings → General.", from `LoginItem.status`), else when connecting asks first (not `unattended`, or a
   protected secret): a notification at login offers the connection then. "Reconnect automatically if the link
   drops" (`autoReconnect`), disabled with the reason when the profile is not `unattended`.

**Advanced** (closed when the sheet opens; Save opens it when the first problem is there), in three cards:
Sign-in (One-time code for an account) — type (read-only after creation; a menu of the five, Account
last, Cisco AnyConnect and Palo Alto GlobalProtect disabled with their note below macOS
15.4), Password: Save in Keychain / Ask each time / None — certificate only
(OpenVPN only), One-time code: None / Generate / Ask each time, and for Generate the Secret field (a secret or an
`otpauth://` link, typed or pasted; its errors show under it), digits, period, algorithm. Connection — the
configuration file and its import date with Reveal in Finder (saved OpenVPN profiles), session limit and health
check host with "Test". OpenVPN also offers "Add the routes the server sends" (on by default), "Through the VPN"
and "Outside the VPN". Enter one address, network or host name per line, up to 100 per list. The outside list uses
the Mac's ordinary gateway for IPv4 destinations. Host names resolve at connect time. Turning off server routes
also drops pushed DNS options. Routes already in the imported configuration still apply. Menu bar — icon picker
(SF Symbols grid ~24 curated), badge letter, menu-bar style (letter / icon / both) with live preview,
"Always show in the menu bar" (pin).

Errors show in red under their field; Save scrolls to the first one and focuses it. Save of an existing profile
first runs `vault.applyProtection(from: original, to: edited)`: turning the protection on encrypts without a
prompt; lowering it asks (a cancel keeps the sheet open, nothing saved). New and changed secrets are written with
`vault.store` (encrypted when protected), only on Save.

Save of an existing profile writes only the fields changed in the sheet (`ProfileMerge`: diff against the
profile as it was when the sheet opened, applied with `ProfileStore.update`), so changes made meanwhile by
the CLI, reordering or a connect are kept.

## Auto-type (optional, off by default)

Preferences → "Type the code for me": a global hotkey (default ⌃⌥C) types the current code of the
default (or chosen) profile into the focused field using `CGEvent` keyboard events. An encrypted TOTP
secret asks first; typing starts 0.4 s after the prompt closes so the focus is back in the field. Requires
Accessibility permission — request it only when the user enables the feature, with an explanation and a
button to open the right System Settings pane. Also a menu-bar action "Type code".

## Menu bar (`MenuBarExtra`, `.window` style)

The menu bar item (decision D-23) is a status item and a panel under it (`MenuBar/MenuBarPanel.swift`,
`.menuBarExtraStyle(.window)`):
- Status item: a colored badge only for a profile that needs attention (`MenuBarLabel`, `MenuBarIcon`,
  `MenuBarProfiles.attention` in Core): connecting or connected with a problem (the connecting color), connected, or
  dropped and not seen yet (the disconnected color with the red dot), in the chosen palette (Settings → Menu bar). A
  profile that is merely disconnected has none, pinned or not; it stays in the panel. There is no lock symbol. While
  no profile needs attention the shield stands in (`MenuBarIcon.shield`, a monochrome 16 pt template image).
  VoiceOver: "PassTunnel, 2 connected" ("PassTunnel, not connected"), with ", a connection dropped" while a drop has
  not been seen (`droppedUnseen`); the dot goes when the panel closes or the main window opens.
- Profiles listed (`AppModel.panelProfiles`, `MenuBarProfiles` in Core): those pinned to the menu bar ("Pin to Menu
  Bar" in the context menu and the ⋯ menu, "Always show in the menu bar" in the editor), plus any that is connecting,
  connected, reconnecting or dropped and not seen yet; while none is pinned, all of them. A profile switched off in
  the panel stays listed until the panel closes. The panel also includes the copy target, even when unpinned.
- Panel, 330 pt wide, on the system's window material: header "PassTunnel · 2 connected" (just "PassTunnel" while
  nothing is connected); one row per listed profile (at least 44 pt): 8 pt dot, name and the short `DisplayStatus` in its
  color — for a connected profile followed by the tunnel's bytes sent and received,
  "Connected · 2 min · ↑ 276 KB ↓ 481 KB" (`TunnelTraffic`, monospaced digits, read from the tunnel interface once a
  second while the panel is open; VoiceOver "sent 276 KB, received 481 KB") —
  the code in SF Mono 13 ("••• •••" while locked or hidden; `hideCodes` is never revealed here) and, for VPNs, a switch,
  on while the profile is connected, connecting or reconnecting (turning it off disconnects or cancels). A profile
  this Mac cannot connect (Cisco AnyConnect below macOS 15.4) shows its note, no code and a dimmed switch that
  beeps. More than four rows scroll. The footer offers "Open PassTunnel", "Settings… ⌘," and "Quit ⌘Q".
  Without profiles the panel shows "No VPN profiles yet" and "Add a VPN…".
- `AppModel.copyTarget` uses `CopyTarget` to choose among all profiles with a code. It prefers the default,
  then the one that sent a code most recently (`ConnectionManager.lastCodeSent` from `.last-otp`), then the
  first with a code. Only the target shows shortcuts and, when auto-type is on, "Type code" (decision D-10,
  typed 0.3 s after the panel closes into the field that had focus).
  When an account is the target, its actions are one line: "Copy" in `fg3`, then "User name", "Password" (for the
  fields it keeps) and "Code ⌘C"; with auto-type, "Type code" follows a little apart, or goes under them when the line
  is too short. VoiceOver and the tooltips say "Copy user name for Mail". Other accounts show no actions. Clicking an account row copies its code or, if it has none,
  opens the account in the main window. VPNs with a code show copy buttons when connected or selected as
  the target. They offer "Copy code" and, when available, "Copy password + code" (⌘C and ⇧⌘C on the target).
- A switch leaves the panel open; a profile that needs input opens the credential sheet in the main window, and
  Touch ID asks as it does from the window. Every other item closes the panel first, through the status item's
  button (SwiftUI's `toggleWindow:`) as a click on the shield does: closing the window itself would leave SwiftUI
  taking the panel for open.
- Keyboard (decision D-8): a window-style extra has none of a menu's, so a local event monitor handles the keys while
  the panel is the key window. ↑ and ↓ move between the rows and items (Tab too), Return or Space uses the focused
  one, Escape closes the panel, and ⌘C, ⇧⌘C, ⌘, and ⌘Q run their items whatever has the focus (a shortcut whose item
  is not offered beeps instead of reaching the main menu). Focus shows the system focus ring. VoiceOver presents
  VPN rows as switches named "Connect Work" or "Disconnect Work" with the status and code as hints.
  Account rows and actions are buttons.

## Notifications (`Notifier`)

`ConnectionManager` never posts notifications: it sends `ConnectionEvent`s, and `ConnectionNotice.forEvent`
(Core, unit-tested) picks the notification for each one, or none when a setting turns it off. `Notifier`
posts it; authorization is asked the first time one is needed. A click shows the profile in the main
window unless noted.
- `dropped` while an automatic reconnect follows: "Acme VPN dropped" / "Reconnecting with a fresh code…"
  ("Reconnecting…" for a profile without a TOTP secret), with a **Stop** action
  (`AppModel.stopReconnecting`): it ends the reconnect, an attempt under way included, like Cancel
  Connecting (a user disconnect); on an older notification whose reconnect is over it does nothing.
- `dropped` without a reconnect: "Acme VPN dropped" / "It will not reconnect automatically.", Connect action.
- `reconnected` (after a drop, after wake, or the forced reconnect of a health outage): "Connected to
  Acme VPN" (below).
- `reconnectFailed`: "Could not reconnect Acme VPN" / the reason, Connect action.
- These four follow **Notify when a connection drops** (`notifyOnDrop`). `unreachable` / `reachableAgain` ("Acme VPN
  is not responding" / "… is responding again") follow **Health check failures** (`notifyHealth`);
  `sessionEnding` ("Acme VPN session is ending" / "The session limit is reached in 10 minutes.") follows
  **Session limit** (`sessionNotifyMin` > 0). `droppedWhileAsleep` and `destinationChanged` (wording under
  ConnectionManager) are always shown, as they replace the automatic reconnect the user turned on.
- Connect at login (`ConnectionNotice.offeredAtLogin` and `notConnectedAtLogin`, wording under Launch at login)
  are always shown: the user turned the switch on.

"Connected to Acme VPN" / "10.8.0.6 · vpn.example.com" (`ConnectionNotice.connected`: the tunnel address,
then the server as the confirmation prompt names it, `ProfileDestination.host`, e.g. "vpn.example.com +1
more"; unknown parts are left out). Shown for connects PassTunnel makes on its own (the reconnects above and
connect at login) and, for a connect the user starts in the app (main window, menu bar, shortcut, notification),
only when the main window is not visible: closed, minimized, hidden, on another Space or covered by other windows
(`NSWindow.occlusionState`), since the window shows the result otherwise (`ConnectionNotice.announcesConnect`).
Connects started by the CLI or an MCP client get none. The same visibility rule gives "Could not connect
Acme VPN" / the error for a failed connect the user started (`AppModel.handleConnectError`).

Not about one connection: "The helper needs an update" (once, while sessions keep an outdated helper from
updating, `HelperAutoUpdate`) and "Allow PassTunnel to type codes" (auto-type without Accessibility permission).

A Connect that waits for the helper (only with "Install and repair the helper automatically" on, see Settings →
Helper) says so in an alert when the main window is visible, else in a notification: "Turn on the helper to
connect" / "Turn on PassTunnel in System Settings → General → Login Items. Acme VPN connects if you do within 5
minutes." (the alert with Open Login Items… and Cancel Connecting); "The helper could not be installed" / the error
macOS gave (the alert with Open Helper Settings). The connect starts once the helper is enabled and answers with this
copy's build, while the app runs; when the profile asks for something, the main window comes up for the credential
sheet first. After 5 minutes without that: "Acme VPN was not connected" / what it still waited for
(`HelperPendingConnect.waitingFor`): "The helper was not turned on within 5 minutes. Turn on PassTunnel in System
Settings → General → Login Items, then connect again.", or, with Open Helper Settings, "The helper is not installed.
Install it in Settings → Helper, then connect again.", "The helper needs an update. Update it in Settings → Helper,
then connect again." or "The helper does not answer. Repair it in Settings → Helper, then connect again."

## Settings (`Settings` scene, tabs)

Four tabs (decision D-12): General, Shortcuts, Helper and Updates.

- **General** (`Settings/GeneralSettings.swift`): one scrolling page of cards in the design system's style (an
  uppercase label over a hairline card of 44 pt rows, the monochrome switch at the trailing edge, a note under the
  card):
  - **General**: "Open at login, in the menu bar" (`SMAppService.mainApp`, see Launch at login; under it the
    Login Items approval with Open Login Items…, or why it is not available), "Show the Dock icon" (`showInDock`),
    "Hide codes until clicked" (`hideCodes`, see Main window), "Clear copied code" after 30 seconds / 1 minute /
    2 minutes (`clearClipboardAfter`, default 1 minute, `settings.clearClipboard`; only if the clipboard still holds
    what PassTunnel copied).
  - **Connection**: "Wait for a fresh code" / "If the current code has 5 s or less left" (`waitForFreshCode`,
    default on, `settings.waitForFreshCode`; a code already sent is never sent again, whatever the setting) and
    "Notify when a connection drops" (`notifyOnDrop`, the drop and the reconnect after it; see Notifications).
  - **Notifications**: "Health check failures" (`notifyHealth`), "Session limit" (`sessionNotifyMin`, with the
    minutes before), Open Notification Settings….
  - **Security**: "Ask again after" 1 / 5 / 15 minutes (`authReuseMinutes`, `settings.authReuse`): how long one
    confirmation unlocks a profile.
  - **Menu bar**: badge palette (pastel / vivid / soft / candy / earth — the status item's colors for connected /
    connecting / dropped) with a preview.
  - **Other**: appearance (system / light / dark), the command-line tool (Install… / Reinstall, see CLI).
  - Footer (what the About tab had): Licenses (the bundled tools' licenses, the sheet of Helper → Show
    Licenses…), Privacy policy (the website's privacy page, `https://passtunnel.github.io/privacy/`, `AppInfo.privacyURL`),
    Source code (the GitHub repository), and the version.

  The window shows 600 pt of the page and scrolls; the `settings-general` render shows all of it.
- **Shortcuts**: enable global hotkeys (default off): ⌃⌥V connect/disconnect default profile,
  ⌃⌥C type/copy code.
- **Helper**: status (enabled / needs approval / not installed / needs an update / updating / installing /
  not responding / repairing) with Install / Update / Repair / Open Login Items / Remove;
  bundled tool versions; "Show licenses" (Resources/licenses). "Installed and running" only once the helper
  answered (`AppModel.helperAnswered`); until then "Installed" / "Checking that the helper answers…". A helper
  macOS lists as enabled that does not answer (`HelperAnswerWatch`: 3 questions in a row without any answer, a
  `HelperClient` timeout or a refused connection, the first and the last at least 30 s apart; any reply, even one
  followed by a failed question, starts over) shows "Not responding" / "macOS lists the helper as turned on, but it
  does not answer. Repair it to connect; active connections stop." (before "Needs an update": a helper that stopped
  answering is shown as such, with the Repair button, also when it was last seen outdated) with **Repair Helper**
  (`helper.repair`): `AppModel.updateHelper(repair:)`, the same unregister and register as Update Helper
  ("Repairing…" / "Installing the helper again from this copy of PassTunnel. Active connections stop."; a failure
  shows macOS's error under the status until the status changes or an install starts). The click is the
  confirmation for a helper never seen or last seen as this build or an older one; one last seen as newer gets the
  downgrade warning below, one last seen as not comparable "Replace the PassTunnel helper?" (Update Helper and the
  `update` hand-off fall back to the last answer too when the helper does not answer now). The helper is asked on every refresh until it
  answered, and again after a connect failed with a timeout or a refused connection (until then the last state
  stays shown); once it is "Not responding", refreshes ask only every 60 s (`retryInterval`), while opening this
  tab, a Connect, an install or a repair ask at once. This holds whatever the switch below says. While Install
  Helper or the automatic install runs: "Installing…" / "Registering the helper with macOS. macOS asks you to
  approve it once."; a failed install's error stays until the status changes. While a connect waits for the
  approval, the status line names the profile ("… Acme VPN connects if you do within 5 minutes.") and Cancel
  Connecting (`helper.cancelConnect`) drops it.
  Under the buttons, the switch "Install and repair the helper automatically" (`autoInstallHelper` in
  `config.json`, key `auto_install_helper`, default **off**, `helper.autoInstall`) with "PassTunnel installs a
  missing helper on the first run or when you connect. If the helper does not answer when PassTunnel opens or when
  you connect, it installs it again once, while no VPN is connected and unless the helper is from a newer or
  different build. macOS still asks you to approve it in Login Items. Only a copy in the Applications folder does
  this."
  (see "Automatic install and repair" below). Turning it on acts at once on the state as it is (a missing helper is
  installed; Login Items open when macOS asks for the approval) and clears `helperRemoved`; turning it off drops a
  connect waiting for the approval. The automatic update after an app update (`HelperAutoUpdate`) does not depend
  on it. "Needs an update" covers any helper
  that is not this copy's (`AppModel.helperRelation`, from `HelperClient.relation()`); for a newer
  helper the status line says it belongs to a newer version of PassTunnel. The Update Helper click is
  the confirmation, except that replacing a newer helper (relation asked fresh) first shows "Replace
  the helper with an older version?" (Install Older Helper, destructive). A request from
  `passtunnel helper install|uninstall` (`HelperSettings.runPendingAction`) opens this tab; when it
  shows a confirmation for it, it tells the waiting CLI (`asking`), and cancelling that confirmation
  (or leaving the tab, or a newer request replacing it) tells it `declined`; a copy outside `/Applications` shows "Open
  PassTunnel from the Applications folder to install or update the helper from the command line." and
  tells it `refused` (see CLI).
- **Updates**: Sparkle 2 (`AppUpdater`, `SPUStandardUpdaterController`): "Check for updates
  automatically" (Sparkle's own setting, default on via `SUEnableAutomaticChecks`; Sparkle checks once
  a day), current version, last check date, **Check Now**; the app menu has "Check for Updates…".
  `SUAutomaticallyUpdate` is false: an update is installed when the user clicks Install. Feed:
  `https://github.com/<GITHUB_REPO>/releases/latest/download/appcast.xml` (`SUFeedURL`, stamped by
  build-app.sh from scripts/release.env); the feed and the archives are signed with EdDSA
  (`SUPublicEDKey`), and `SURequireSignedFeed` + `SUVerifyUpdateBeforeExtraction` make Sparkle refuse
  an unsigned feed and check an archive before unpacking it. The app is not
  sandboxed, so Sparkle's installer launcher XPC service is off (`SUEnableInstallerLauncherService`
  false). The updater starts in `PassTunnelApp.init` only, so the CLI and the screenshot renderer
  never start it (`passtunnel update` has an updater of its own, see [CLI](#passtunnel-update)); unbundled runs show the tab disabled. A scheduled update in the menu-bar-only state
  switches to a regular app (Dock icon) without taking focus. Releases: docs/RELEASING.md.

`Preferences` (Core) gets: `badgePalette` (string enum above), `appearance` (system/light/dark),
`hideCodes`, `clearClipboardAfter` (seconds: 30, 60 or 120; others → 60),
`waitForFreshCode`, `showInDock`, `notifyOnDrop`, `notifyHealth`, `sessionNotifyMin`, `hotkeys`,
`autoType`, `defaultProfile`, `authReuseMinutes`, `autoInstallHelper` (default off) and `helperRemoved` (written
only while set). `showLock` (a lock symbol in the menu bar of earlier versions) is
no longer read; a stored value is ignored and dropped on the next save.

### Automatic install and repair of the helper

Off unless the user turns on "Install and repair the helper automatically" (Settings → Helper, or the first-run
card). While it is off, the helper is installed and repaired only with the buttons, and a Connect without a ready
helper shows "The helper is not ready" with Open Helper Settings, as always. With it on, `HelperAutoInstall` (Core,
unit-tested; `AppModel` gathers the situation and runs the action) decides, only for a bundled copy in
`/Applications`, and never for a helper the user removed (`helperRemoved`, set by Settings → Helper → Remove, or
`passtunnel helper uninstall` carried out there, before it unregisters, and restored when the unregister fails;
cleared when the user installs it by hand or turns the switch on). `AppModel.removeHelper` refuses while an install,
update or repair runs ("The helper is being installed or replaced. Remove it when that has finished."), and none of
them starts while it unregisters, so nothing registers the removed helper again in between:
- a missing helper (`.notRegistered`, or `.notFound`, which macOS 27.0.1 reported for a helper that was never
  registered) is registered on the first-run screen while it is the frontmost window, when the switch is turned
  on, and on a Connect the user pressed in the app (main window, menu bar, the ⌃⌥V shortcut, a notification's
  Connect action: every caller of `AppModel.connect`), never on a status refresh;
- a helper waiting for the approval (never approved, or switched off in Login Items) is never registered again;
  a Connect then only waits and offers Login Items;
- a helper that is enabled but does not answer (`HelperAnswerWatch`, see Settings → Helper) is registered again
  (`HelperInstaller.update`) while no PassTunnel session is active (`HelperSessions`, as for `HelperAutoUpdate`;
  the process list is read only while a repair can still be decided), and only when it never answered or last
  answered as this copy's build or an older one (`HelperAutoInstall.mayRepair`): one last seen as newer or not
  comparable is left to Repair Helper, which asks first (the downgrade warning for a newer one, "Replace the
  PassTunnel helper?" for a not comparable one);
- at most one automatic registration and one automatic repair per launch; a failure is shown with macOS's error
  and left to the buttons.

After an automatic registration macOS usually waits for the approval. Login Items open on their own at most once
per launch, only right after the user acted in PassTunnel (the Connect, the switch, the first-run screen in front),
and only while the switch is still on when macOS has registered it; otherwise the alert, the card and Settings →
Helper offer Open Login Items…. The Connect that installed the helper, or one pressed while the approval is
pending, waits (`HelperPendingConnect`, Core, unit-tested) while the app runs and starts by itself once the helper is
enabled and answers with this copy's build: dropped after 5 minutes (with "Acme VPN was not connected" and what it
still waited for, see Notifications), with Cancel Connecting, when the user disconnects or deletes that profile,
connects another one (which then waits instead), removes the helper, or turns the switch off. The credential sheet
and Touch ID come when it starts (the main window comes up first for a sheet), so nothing typed is held while it
waits. Unattended connects (connect at login, the CLI, MCP clients) never
install, wait or open System Settings: they fail as before.

### Login Items guide

macOS cannot be told to scroll to or highlight a row in Login Items, so whenever PassTunnel opens Login Items for
the helper (`AppModel.openLoginItemsForHelper`, the one entry point: Open Login Items… on the first-run card, in
Settings → Helper and in the "Turn on the helper to connect" alert, a `passtunnel helper install` hand-off, after
Install Helper, Update Helper and Repair Helper, and the automatic install) it also shows a guide of its own
(`Views/LoginItemsGuidePanel.swift`): a 300 pt floating panel, "Turn on the switch next to PassTunnel", what to look
for, the row as Login Items lists it (the app icon, "PassTunnel", a switch drawn on in the accent color with a thin
ring around it; VoiceOver: "Example: PassTunnel, with its switch turned on") and "This closes by itself once the helper
is on.", with a close button (`loginItemsGuide.close`). The one-line texts and buttons stay as they are.

- **Where the row is.** The heading above the background items changed between macOS versions ("Background App
  Activity" on macOS 27, read from the pane on 27.2, where the pane is "Login Items & Extensions"; "Allow in the
  Background" on earlier versions). `LoginItemsPane` (Core) reads it from System Settings' own strings
  (`/System/Library/ExtensionKit/Extensions/LoginItems.appex`, `Localizable.loctable`, else
  `<language>.lproj/Localizable.strings`), in the system's language (`AppleLanguages` of the global domain in every
  layer, `CFPreferencesCopyAppValue` with `kCFPreferencesAnyApplication`, not the app's own language; English when
  the pane has no strings for it): "Under “Background App Activity”, find this row and turn its switch on:". The
  heading is set apart from the sentence with Unicode directional isolates (U+2068 … U+2069,
  `LoginItemsPane.isolated`), so a right-to-left heading in a left-to-right sentence (or the other way round) keeps
  its place. When the running system has none of
  the known headings in that language, the panel says what is true on every version: "In the list of apps that can
  run in the background, find this row and turn its switch on:". It never names the pane or the section otherwise.
- **When it shows** (`LoginItemsGuide`, Core, unit-tested). Only when the helper waits for the approval
  (`.requiresApproval`; Open Login Items… for an enabled helper shows nothing), and only while System Settings
  (`com.apple.systempreferences`) is the frontmost app: it hides while another app (PassTunnel included) is in
  front and comes back with System Settings. PassTunnel does not read what System Settings shows, so while the guide
  runs it also shows over any other pane the user goes to there. It ends once the helper is no longer waiting (turned on, or removed),
  when the user removed it (`helperRemoved`), when System Settings quits after it was seen running, after 5 minutes,
  on its close button and when PassTunnel quits. Each Open Login Items… starts it again with a fresh 5 minutes.
  While it runs and System Settings is in front, the helper's status is read every second (with 0.2 s timer
  tolerance), so it goes as soon as the switch is on.
- **The panel.** A borderless non-activating `NSPanel` at the floating level: it never becomes key (System
  Settings keeps the keyboard), never activates PassTunnel, stays above System Settings, joins every Space and
  full-screen windows, takes the first click (close, drag), and never counts for the Dock icon (menu-bar-only mode
  is unchanged). It is placed on the screen with the pointer, centered vertically, at the left edge, or at the right
  edge when the system's language is written right to left (System Settings then mirrors its layout and lists the
  switches on the left; `LoginItemsGuide.edge`): the edge away from the switches and from the notifications at the
  top right. Where System Settings' window is is not known, so on a small screen, or when the user moved System
  Settings toward that edge, the panel can overlap its window, the switches included; the user can then drag it
  away by its background. Glass as the menu bar panel
  (the system's material before macOS 26), the window's shadow, tokens with their dark and Increase Contrast
  values. It fades in (0.2 s) unless Reduce Motion is on, and VoiceOver announces "In System Settings, under
  “Background App Activity”, turn on the switch next to PassTunnel." (or the same without the heading) once per
  start, without moving the focus.
- **No permission.** Nothing in System Settings is read, scripted or clicked: no Accessibility, Automation or
  Screen Recording. The frontmost and running apps come from `NSWorkspace`/`NSRunningApplication`, the heading
  from a system file. System Settings' window is not looked up (that would need the window list), which is why
  the panel is placed by screen.
- The launch-at-login approval (`LoginItem`, Settings → General) does not use the guide: that is the app itself
  (`SMAppService.mainApp`), not the helper daemon, and where its row appears was not checked, so the guide could
  point at the wrong list.

## Launch at login

`LoginItem` (Core) wraps `SMAppService.mainApp` (status: enabled / needs approval / disabled / unavailable).
Never registered without the user's choice: the main window asks "Open PassTunnel at login?" after the first
profile (see Main window) and Settings → General has the toggle. A login launch (`keyAELaunchedAsLogInItem`)
or a launch with `--background` starts in the menu bar only.

**Connect at login** (per profile, `Profile.connectAtLogin`, default off; the editor's switch or `passtunnel set ID
connect_at_login=true`; left out of share files): only a login launch runs it (`AppModel.connectAtLogin` →
`LoginConnector`, Core), never a manual launch. It first waits, at most 90 s (`LoginConnector.readinessTimeout`),
until the helper is ready (enabled, answering with this copy's build, not being updated: an automatic helper
update after an app update runs first) and the Mac is online (`ConnectionManager.networkStatus`, from
`NWPathMonitor`; nothing is contacted). Then it goes through the profiles with the switch in the sidebar order (`order`, then name), each read
again from disk (one switched off or deleted meanwhile is skipped):
- connected or connecting already (a session the helper kept running, or another process's): left alone;
- `unattended` and no protected secret it uses (`vault.requiresConfirmation` false): connected with
  `ConnectionManager.connect(interactive: false)`, one after the other, then "Connected to Acme VPN" (an automatic
  connect, see Notifications). That connect never asks: a secret that turns out to need a confirmation gives
  `confirmationRequired`, and the profile is offered as below;
- anything that would ask (Touch ID or the Mac password, or a user name, password or code): never a prompt at
  login, the notification "“Acme VPN” is set to connect at login" / "Click to connect." instead (Connect action,
  and a click connects too, like `droppedWhileAsleep`; a profile that asks for something then opens the credential
  sheet in the main window);
- a failed connect, or nothing ready in time: "Could not connect “Acme VPN” at login" / the error, "The PassTunnel
  helper is not ready." or "This Mac is offline." (Connect action; a click shows the profile).

## CLI (`passtunnel`)

Parity with the app; output in the user's language. Every command with a result takes `--json`
([CLI-JSON.md](CLI-JSON.md) describes each object, the error object and the exit codes).
```
passtunnel                                   status of all profiles (= status)
passtunnel status [ID]
passtunnel connect|disconnect|toggle [ID]    ID default: default profile; asks on TTY for `needs`
passtunnel disconnect --all
passtunnel connect [ID] --force              even if another VPN already takes all traffic
                                             (a warning, on stderr, when a connected profile's tunnel claims
                                             the same routes or DNS names; the connect goes ahead)
passtunnel connect|disconnect … --wait [--timeout S]   bound the wait (default 60 s; --timeout implies --wait)
passtunnel code [ID] [-c|--copy]             live code + seconds left
passtunnel list / show ID / set ID key=value…   (including group=Work or group= to clear)
passtunnel add NAME --type openvpn|forti|anyconnect|globalprotect|code [--server URL] / import FILE [--name N] / export ID [-o FILE] / rm ID
passtunnel secret ID password|totp           reads from TTY (no echo) or stdin; totp accepts base32 or otpauth://
passtunnel secret-store [STORE]              Linux only: the secret store in use; STORE sets it (below)
passtunnel default ID / pin ID / unpin ID
passtunnel log ID [-f] [-n N] [--activity]   --activity: the activity log, worded (no code digits)
passtunnel route TARGET [--json]             route, interface and VPN profile for an address, network or host name
passtunnel diagnose [--check-clock]          installation, helper, VPN tools, each profile's problems, last clock
                                             measurement and last known server address; --check-clock also asks the time server
passtunnel helper status|install|uninstall
passtunnel mcp [--allow-connect]             MCP server on stdio (below)
passtunnel completion zsh|bash|fish
passtunnel update [--check] [--yes]          look for a new version and install it; --check only looks (below)
passtunnel version
passtunnel debug drop ID                     debug builds only: test hook, not in help or completion (see below)
```

For OpenVPN, `set ID --vpn-route 10.0.0.0/8 --vpn-route 2001:db8::/32 --bypass-route 203.0.113.10`
replaces each list whose flag is given. Use `vpn_routes=` or `bypass_routes=` to clear a list.
`show ID` shows both lists and `set_routes`.

Options for every command, anywhere before `--` (`CLIOptions`, `CLIInvocation.parse`): `--no-input`
(or `PASSTUNNEL_NO_INPUT=1`) never reads stdin or asks on the terminal — `connect` of a profile with
`needs`, `secret`, and `rm` without `--yes` fail with `input_required` (`rm` without `--yes` also
when stdin is not a terminal); `--no-auth-prompt` makes the
CLI's `ConnectionManager` use `PromptlessAuthenticator`, so anything that would show Touch ID fails
with `auth_unavailable`.

On macOS, starting a VPN connection from the CLI or MCP opens PassTunnel in the menu bar if it is
closed. To skip this, set `PASSTUNNEL_NO_APP=1` for either or pass `--no-app` to CLI `connect` or `toggle`.

A first word that is no command is a usage error (exit 2, stderr): `passtunnel: unknown command
'conect'`, `Did you mean 'connect'?` when one is within two edits, and a hint to run `passtunnel help`.
It is recognized as CLI mode (`PassTunnelCLI.isInvocation`, `CLICommand.looksLikeSubcommand`) when
argv[0] is `passtunnel` or the first argument is a lowercase word that is not an existing file; the
app's own launches (no arguments, `--background`, `-psn_…`, `-NS…`/`-Apple…` pairs, paths and file
names) still open the GUI.

Exit codes (`AutomationExit`, `AutomationErrorCode.exitCode`): 0 ok, 1 other error, 2 usage /
invalid argument, 3 not found or (`status ID`) not connected, 4 confirmation or input cancelled or
not possible, 5 helper missing, unapproved, outdated or not answering (also `helper status`), 6
connect failed (incl. server unreachable, host not found, other VPN, destination changed, credentials
rejected or missing), 7 timeout, 8 `update --check` found a newer version, 9 an update failed or cannot be
installed from here, 130 interrupted. With `--json`, a failure prints
`{"error":{"code","message"}}` on stdout (usage errors too, `CLICommand.requestsJSON`); a failed connect
adds `failure` (`ConnectFailedError`, thrown by `AutomationService.connect` around the error with
`ConnectionManager.failures[id]`). The human output adds the failure's facts after the message
(`ConnectionFailure.details`: "The server answered: AUTH_FAILED. The code was sent with 22 s left. Not
retried, to avoid a lockout.").

`--wait` / `--timeout` (`AutomationService.connect`): the connect already waited for the result;
`--timeout` bounds it, counted after the Touch ID confirmation. On a timeout the half-started
connection is stopped (like Ctrl-C) only if this process started it (`ConnectRole.started`), never
a session it follows that the app or another process started, and the command exits 7. `disconnect --wait` polls until the helper no longer runs the profile.

"Confirm with Touch ID" in the CLI (its own process, so its own reuse window: in practice it asks every
time): `connect` and `toggle` (when connecting) unlock after the other-VPN check and before asking for
credentials; `code` decrypts an encrypted TOTP secret; `set ID require_auth=off|connect|always`
(alias `auth`) runs `vault.applyProtection` before saving (turning it on encrypts without a prompt,
lowering it asks); `secret` writes encrypted when the profile protects that secret; `show` says
"saved in Keychain, encrypted (Touch ID)" (`--json`: `password_encrypted`, `totp_encrypted`). A
cancelled prompt prints "Cancelled." and exits 4 (`auth_cancelled`); when no prompt can be shown (over
SSH: `notInteractive` / `systemCancel`), the Touch ID lockout, a Mac without a login password or
`--no-auth-prompt`, it prints why and exits 4 (`auth_unavailable`). Nothing is ever done without the decrypt. `disconnect` never asks.

`code -c` copies like the app (`Pasteboard.copySecret`) and leaves a detached copy of the binary behind
(`posix_spawn` with `POSIX_SPAWN_SETSID`, stdio to `/dev/null`, internal first argument
`__clear-clipboard <seconds> <changeCount>`, never parsed as a command; both plain digits and the
seconds one of 30, 60 or 120, else it exits with a usage error and does nothing) that clears the
pasteboard after `clearClipboardAfter` from `config.json` (the app's setting, default 1 minute)
unless something else was copied; the command itself returns at once. `import FILE` of an `.ovpn` with
an inline `<auth-user-pass>` block moves its user name to the profile and its password to the Keychain
(`ProfileStore.analyzeOVPN`, then `commit`) and says so. The lines it skipped (kept in the stored
configuration as comments, [SECURITY.md](../SECURITY.md#importing-an-openvpn-configuration)) follow on
stderr, "Skipped lines (kept as comments in the stored configuration):", one per line with why it is
safe to leave out; `--json` adds them as `skipped` (docs/CLI-JSON.md). A blocking line fails the
command with `config_invalid`, listing every such line.

`secret-store [STORE]` exists on Linux only (the Mac has the Keychain; there the command, its help and
completion are absent). Without STORE it prints the store in use, how it was chosen, each store
`auto` passed over with why ("Not used: systemd-creds: …") and, when it cannot be used from this
process, why (exit 1). STORE is `auto`, `secret-service`, `systemd-creds` or
`file` (anything else is a usage error): it is saved as the setting `secret_store`, and a store named
explicitly is also recorded as the one in use (`secret_store_used`), so a later `auto` keeps it.
Secrets are not moved: after a change it says to save them again with `passtunnel secret`. `--json`
prints the `SecretStoreReport` ([CLI-JSON.md](CLI-JSON.md#secretstorereport)). On Linux `secret` and
`show` speak of the secret store instead of the Keychain (`secret`: "Password saved in the secret
store (file)."). The CLI on a terminal (stdin a TTY, no `--no-input`, not `mcp`) sets
`SecretStores.interaction`: the file store may ask for its passphrase there (no echo; twice for a new
file) and a locked keyring gets 120 s instead of 15 s to be unlocked. Details: [LINUX.md](LINUX.md#secrets).

`debug drop ID` (test hook, `DebugDrop`; compiled only into debug builds, `#if DEBUG`, since any process
in the login session can post the notification) makes a connected OpenVPN profile drop as if the server ended
the session, so drop notifications and auto-reconnect can be tried for real: OpenVPN gets
`signal SIGTERM` over its management interface and exits, and the profile is *not* marked user-stopped.
OpenVPN serves one management client at a time and the app holds it, so the CLI posts
`DebugDrop.notification` (object: the profile ID; distributed notifications stay within the user's
login session) and the app sends the command over its own connection
(`ConnectionManager.simulateDrop` → `ManagementQuerying.send`); without a running app the CLI sends it
itself. The CLI then waits up to 15 s for the profile to leave "connected".

`connect` runs the other-VPN check (`ConnectionManager.checkCanStart`) before it prints
"Connecting …" or asks for credentials. On a terminal it prints each connecting phase once and only
forward (`ConnectionManager.PhaseProgress`: a session followed from another process is polled, so its
phases can arrive out of order); without one it prints only "Waiting for a fresh code (N s)…"
(`ConnectionManager.codeWaitUntil`).

`helper install|uninstall` are carried out by the app: SMAppService refuses registrations from a
process started in Terminal ("Operation not permitted"), so the CLI never calls it. It posts
`HelperHandoff.notification` to a running app, or opens its own app bundle with `--install-helper` /
`--uninstall-helper`; the app shows Settings → Helper and carries the action out there, and the CLI
waits for the new status and prints it. `helper status` stays local. Any local process can make such a
request, and registering points the root helper at the registering copy, so
(`HelperSettings.runPendingAction`): install and update are refused by a copy outside `/Applications`
("Open PassTunnel from the Applications folder…"; a helper waiting for approval only opens Login
Items); a missing helper is registered (also when macOS reports it as not found, which macOS 27.0.1
did for a helper that was never registered: Settings → Helper then offers Install Helper from
`/Applications`, and `helper status --json` has `raw_status` to tell it from an unknown value; a
connect in that state says the helper is not installed yet instead of "missing from the app bundle",
and `helper status` and `diagnose` print the status number);
replacing an enabled helper always asks ("Replace the
PassTunnel helper?", naming this copy's path), and replacing a newer one asks with the downgrade
warning instead; removal asks too, and once it is done the helper is not installed again automatically
(`helperRemoved`, see Settings) until it is installed by hand (`helper install` counts). When the helper is enabled but outdated (another protocol or
build), `helper install` hands off `--update-helper` (`HelperHandoff.update`) instead: after the user
confirms, the app runs the same update as Settings → Helper → Update Helper (active connections
stop), and the CLI waits for the helper to report the current protocol and build. An
`install` hand-off that finds an outdated helper offers the update too; one that finds the current
helper does nothing.

The app answers each hand-off (`HelperHandoff.replyNotification`, `HelperHandoff.Outcome`): `asking`
when it shows a confirmation, `declined` when the user cancels it, `refused` when this copy is not in
`/Applications`. The CLI (`HandoffReplies`, `CLIRunner.wait(for:until:)`, deadline in `HelperHandoffWait`)
polls every 0.5 s: 30 s for `install`, 60 s for `update` and `uninstall`. Once the app asks, it prints
"Waiting for your confirmation in PassTunnel…" and waits up to 10 minutes for the decision. A cancel
("The update was cancelled in PassTunnel. The helper was not replaced." / "The removal was cancelled in
PassTunnel. The helper is still installed."; for `install` "The helper is not installed yet. Finish the
installation in PassTunnel → Settings → Helper."), a refusal ("PassTunnel did not change the helper:
open PassTunnel from the Applications folder, then try again.") or the deadline exits 1. Success is
still decided by polling the helper, never by a reply: any local process can post one, so a forged
reply only changes the message.

### `passtunnel update`

The command runs Sparkle itself, for its own app bundle and without windows (`CommandLineUpdater`, an `SPUUpdater` with
its own `SPUUserDriver`, which is how Sparkle's `sparkle-cli` works). It does not ask the running app: so it works while the app is
closed, needs no request that another program could send, and learns the result although the app is replaced. Feed, key,
signed feed, check before unpacking and the refusal of an older version are Sparkle's, from the same Info.plist as in the app. No option or
variable changes them, and a feed address in the stored settings, which Sparkle would prefer, is not used. `PassTunnelCLI` only knows the protocol `AppUpdating`; the app target gives it Sparkle. There is no MCP tool for it.

- **App open:** Sparkle's installer asks it to quit, replaces it and opens it again. If it is still open after 60 s the command ends
  with `timeout`, and the installer goes on waiting: the update is installed when the user quits the app. If the user quits the app
  before the installer looks, the installer does not open it again, and the command does.
- **The command always ends** (`UpdateWatch`): also when nothing is heard of Sparkle for 5 minutes, then with `update_failed`. Only
  macOS's question for an administrator has no limit. The app on the disk decides what is reported.
- **App closed:** it is replaced, then opened in the menu bar (`--background`), so that it brings the helper up to date.
  `PASSTUNNEL_NO_APP=1` skips the opening here and above; until the app was open, commands that need the helper may then say `helper_outdated`.
- **App open for another user of the Mac:** as with the app's own update, that copy runs on until it is opened again.
- **VPN connections stay up**, as in the app's own update: the helper runs them and is replaced after the last one ended
  ([RELEASING.md](RELEASING.md#after-an-update)). The command says so and has nothing to ask; `--yes` is there for Windows, where they end.
- **No desktop** (SSH, a background session; `sessionHasGraphicAccess`): refused before anything is downloaded, because Sparkle's installer,
  the app and the question of macOS need one. `sudo` is refused too. `--check` works in both.
- **The user cannot replace the app** (another owner, a standard user): macOS asks for an administrator, as in the app.
  With `--no-auth-prompt` the command refuses instead, before the download by Sparkle's own test, and again when Sparkle starts the
  installer: `InstallerQuestions` has it launched without permission to ask. That sets a parameter of a private class of the pinned Sparkle;
  a test fails if an update of Sparkle changes it, and the command then refuses `--no-auth-prompt`. A disk image or a translocated app is Sparkle's `update_unavailable`.
- **Twice at once:** the second one ends with `update_in_progress` (`UpdateLock`, `.update.lock` in the support folder). An installer that
  still waits from before is told to go on with the version it has; a newer one comes with the next `update`.
- **Ctrl-C** while it downloads, unpacks or checks leaves the installed version. Once the app is asked to quit, the installer goes on
  without the command: it replaces the app, or waits for it to quit.
- **What only the user can decide** is refused: a version Sparkle would show with a link only, and a feed that was wrongly signed for
  20 days, which Sparkle then shows all the same (for a lost key) and leaves to the user's click.
- `--check` names the version that `update` installs (`CommandLineUpdater.newest`), also one the user skipped in the app; installing
  clears the skip, like Check Now. The setting
  for automatic checks is never written.

To try all of it without a release: [RELEASING.md](RELEASING.md#trying-an-update).

### `passtunnel mcp`

`MCPServer` (Core) on stdin/stdout: newline-delimited JSON-RPC 2.0, one message per line, stdout
carries protocol messages only, diagnostics go to stderr ("passtunnel mcp: …"). Dual-era: a request
with `_meta["io.modelcontextprotocol/protocolVersion"]` is served statelessly under that version
(2026-07-28: `clientCapabilities` required, results carry `resultType` and
`_meta["io.modelcontextprotocol/serverInfo"]`; unknown versions get -32022 with the supported list);
`initialize` starts a handshake session for 2025-11-25, 2025-06-18, 2025-03-26 or 2024-11-05 (the
version asked for, else 2025-11-25). Methods: `server/discover`, `initialize`, `ping`, `tools/list`,
`tools/call`; notifications `notifications/initialized`, `notifications/cancelled` (cancels the call;
a cancelled connect is stopped). Requests run concurrently on the main actor. Errors: -32700 parse,
-32600 invalid request (also batches), -32601 unknown method, -32602 invalid params / unknown tool /
no `_meta` without a handshake. Tool failures (including bad arguments) are results with
`isError: true` and the `{"error": …}` object as text. At the end of input the server finishes the
requests it has, then exits 0.

Tools (`MCPTools`): `list_profiles`, `get_status` (`profile_id`?), `get_logs` (`profile_id`,
`lines` 1–500, default 50, `source` `raw` (default) or `activity`: `AutomationService.activity`, the
worded lines plus `events`, without code digits), `route_for` (`target`, read-only kernel route
lookup), `diagnose` (`check_clock`, default false: also ask the time server,
`AutomationService.diagnose(checkClock:)`); with `--allow-connect` also `connect` (`profile_id`, `wait`
default true, `timeout_seconds` 1–600, default 60) and `disconnect` (`profile_id`, `wait`,
`timeout_seconds`). Each has an `inputSchema` (closed objects) and, from 2025-06-18, an
`outputSchema` and `structuredContent`; the text content is the same JSON. Results are the
automation objects of `--json`. `route_for` is available without `--allow-connect` or Touch ID.
`connect` mirrors the CLI: refresh, already connected → status,
already connecting → wait for it, `needs` → `input_required`, `checkCanStart`, `vault.unlock` (Touch
ID on the Mac), then `AutomationService.connect`; `wait: false` returns once the attempt shows as
connecting and lets it finish in the server. A failed `connect` is an error result whose error object
carries `failure`; `get_status` shows it too (`ProfileStatus.failure`, in the outputSchema), with
`clock` once the gateway check after a rejected sign-in has answered. `checkCanStart`
also returns the connected profiles whose routes or DNS names overlap with the profile's
(`ProfileOverlap`, ARCHITECTURE.md): the connect goes ahead and its result carries them as `warnings`
(`ConnectWarning`, CLI-JSON.md; the CLI prints them on stderr). The server never calls `ConnectionManager.start()`
(no polling, no auto-reconnect of its own).

On macOS, MCP `connect` opens PassTunnel in the menu bar when it starts a connection and the app is
closed. Set `PASSTUNNEL_NO_APP=1` in the server's environment to skip this.

The app and the CLI share the files and the Keychain. The app never acts on a cached profile:
connect, copy code, copy password + code and auto-type re-read the stored profile and Keychain item
first, and single-field changes (pin, order, remembered user name) go through `ProfileStore.update`
(read-modify-write). It reloads on `ProfilesWatcher` (FSEvents on the support directory, debounced;
`vpn.log`, `activity.jsonl`, `clock.json`, `network.json`, the management socket, markers and temp files are ignored), on `ProfileChangeSignal` (posted by the
CLI after commands that change profiles or secrets), when it becomes active, and every 5 s.

## Design system

The interface is built from tokens and base components in `Sources/PassTunnel/App/Design/`: the main window, the
menu bar panel, Settings → General and the profile editor (its rows, fields, switch and "Server receives" preview
are in `Editor/EditorComponents.swift`) use them; the credential sheet and the other Settings tabs not yet.
- `Tokens.swift`: `Palette` colors with light, dark and Increase Contrast values (dynamic `NSColor`s that follow
  the window's appearance). Mostly monochrome; green (connected), amber (waiting, the last 5 s) and red (errors)
  only ever come with an icon and words. Window and sidebar backgrounds are the system's, so fills, hairlines,
  the selection and the ring track are translucent. `Typography` (system text styles, SF Mono for codes and
  logs), `Spacing` (4–48), `Radius`, `Elevation` (flat hairline cards; glass only for chrome: Liquid Glass on
  macOS 26, the regular material before) and `Motion`.
- `Buttons.swift`: capsule styles `.primaryCapsule` (monochrome, fg on bg inverted, not the accent color),
  `.secondaryCapsule` and `.smallCapsule`, 28–40 pt high, with the system focus ring.
- `Card.swift`: `Card` (regular, compact), `SectionLabel`, `glass(in:)`. `StatusIcons.swift`: `StatusIcon`
  (SF Symbols, plus the drawn connecting and dropped glyphs, which stand still under Reduce Motion) and
  `StatusDot`, both hidden from VoiceOver since words always come with them.
- In `Views/Components.swift`: `CodeRing` and `CodeCountdown` (amber in the last 5 s, 1 s steps under Reduce
  Motion, the seconds written next to the ring), `GroupedCodeText` (a real space between the digit groups;
  VoiceOver reads "4 8 2, 9 1 3") and `CountdownTimeline`.
- The `components` render (`PASSTUNNEL_RENDER`, light and dark; `components-contrast` with the Increase Contrast
  values) shows every token and component.
- One status per profile: `DisplayStatus` (Core, `DisplayStatus.swift`; not the `ProfileStatus` of
  the CLI and MCP) is worked out from what `ConnectionManager` publishes. A connection that is up wins, with its
  worst problem (not responding, then setup incomplete, then status unavailable); then a running automatic
  reconnect, which covers its attempts, their code waits and their failures; then a connect under way (waiting for a
  fresh code, connecting); then the last error, a drop not seen yet, and at rest "Touch ID to connect" (either level
  of "Confirm with Touch ID": the editor shows one switch) or "Disconnected". Each state has a short form for
  rows and the menu bar panel ("Connected · 1h 12m") and a long one for the detail ("Connected · 1h 12m · 10.8.0.6",
  "Waiting for a fresh code · sends in 4 s", "Dropped · next try in 12 s" after a failed attempt). A failure Core
  reports a reason for is a `DisplayStatus.Failure` case (a rejected sign-in, a name not found, a server that does not
  answer, an untrusted Cisco AnyConnect server, a host scan); others are their message. A type this Mac cannot
  connect (`Facts.refusal`) is `unavailable` ahead of any failure and of the state at rest, with Connect disabled
  (`allowsAction`). `Views/ProfileStatusViews.swift` adds the icon and color and the views
  `ProfileStatusLine` (detail), `ProfileStatusRow` (dot and short words) and `ProfileStatusDot`, fed by
  `AppModel.displayStatus(_:)`; the main window and the menu bar panel show them (the status item's badges use
  `StatusKind`). On a selected row's accent color the words turn white (macOS 14 and later; macOS 13 keeps the
  state's color). The `profile-status` render shows every state.
- `main-split-groups` shows ungrouped profiles, an open group and a collapsed group with a connected member, light and dark.
- The `main-split` renders show the main window with the sample profiles, light and dark, once per state of
  the selected profile (`main-split`, `-waiting`, `-dropped`, `-off`, `-failed`), then the code cards with the code
  locked, hidden, just copied, in the smallest window and with a custom format (`-locked`, `-hidden`, `-copied`,
  `-narrow`, `-template`); they are not on the website. Every profile there has sample activity
  (`AppModel.previewActivity`); `activity-log`, `-errors` and `-empty` show the log window.
  For accounts, `main-split-credentials-code` and `main-split-credentials-no-code` show a user name and saved
  password with and without a one-time code (the Sign-in card beside the code card, and beside the One-time code card).
  `editor/editor-credentials` shows “Remove saved password”, `editor/editor-new-account` a new account, and
  `menubar-panel-credentials` shows both accounts between two VPNs. Mail is the copy target with its three
  copy actions on one line. Notes has none. All five have light and dark (`-dark`) versions.
  The `import-review` renders show the import review in that window: as designed (two lines skipped, the code
  secret missing), `-ready` with the secret added, `-certificate` (a certificate-only file whose keys come from
  files next to it) and `-narrow` at the window's smallest size.
  The `error-` renders show the error states (`AppModel.previewFailures`): `error-rejected-clock` (with the banner),
  `error-rejected`, `error-rejected-clock-ok`, `error-unreachable`, `-offline`, `-ended`, `error-host-not-found`,
  `error-other`, `error-clock-banner` (and `-narrow`), and `overlap-sheet`. Cisco AnyConnect, on a profile made for
  them: `anyconnect-detail` (connected), `error-server-not-trusted`, `error-server-key-changed`, `error-server-trusted`,
  `error-host-scan`, and below macOS 15.4 (`ConnectionManager.systemVersion` 14.7) `anyconnect-unavailable`,
  `menubar-panel-anyconnect-unavailable` and the add view's type question `add-vpn-type-unavailable` (beside
  `add-vpn-type`); the editor renders add `editor-new-anyconnect`, `editor-anyconnect` and `editor-anyconnect-errors`.
  Palo Alto GlobalProtect, on a profile made for them (#233): `globalprotect-detail` (connected, with the HIP notice),
  `globalprotect-sidebar` (its row unselected), `error-gateway-required`, `error-gateway-unreadable`,
  `error-sso-required`, `error-not-globalprotect`, `error-gateway-not-trusted`, `trust-gateway-sheet` (and
  `-reading`) and `globalprotect-unavailable`; the editor renders `editor-new-globalprotect`, `editor-globalprotect`,
  `-errors`, `-skip-portal` and `-gateway-key-only`. Client certificates, on a profile made for them:
  `certificate-detail`, `certificate-expiring`, `error-certificate-required`, `-added`, `-refused`, `-expired` and
  `-asked-again`; the editor renders `editor-certificate-stored`, `-expires-soon`, `-expired`, `-missing`, `-removed`,
  `-locked`, `-passphrase`, `-wrong-passphrase`, `-key-needed`, `-file-expired`, `-opened` and `-globalprotect`
  (the row without one is in every FortiGate, Cisco AnyConnect and GlobalProtect render).
  Offscreen, the glass sidebar of macOS 26 draws without its rows, so there the render lays the window's sidebar
  and detail out side by side, the sidebar on its flat list background. `first-run` (with the helper card, light and
  dark), `first-run-approval`, `add-vpn` and `main-split-login` show the first run, the add view and the question
  about opening at login. `login-items-guide` shows the Login Items guide on the desktop, light and dark, with the
  heading the rendering Mac's System Settings has in the render's language (the wording without it when it has
  none); `-fallback` always without the heading, `-contrast` with the Increase Contrast values, and
  `-rtl` (light) with the Arabic heading of the rendering Mac's System Settings in the render's sentence. Offscreen it is drawn
  on the material of macOS 13–15 (macOS 26's glass needs the window server).

## Accessibility

Every control has a localized accessibility label (text buttons get it from their title; icon-only
controls, the live code and the row's primary button set `.accessibilityLabel` on the control itself —
a label set inside a button's label with `children: .ignore` can leave the button nameless). SwiftUI
exposes it as `AXDescription` (read by VoiceOver and `AXUIElementCopyAttributeValue`), never as
`AXTitle`, and does not list it in `AXAttributeNames`, so System Events shows `name` as missing value.
For UI automation, key controls carry stable, unlocalized `.accessibilityIdentifier`s (`AXIdentifier`):
`group.name`, `group.<name>.toggle`, `profile.<id>`, `profile.<id>.primary`, `profile.<id>.more`, `profile.<id>.code`, `main.add`, `profile.<id>.edit`,
`profile.<id>.copyCode`, `profile.<id>.copyPasswordCode`, `profile.<id>.serverReceives`, `main.settings`,
`firstRun.chooseFile|scanScreen|qrImage|byHand|installHelper|autoInstallHelper|loginItems|cancelConnect|helperSettings|notNow|openAtLogin` (the sidebar rows read
as name, status and code, the add view's tiles as buttons with the line under the title as their hint),
`helper.install|update|repair|loginItems|cancelConnect|remove|autoInstall|licenses`, `loginItemsGuide.close`,
`editor.cancel|save|delete|advanced|requireAuth|connectAtLogin|revealCode|scanScreen`, `settings.authReuse`, and in the
menu bar panel `menu.<id>.toggle`, `menu.add|copyCode|copyPasswordCode|typeCode|open|settings|quit`. The editor's switches are
drawn by the app (monochrome) and read by VoiceOver as standard switches (`accessibilityRepresentation`). While the screen is locked, accessibility clients see no windows at all (the
window server still lists them).

## Localization

English source strings; Turkish in `Sources/PassTunnel/Resources/Localizable.xcstrings`
(build-app.sh compiles it into the bundle). All user-facing strings (app, CLI, core errors, helper
client errors) must have Turkish translations.

- Lookups use `Bundle.main` (Core included), so the language is the user's `Locale.preferredLanguages`
  (or the per-app language in System Settings). The CLI follows the same rule; started through the
  `passtunnel` symlink it re-executes the binary inside the app so `Bundle.main` is the app bundle.
  `-AppleLanguages '(tr)'` works for both and is ignored by the CLI parser.
- SwiftPM does not sync the catalog: add new keys by hand. `LocalizationTests` fails when a localized
  literal in the sources is missing from the catalog, lacks a Turkish value, or changes placeholders.
- `PASSTUNNEL_RENDER_LANG=tr` renders the `PASSTUNNEL_RENDER` screenshots in Turkish (from a bundle
  with the compiled `tr.lproj`, e.g. the app `build-app.sh` makes; an unbundled `swift build` binary has none,
  so the render stops with the `xcstringstool compile … --output-directory <bin dir>` command that adds them). Renders include `main-split-locked`
  (`AppModel.previewLockedCodes`; no Secure Enclave key is made), `main-split-hidden` ("Hide codes until clicked"),
  `settings-general` (the whole page), `editor/editor-require-auth`, `editor/editor-connect-at-login` (with the footnote of an app that does not
  open at login), `editor/editor-scan-screen` and `editor-scan-screen-none` (macOS 14 and later) and the menu bar
  panel, with its status item above it: `menubar-panel` (three profiles in mixed states,
  auto-type on), `menubar-panel-pinned` (two pinned and the active ones of six; the
  status item badges the active ones only), `menubar-panel-dropped` (an unpinned profile that dropped), `menubar-panel-idle` (nothing pinned or active: all listed, the shield),
  `menubar-panel-scroll` (nothing pinned, six listed) and `menubar-panel-empty`.
- `PASSTUNNEL_RENDER_SCALE=4` renders at that backing scale (1–8; default 2). `scripts/site-assets.sh`
  uses 4 for the website, together with `editor/editor-one-time-code` (the editor sheet of a saved profile with
  its secret, at a fixed time so the code is stable) and `menubar-badges-<palette>` (the status item's badges
  alone, on a transparent background: the profiles that are connecting, connected or dropped).

## Content rules

No company or customer names and no real hostnames — examples use Acme, vpn.example.com, alice.
