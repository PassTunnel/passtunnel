# `passtunnel` JSON output and exit codes

Every `passtunnel` command that produces a result accepts `--json`. The result is printed on
**stdout** as one JSON document (snake_case keys, sorted, dates in ISO 8601 UTC); progress messages,
hints and prompts go to stderr. Without `--json` the output is the human one, unchanged.

The MCP server (`passtunnel mcp`) shares the CLI definitions of `ProfileSummary`, `ProfileStatus`,
`HelperReport`, `LogReport` and the error object below (`Sources/PassTunnelCore/Automation.swift`).
For accounts, MCP `list_profiles` returns an empty `username` and `get_status` omits the field.

Windows has the same commands, with fewer fields and some of their own. `pin`, `unpin`, `helper` and `secret-store` are not there, and say so (exit code 2). What is different there is in
[WINDOWS_APP.md](WINDOWS_APP.md#command-line).

No output ever contains a password, a TOTP secret, a key or the contents of a configuration file.
Only `code --json` returns a one-time code in JSON. The MCP server has no such tool.
[`copy`](#copying-to-the-clipboard) puts a value on the clipboard without printing it.

- [Options for scripts](#options-for-scripts)
- [Exit codes](#exit-codes)
- [Errors](#errors)
- [Objects](#objects): [ProfileSummary](#profilesummary), [ProfileStatus](#profilestatus), [ConnectWarning](#connectwarning), [ConnectionFailure](#connectionfailure), [ClockOffset](#clockoffset), [HelperReport](#helperreport), [SecretStoreReport](#secretstorereport), [LogReport](#logreport), [RouteReport](#routereport), [ActivityEvent](#activityevent), [DiagnoseReport](#diagnosereport), [UpdateReport](#updatereport)
- [Commands](#commands)

## Options for scripts

| Option | Effect |
|---|---|
| `--json` | JSON result on stdout; failures as `{"error": …}` (also for usage errors). |
| `--no-input` | Never read standard input and never ask on the terminal (user name, password, code, `rm` confirmation, `secret`). Fails with `input_required` instead. Also set by `PASSTUNNEL_NO_INPUT=1` in the environment. |
| `--no-auth-prompt` | Never show the Touch ID / Mac password prompt, or Windows Hello. A protected profile fails with `auth_unavailable` instead. For unattended scripts. |
| `--no-app` | Skip opening PassTunnel in the menu bar (macOS) or the notification area (Windows) from `connect` or `toggle`. |
| `--wait` | `connect`, `disconnect`: return only once connected / stopped, or failed. |
| `--timeout SECONDS` | Limit for `--wait` (default 60, implies `--wait`). For `connect` it counts from after the Touch ID confirmation. On Windows the question of Windows Hello is in that time. |

On macOS, starting a VPN connection from the CLI or MCP opens PassTunnel in the menu bar if it is
closed. Set `PASSTUNNEL_NO_APP=1` to skip this for either. On Windows the CLI opens it in the
notification area in the same way.

`--no-input` and `--no-auth-prompt` are accepted anywhere on the command line (before `--`).
Without them, a Touch ID prompt (on Windows: Windows Hello) is still shown when a protected profile connects: that is the
human confirmation, and a script cannot answer it.

## Exit codes

| Code | Meaning | Error codes |
|---|---|---|
| 0 | OK | |
| 1 | Other error | `config_invalid`, `file_error`, `keychain_error`, `internal` |
| 2 | Usage error: unknown command or option, invalid value | `invalid_argument` |
| 3 | Not found; `status ID`: the profile is not connected | `profile_not_found`, `not_connected` |
| 4 | A confirmation or input was needed but was cancelled or is not possible | `auth_cancelled`, `auth_unavailable`, `input_required`, `cancelled` |
| 5 | The helper is not installed, not approved, outdated or not answering | `helper_not_installed`, `helper_outdated`, `helper_unavailable` |
| 6 | Connection failed or a credential is missing | `connect_failed`, `server_unreachable`, `host_not_found`, `credentials_rejected`, `credentials_missing`, `other_vpn_active`, `destination_changed` |
| 7 | Timeout | `timeout` |
| 8 | `update --check`: there is a newer version | |
| 9 | `update`: PassTunnel could not look for an update or install it | `update_failed`, `update_unavailable`, `update_in_progress` |
| 10 | `update`, Windows only: the installer was started and goes on without the command | |
| 130 | Interrupted (Ctrl-C) | |

`status ID` exits 3 when the profile is not connected but still prints its status object.
`helper status` exits 5 when the helper is not usable but still prints its `HelperReport`.
`update --check` exits 8 when there is a newer version and prints its [UpdateReport](#updatereport).

## Errors

```json
{
  "error" : {
    "code" : "profile_not_found",
    "message" : "Profile “nope” was not found."
  }
}
```

`code` is stable and meant for programs; `message` is for people and follows the macOS language
(English or Turkish). A failed `connect` adds `failure`, a [ConnectionFailure](#connectionfailure)
(not when `--timeout` ran out first).

| Code | When |
|---|---|
| `invalid_argument` | Bad command line, invalid profile id or value, no default profile and no id given, `secret` with an empty value, `connect` or `toggle` of an account, invalid `copy` field or unavailable user name or code mode |
| `profile_not_found` | No such profile, or no profiles at all |
| `not_connected` | The profile is not connected (test hooks) |
| `input_required` | No terminal or `--no-input`, and the profile asks for a user name, password or code on every connect, or `rm` without `--yes`, or `update` without `--yes` when it would end a connection; `secret` with `--no-input` |
| `cancelled` | You answered no (`rm`, `update`) |
| `auth_cancelled` | The Touch ID / Mac password prompt, or Windows Hello, was cancelled; `update` on the Mac: the system's question for administrator rights was answered no |
| `auth_unavailable` | The prompt cannot be shown (SSH session, `--no-auth-prompt`, Touch ID locked, no Secure Enclave; Windows Hello is not set up, cannot be used for this or got no answer, or the PC slept after it); `update` on the Mac with `--no-auth-prompt` when the system would ask for administrator rights |
| `helper_not_installed` | The privileged helper is not installed, needs approval in Login Items, or is missing from the app |
| `helper_outdated` | The helper belongs to another PassTunnel version: `passtunnel helper install` |
| `helper_unavailable` | The helper did not answer |
| `connect_failed` | The VPN did not come up (see `passtunnel log ID`) |
| `server_unreachable` | The server did not answer (refused, timed out, no route); the sign-in was not sent |
| `host_not_found` | The server's name could not be resolved |
| `credentials_rejected` | The server refused the sign-in (not retried) |
| `credentials_missing` | No saved password or TOTP secret |
| `other_vpn_active` | Another VPN already routes all traffic (`connect --force` overrides) |
| `destination_changed` | The server settings changed after you confirmed: connect again and confirm. On Windows: the profile was changed while the command waited, also for Windows Hello, and nothing was sent or saved |
| `timeout` | `--timeout` passed, or the VPN tool's own limit; `update`: PassTunnel did not close in time to be replaced |
| `update_failed` | Looking for the update, downloading, checking or installing it failed (no network, a wrong signature, a lock file that cannot be opened). The installed version stays, unless `message` says that the command only stopped waiting |
| `update_unavailable` | This copy cannot be updated from here: no desktop session, not an installed app, a disk image or another place that cannot be written, `sudo`, or the new version does not run on this system. Nothing was changed |
| `update_in_progress` | PassTunnel is being updated already |
| `config_invalid` | Missing or rejected OpenVPN configuration, missing FortiGate or Cisco AnyConnect server, unreadable file, a profile or share file of a VPN type that needs a newer PassTunnel, a Cisco AnyConnect profile on macOS older than 15.4 ("Cisco AnyConnect requires macOS 15.4 or later.") or on Linux without the distribution's openconnect 9.01 or later ("Cisco AnyConnect cannot be used here: openconnect 8.20 is too old: PassTunnel needs 9.01 or later. Update the openconnect package.") |
| `file_error` | A file could not be read or written |
| `keychain_error` | The secret store (the Keychain on the Mac; on Linux secret-service, systemd-creds or the passphrase-encrypted file) refused or cannot be used, or a protected secret cannot be decrypted (on Windows also: the key of Windows Hello is gone, or the configuration was changed outside PassTunnel); `message` says why |
| `internal` | Anything else |

## Objects

### ProfileSummary

From `list`, `add`, `import`, `pin`, `unpin` and the MCP tool `list_profiles`.

```json
{
  "auto_reconnect" : false,
  "bypass_routes" : ["203.0.113.0/24"],
  "connect_at_login" : true,
  "id" : "work",
  "is_default" : true,
  "name" : "Work",
  "otp_mode" : "totp",
  "password_mode" : "keychain",
  "pinned" : false,
  "protected" : true,
  "require_auth" : "connect",
  "set_routes" : false,
  "type" : "openvpn",
  "username" : "alice",
  "vpn_routes" : ["10.0.0.0/8"]
}
```

`protected`: connecting asks for Touch ID or the Mac password, on Windows with Windows Hello. Windows leaves out `protected` and `require_auth`
of a profile without that, and knows only `off` and `always`. `type`: `openvpn`, `forti`, `anyconnect`,
`globalprotect` or `code`. The optional string `group` names the sidebar group and is absent for ungrouped profiles.
`password_mode`: `keychain`, `ask` or `none`; `otp_mode`: `none`, `totp` or `ask`; `require_auth`:
`off`, `connect` or `always`. `connect_at_login`: the app connects the profile when it opens at login
(one that asks first gets a notification instead). The MCP tool adds `state` (as in ProfileStatus); `list` does not ask
the helper and leaves it out. OpenVPN summaries include `set_routes`, `vpn_routes` and `bypass_routes`.
The lists contain normalized entry strings and can be empty. `show ID --json` includes them in
`profile`, and status objects include them while an OpenVPN profile is connected.

A profile whose VPN type this version does not know (made by a newer PassTunnel) is listed with its stored `type` and
`"needs_newer_version" : true` (left out otherwise); its settings read as empty. Commands and tools that use it fail with
`config_invalid`, except `rm`, which deletes it.

A Cisco AnyConnect profile (`"type" : "anyconnect"`) is an ordinary profile: it is listed with its settings and has no
`needs_newer_version`. Where this system cannot connect it, it has `connect_refusal`, the error object ([Errors](#errors))
that `connect` would fail with:

```json
{
  "connect_refusal" : {
    "code" : "config_invalid",
    "message" : "Cisco AnyConnect requires macOS 15.4 or later."
  },
  "id" : "corp",
  "type" : "anyconnect"
}
```

`message` is `Cisco AnyConnect requires macOS 15.4 or later.` on a Mac with an older macOS (`list` shows it as
`Requires macOS 15.4 or later` beside the type). Linux has no `connect_refusal` (since #187): there `connect` checks
the distribution's openconnect first and fails with `config_invalid` ("Cisco AnyConnect cannot be used here: …") when
it is missing, untrusted or older than 9.01 (Palo Alto GlobalProtect: 9.11), before the one-time code is used. The profile can still be shown, edited with `set`, exported and deleted; `connect`, `toggle`
and the MCP tool `connect` fail with that error before anything is asked or read, and `add --type anyconnect` is refused
with it as well. `connect_refusal` is left out when the profile can connect, and for the other types. `status` and
`show` carry it too ([ProfileStatus](#profilestatus), [Commands](#commands)); `diagnose` reports it among the
profile's `problems`.

A Palo Alto GlobalProtect profile (`"type" : "globalprotect"`) is listed the same way and connected like a Cisco
AnyConnect profile. It has `connect_refusal` where it cannot connect: `Palo Alto GlobalProtect requires macOS 15.4 or
later.` on an older macOS, and on Linux, until `passtunneld` runs it, the `config_invalid` error of a type that needs a
newer PassTunnel. `set` and `show` take its keys (`gateway`, `skip_portal`, `server_cert`, `gateway_server_cert`,
`tls_only`, and the keys every type has), and `add --type globalprotect [--server URL]` creates one
([GlobalProtect profiles](#palo-alto-globalprotect-profiles)).

An account (`"type" : "code"`) can keep a user name, password and one-time code independently. Its
`state` is always `disconnected` and it has no `connect_refusal`. CLI `connect` and `toggle` and MCP
`connect` return `invalid_argument` (`Profile “personal” has no VPN to connect.`) before asking for
confirmation or reading secrets.

`passtunnel add Personal --type code` creates an account with an empty user name, `password_mode=none`
and `otp_mode=totp`. It creates no secrets. Use `set personal username=user-1`, `secret personal password`
and `secret personal totp` for the fields you need. Each `secret` command enables its corresponding mode.
Use `set personal otp_mode=none` for an account without a code. **`set personal password_mode=none` deletes
the saved password**, including an inactive password left by an older version. If one remains, setting
`password_mode=keychain` fails with `invalid_argument` until you replace or remove it.

The account keys for `set` and `show` are `name`, `badge`, `icon`, `badge_style`, `pinned`, `group`, `order`,
`username`, `password_mode` (`none` or `keychain`), `otp_mode` (`none` or `totp`), `digits`, `period`,
`algorithm` and `require_auth` (`off` or `always`). VPN settings and unsupported values such as `ask`
return `invalid_argument`.

The `experimental` key that Palo Alto GlobalProtect profile objects carried while the type was labelled experimental
is no longer written.

### ProfileStatus

From `status`, `connect`, `disconnect`, `toggle` and the MCP tools `get_status`, `connect`,
`disconnect`.

```json
{
  "auto_reconnect" : false,
  "duration_seconds" : 4210,
  "id" : "work",
  "ip" : "10.8.0.6",
  "is_default" : true,
  "name" : "Work",
  "protected" : true,
  "since" : "2026-10-21T08:14:03Z",
  "state" : "connected",
  "type" : "openvpn"
}
```

`state` is `disconnected`, `connecting` or `connected`. Present only when they apply: `connect_refusal` (this system
cannot connect the profile: an error object, see [ProfileSummary](#profilesummary)), `notices` (while connected: what
the user should know about the connection, a list of `{"kind", "message"}`: `hip_report_not_sent`, Palo Alto GlobalProtect:
the gateway asked for a host information report, which PassTunnel never sends, so the gateway may limit what the tunnel
reaches; `connected_through_last_known_address`, Cisco AnyConnect, Palo Alto GlobalProtect with `skip_portal`, and OpenVPN with one named server and an explicit server identity: the server's name could
not be resolved when the connection was made, so it was reached at the address it had at its last successful
connection (docs/ARCHITECTURE.md, "Last known server address"), and the network's DNS may not be working; `message` is
the sentence to show; the log is not repeated; new kinds may be added), `phase`
(while connecting, in the user's language), `ip`, `since`, `duration_seconds`, `health`
(`reachable` / `unreachable`, only from a process that runs health checks), `error` (why the last
attempt in this process failed) and `failure` (the same as a [ConnectionFailure](#connectionfailure);
also after a cancelled attempt, which has no `error`), `warning` (connected, but part of the network
setup failed), `status_unavailable` (connected, but the management interface did not answer: `ip`
and `since` may be stale) and `warnings` (only in the result of `connect`: a list of
[ConnectWarning](#connectwarning)). While the app tries a server that did not answer again (every 30 s, at most 10
tries; also when this process is the CLI or the MCP server, as long as the app runs): `tries` (how many
found it unreachable, counted from zero again when the network changes) and `next_try_at` (absent while a
try runs and while the computer is offline: the next try then starts when the network is back). `passtunnel
disconnect ID` stops those tries.

```json
{
  "auto_reconnect" : false,
  "id" : "work",
  "is_default" : true,
  "name" : "Work",
  "next_try_at" : "2026-10-25T09:42:50Z",
  "protected" : false,
  "state" : "disconnected",
  "tries" : 3,
  "type" : "openvpn"
}
```

### ConnectWarning

Something to know about a `connect` that went ahead anyway: `warnings` in the ProfileStatus a `connect`
(or a `toggle` that connects) returns (CLI with `--json`, and the MCP tool), always an array of objects, left out when there is none. The
connection is never refused for it; the CLI also prints it on stderr.

```json
{
  "all_traffic" : [
    "lab"
  ],
  "domains" : [
    "example.com"
  ],
  "kind" : "overlap",
  "name" : "Work",
  "routes" : [
    "10.9.0.0/16"
  ],
  "with" : "work"
}
```

`kind` `overlap`: the profile `with` (its id; `name` is what it is called) is connected, and its tunnel
takes over some of the same networks or DNS names as the profile being connected, so traffic for them
goes through only one of the two tunnels. `routes`: the networks both send through their tunnel (CIDR,
IPv4 and IPv6; where one holds the other, the narrower), `domains`: the DNS names both look up through
theirs (equal, or one inside the other: `corp.example.com` is inside `example.com`, `notexample.com` is
not), `all_traffic`: the profiles (ids) among the two that send all traffic through their tunnel, when any
does (that meets whatever the other takes over). What a tunnel takes over comes from the profile's
`route`, `redirect-gateway`, `dhcp-option` and `dns` lines and from what its server pushed (or, for
FortiGate, handed out and routed) the last time it connected, so a profile that has not connected yet is
compared by its own lines only. `all_names` (`true`, Windows only): both look up every name that no other
tunnel has through theirs. New kinds may be added.

`not_set` (Windows only, beside `warnings` in the result of a `connect`): a list of texts, what the server sent and Windows did
not set, with the reason, such as a route that another network of the PC has. Left out when there is nothing. For a protected
profile that somebody else was just connecting, the list has one text that only says that there is something and that PassTunnel
shows what: this command does not know the password, and could not take it out of the server's words.

### ConnectionFailure

Why a connect failed: `failure` in ProfileStatus and in the error object of a failed `connect` (CLI
and MCP).

```json
{
  "at" : "2026-10-25T09:41:02Z",
  "code_seconds_left" : 22,
  "code_sent" : true,
  "credentials_sent" : true,
  "kind" : "auth_rejected",
  "reply" : "AUTH_FAILED"
}
```

| `kind` | Error code | When |
|---|---|---|
| `auth_rejected` | `credentials_rejected` | The server refused the sign-in (OpenVPN `AUTH_FAILED`, openfortivpn "Could not authenticate"). It is never retried, also not by the automatic reconnect: retrying could lock the account |
| `host_not_found` | `host_not_found` | The server's name could not be resolved. With `last_known_address`, the server's last known address was tried as well and failed too (see below). With `credentials_sent`, a name the sign-in was sent on to (a GlobalProtect gateway's, say) could not be found after it went out, in openconnect's exact lines: not retried, a code sent with it is used up |
| `unreachable` | `server_unreachable` | The server did not answer: connection refused or timed out, no route, no TLS answer in time. The sign-in was not sent |
| `configuration` | `config_invalid`, `connect_failed`, `credentials_missing`, … | The configuration, a key or the server's certificate was refused (OpenVPN `Options error`, `VERIFY ERROR`; openfortivpn's gateway certificate; Cisco AnyConnect: the certificate or the pinned key, with `server_cert`), or something the profile needs is missing (Cisco AnyConnect: also a group the server does not offer, or a server that asks for more than the password and the code) |
| `setup` | `connect_failed` | The tunnel came up, but its network setup failed |
| `timeout` | `timeout` | The sign-in was sent, but the tunnel did not come up in time |
| `cancelled` | `cancelled`, `auth_cancelled`, `connect_failed` | Stopped before it finished |
| `tool_unsupported` | `connect_failed`, `config_invalid` | The VPN tool does not run on this version of macOS: dyld stopped it at launch (`reason`: `Symbol not found: _strchrnul`, `Library not loaded: …`), or it needs a later macOS than this one (Cisco AnyConnect: `reason` `requires macOS 15.4 or later`). Nothing was sent |
| `host_scan_required` | `connect_failed` | Cisco AnyConnect: the server requires a host scan (Cisco Secure Desktop), which PassTunnel never runs. Nothing was sent; not retried |
| `sso_required` | `connect_failed` | Palo Alto GlobalProtect: the portal or the gateway signs in with single sign-on (SAML), which PassTunnel does not support. At the portal nothing was sent; at a gateway behind it the portal's sign-in was (`credentials_sent`); not retried |
| `failed` | `connect_failed`, `helper_*`, … | Anything else |

`credentials_sent`: the sign-in reached the server, or may have (OpenVPN: the server answered, and its
certificate was not refused; OpenVPN sends the sign-in without logging it; openfortivpn connected to the gateway; or the server answered it; Cisco AnyConnect: openconnect
made a request after its first one, which is when a form with them can have been submitted). `code_sent`: a one-time code
went with it, so that code's period is used up; when it did not, PassTunnel gives the period back and
the next connect sends a code at once (not after `cancelled`). Present only when they apply: `reply` (the server's answer,
`auth_rejected`), `reason` (the VPN tool's words, e.g. `Connection refused`, `Name or service not
known`, `certificate has expired`), `code_seconds_left` (the code's seconds left when it was sent),
`tries` (`unreachable`), `server_cert` (`configuration`, Cisco AnyConnect and Palo Alto GlobalProtect: the
`pin-sha256:…` of the key whose certificate was not trusted, as openconnect reported it, to trust it in the profile's
`server_cert`, or for a GlobalProtect gateway's key `gateway_server_cert`, after checking it), `gateways`
(`configuration`, Palo Alto GlobalProtect: the portal lists more than one gateway and the profile's `gateway` names none
of them; the portal's labels in its order, each printable ASCII of at most 64 bytes, at most 32, absent when they could
not be read that way), `clock` (`auth_rejected`: a [ClockOffset](#clockoffset), how far the clock was
off when it was measured after the rejection or checked on request since; see below), `dns_left_behind`
(`host_not_found`, macOS: the network service the Mac uses now, whose DNS still points to a VPN's DNS servers
that OpenVPN's DNS script set, with no VPN session running to undo it, so no name resolves; `{"service":
"Wi-Fi", "servers": ["10.8.0.1"], "in_effect": true}`, the first entry of `diagnose` that is in effect; a
leftover on a service not in use is never attached; with `last_known_address` too, it is the likely reason the name
failed and the address was tried), `server_route_left_behind` (`unreachable` or `failed` with nothing sent, or
`host_not_found` whose last known address was tried; OpenVPN profiles only, whose log names the address; and only when
the reason is a local socket error, the connection to this very address failed with it, and the table, read again at
the failure, holds that route alone: a host route to it through a router of a network the computer is no
longer on, which the helper did not remove before the try; `{"address": "203.0.113.10", "prefix_length": 32,
"gateway": "192.168.1.1", "interface": "en0", "not_removed": "no record shows that a PassTunnel session added it, so
PassTunnel leaves it to you", "command": "sudo /sbin/route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255
192.168.1.1"}`; `not_removed`: what the helper said of it (it may still work, removing it failed, a session of its
profile is running), that it has no record of it, that it did not say (its reply left routes out), that it did not
answer in time, or on Linux that PassTunnel does not remove routes on this computer; `command`: what
removes exactly it by hand, left out when no command names exactly one route; see `routes_left_behind` of
`diagnose`). An `unreachable` whose `reason` is "Can't assign requested address" (Linux:
"Cannot assign requested address") failed on this computer, not at the server, and its message says so. `reply` and
`reason` pass through the same redaction as `log --json`. New kinds may be added.

`last_known_address` (`host_not_found`; Cisco AnyConnect, Palo Alto GlobalProtect with `skip_portal`, and OpenVPN with one named server and an explicit server identity): the server's
name could not be found, so the address that name had at the last connection by it was tried too, with nothing sent
there, and that failed as well. The kind stays `host_not_found`, the root cause; the DNS problem is never hidden, and
the app does not start its retries of an unreachable server for it. `address` (the server's address that was tried),
`confirmed_at` (when a connection by the name last used it), `outcome` (`unreachable`: it could not be reached there,
refused, no TLS answer or nothing before the sign-in's time limit; `certificate_refused`: a server there failed the
certificate check, and the address was forgotten; `name_not_found`: a server name was still needed there and could not
be found) and `reason` (the tool's words, also the failure's `reason`; may be empty). Nothing was sent
(`credentials_sent` false). The `error` message says the same in words:

```json
{
  "at" : "2026-11-22T09:41:02Z",
  "code_sent" : false,
  "credentials_sent" : false,
  "kind" : "host_not_found",
  "last_known_address" : {
    "address" : "203.0.113.5", "confirmed_at" : "2026-11-20T08:15:00Z", "outcome" : "unreachable",
    "reason" : "Connection refused"
  },
  "reason" : "Connection refused"
}
```

After a FortiGate rejects a sign-in, the process that sent it asks the gateway for its time (one
`HEAD /` request over TLS, trusted as openfortivpn trusts the gateway; at most 5 s), so a wrong clock
can be told from a wrong password. A failed `connect` waits for that check before it reports the
failure. OpenVPN servers tell no reliable time: their `clock` comes only from `diagnose --check-clock`
(on request) in the same process. Linux does not ask the gateway (docs/LINUX.md).

### ClockOffset

How far this computer's clock is from a time source: `clock` in ConnectionFailure and in
[DiagnoseReport](#diagnosereport).

```json
{
  "checked_at" : "2026-10-25T09:41:03Z",
  "offset_seconds" : 48,
  "server" : "vpn.example.com",
  "source" : "gateway"
}
```

`offset_seconds`: the source's time minus this computer's, in whole seconds; positive when this
computer's clock is behind, negative when it is ahead. From 15 s either way, one-time codes made
from this clock are likely refused. `source`: `gateway` (the FortiGate gateway's HTTP `Date`, after a
rejected sign-in) or `time_server` (SNTP, only on request: `time.apple.com` on the Mac, the NTP
server the system is set up with on Linux and Windows). `server`: the host that was asked. `checked_at`: when,
by this computer's clock. New sources may be added.

### HelperReport

From `helper status` and inside the MCP tools `get_status` and `diagnose`.

```json
{
  "expected_protocol_version" : 6,
  "outdated" : false,
  "protocol_version" : 6,
  "raw_status" : 1,
  "responding" : true,
  "state" : "enabled"
}
```

`state`: `enabled`, `requires_approval`, `not_installed` or `missing_from_bundle`. `raw_status` (macOS
only) is the number `SMAppService` reported: 0 not registered, 1 enabled, 2 requires approval, 3 not
found, anything else a status this version does not know (it is shown as `missing_from_bundle`).
macOS 27.0.1 reported 3 for a helper that was never registered, so from `/Applications`
`helper install` tries to register it anyway; `helper status` prints the number next to that state,
such as "(macOS status 3)". `error` says why it did not answer. On Linux the
report is about the daemon `passtunneld`: `enabled` when its socket exists, `not_installed` otherwise, and `outdated` when it speaks another protocol or is not the build
installed with this `passtunnel` (restart it).

### SecretStoreReport

Linux only: from `secret-store` and, as `secret_store`, inside the MCP tool `diagnose`.

```json
{
  "available" : true,
  "chosen_by" : "recorded",
  "name" : "secret-service",
  "setting" : "auto"
}
```

Detected in a container without systemd as init, over SSH:

```json
{
  "available" : true,
  "chosen_by" : "auto",
  "name" : "file",
  "setting" : "auto",
  "skipped" : [
    { "error" : "The Secret Service cannot be reached: there is no session bus here …", "name" : "secret-service" },
    { "error" : "systemd-creds encrypts credentials for a user through systemd, which is not running here …", "name" : "systemd-creds" }
  ]
}
```

`name`: the store in use, `secret-service`, `systemd-creds` or `file` (or the unknown value of
`PASSTUNNEL_SECRET_STORE`). `available`: it can be used from this process now (a Secret Service that
answers; for systemd-creds, systemd 256 or later and running for a user, and a test value that
encrypts and decrypts; a passphrase that can be had for the file). `setting`: `auto` or a store's
name. `chosen_by`: `environment` (`PASSTUNNEL_SECRET_STORE`), `setting`, `recorded` (where the first
secret was saved) or `auto` (detected, nothing recorded yet). `error` says why it is not available.
`skipped` (only with `chosen_by` `auto`, and only when there are any): the stores detection tried
before this one, each with `name` and the `error` that kept it from being used.

### RouteReport

From `route TARGET --json` and the MCP tool `route_for`. A network is looked up at its network address.
Host names return up to eight unique addresses in resolver order.

```json
{
  "target": "example.com",
  "addresses": [
    {
      "address": "203.0.113.10",
      "via": "outside",
      "interface": "en0",
      "gateway": "192.168.1.1",
      "route": {"destination": "0.0.0.0", "prefix_length": 0},
      "bypass_entry": "203.0.113.0/24",
      "bypass_profile_id": "work"
    },
    {
      "address": "2001:db8::1",
      "via": "none"
    }
  ]
}
```

`via` is `tunnel` when the route uses a recognized tunnel interface. When the interface belongs
to a connected PassTunnel profile, the address also includes `profile_id` and `profile_name`.
`via` is `outside` for routes outside the tunnels, and `none` when the address has no usable route.
An address with `via: "none"` has only `address` and `via`; the other addresses are still reported.
`gateway` appears when there is a next-hop gateway.

For `outside` routes, `bypass_entry` and `bypass_profile_id` appear together when a connected
OpenVPN profile has a configured bypass rule matching the address. Host-name matching uses current
DNS, with a separate three-second budget for up to eight bypass names.
A name that cannot be resolved returns an empty `addresses` with `resolve_error` set to
`resolve_timeout` or `resolve_failed` (exit 0). An invalid target exits 2. Failure to launch the
system route tool exits 1. On Linux the lookup uses iproute2. On Windows `interface` is the name of the adapter, such as
`Ethernet`, and there are no bypass rules.

### DiagnoseReport

From `diagnose` and the MCP tool `diagnose`: the installation and what would stop each profile from
connecting, without connecting and without any secret's value.

```json
{
  "app_path" : "/Applications/PassTunnel.app",
  "build" : "45",
  "helper" : { "expected_protocol_version" : 6, "protocol_version" : 6, "raw_status" : 1, "responding" : true, "state" : "enabled" },
  "in_applications" : true,
  "macos_version" : "27.0.1",
  "network" : { "interface" : "wifi", "online" : true },
  "profiles" : [
    {
      "asks_for" : [],
      "clock" : { "checked_at" : "2026-10-25T09:41:03Z", "offset_seconds" : 48, "server" : "vpn.example.com", "source" : "gateway" },
      "id" : "work",
      "name" : "Work",
      "ok" : true,
      "password_saved" : true,
      "problems" : [],
      "protected" : false,
      "server" : "vpn.example.com",
      "totp_saved" : true,
      "type" : "forti"
    }
  ],
  "routes_left_behind" : [
    {
      "address" : "203.0.113.10", "command" : "sudo /sbin/route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255 192.168.1.1",
      "gateway" : "192.168.1.1", "interface" : "en0", "prefix_length" : 32, "profiles" : ["work"]
    }
  ],
  "tools" : [
    { "name" : "openvpn", "ok" : true, "version" : "OpenVPN 2.7.8 aarch64-apple-darwin25.6.0 [SSL (OpenSSL)] [LZO] [LZ4] [PKCS11] [MH/RECVDA] [AEAD]" },
    { "name" : "openfortivpn", "ok" : true, "version" : "1.24.1" },
    { "name" : "openconnect", "ok" : true, "version" : "OpenConnect version v9.21" }
  ],
  "version" : "1.2.0"
}
```

`helper`: a [HelperReport](#helperreport). `macos_version` (macOS only): the running macOS as
`major.minor.patch`, such as `27.0.1` (the build number is not included); left out on Linux.
`dns_left_behind` (macOS only): the network services whose DNS still points to a VPN's DNS servers that
OpenVPN's DNS script set while no session of it is running to undo it, each `{"service": "Wi-Fi", "servers":
["10.8.0.1"], "search_domains": ["corp.example.com"], "in_effect": true}` (`servers` is empty when the VPN sent no
server the script could use: it then still writes its settings, without servers); empty when there are none, left out on Linux and when the system
configuration cannot be read. `in_effect`: the Mac uses it now (it is the primary service, or the default
resolver has those servers), and then, with servers, no name resolves; otherwise it matters only once that service is used
again. PassTunnel gives back what its own sessions set (the helper checks after every OpenVPN session);
these are settings nothing shows it set, so it leaves them, and restarting the Mac sets them back.
`routes_left_behind` (#325): routes known to lead nowhere, through a router of a network the computer is no longer on
(never through a tunnel or point-to-point interface, never one of several next hops, never `default`, `0/1` or `128/1`;
a route whose state cannot be read is not listed), host routes and networks alike, each `{"address": "203.0.113.10",
"prefix_length": 32, "gateway": "192.168.1.1", "interface": "en0", "command": "sudo /sbin/route -n delete -inet -net
203.0.113.10 -netmask 255.255.255.255 192.168.1.1", "profiles": ["acme"]}` (`command`: what removes exactly that entry by
hand: on the Mac its own key, a network entry by its mask and only a host entry by `-host`, and the gateway, which the
Mac's `route delete` does not choose by (it removes the route to that destination whichever router it names: disconnect a
VPN to it first, the sentence says); on Linux `sudo ip -4 route del … via … dev …` (`-6` for IPv6) and `metric …` when the route has one; left
out when no command would name exactly one route: the table holds more than one route to that destination, or on Linux
a route of any table has several next hops, a TOS or source selector, a nexthop object or any attribute a plain unicast
route does not have (such as `RTA_VIA` or `RTA_MARK`), or the routing rules are not the kernel's defaults or cannot be read whole,
and then the sentence says to check it by hand;
`profiles`: for a host route, the profiles whose server has that address, by the address or what the name resolves to
now, the names looked up only when there is such a route; empty for a network); empty when there are none, left out
when the routing table cannot be read. An earlier session's tool that was killed or crashed usually left it: a host
route to a server makes every connection to it fail on the computer itself ("Can't assign requested address"), a route
to a network sends that network nowhere. Automatic removal is macOS only for now: the Mac's helper removes only routes
it captured as added by an OpenVPN launch of its own (absent right before it started the tool, present right after its
route-up hook), only while they are known to lead nowhere (the computer is demonstrably on another network) and no
session of that profile runs, before a try of any of the user's profiles (`network_route_removed`,
`server_route_removed` in the activity); nothing is removed when a session ends. On Linux PassTunnel only detects and
reports these routes: it records none and removes none. `diagnose` cannot tell whose a route is: its sentence says what PassTunnel does
with such a route and gives the command when there is one.
Cisco AnyConnect and Palo Alto GlobalProtect sessions revert their own routes. A restart removes them all. A route no
record covers (a static route you set, another product's, one an older PassTunnel or openfortivpn left) is only
reported, with the command. Per profile: `ok` (nothing found that would stop a
connect; the server can still refuse it), `server`, `protected`, `password_saved` / `totp_saved`
(whether, never the value), `asks_for` (fields asked on every connect: `username`, `password`, `otp`),
`problems` (error objects), `clock`, the profile's last [ClockOffset](#clockoffset) when there is
one (any process's; a FortiGate gateway's after a rejected sign-in), and `last_known_address` (Cisco AnyConnect, Palo
Alto GlobalProtect with `skip_portal`, and OpenVPN with one named server and an explicit server identity: `{"host", "address", "confirmed_at"}`, the address the server's name had at the
last connection by that name, which a connect tries when the name fails, and when that connection was; read from the
profile's directory, nothing is contacted; left out when none is kept). Linux adds `secret_store`, a
[SecretStoreReport](#secretstorereport). With `--check-clock` (MCP: `check_clock: true`) the time
server is asked as well: `clock` is its ClockOffset, or `clock_error` says why it could not be
measured. Without it, `diagnose` contacts nothing. For a Cisco AnyConnect profile the checks are the server
(`host`), the user name, `usergroup`, `authgroup`, `server_cert` and the OTP template by the profile rules, the saved
password and TOTP secret, and the platform refusal (`connect_refusal`), each as a problem. `network`: whether the computer is online
(`online`) and over what kind of interface (`interface`: `wifi`, `ethernet`, `cellular` or `other`), as the
system sees its network path (macOS `NWPathMonitor`; Linux the routes and links); both absent when it is
not known. Finding out contacts nothing either. `tools` (the Mac, in an app bundle): each VPN tool of the
app run with `--version` as the user (no input, an empty environment, at most 10 s, nothing contacted):
`ok` and `version` (the first line it printed), or `problem` saying why it did not start, such as
"This VPN tool does not run on this version of macOS (Symbol not found: _strchrnul). …" when dyld
stopped it. A tool that needs a later macOS than the running one is not run: `ok` is true and `note`
says why ("Not run: it needs macOS 15.4 or later." for `openconnect`, which Cisco AnyConnect will use,
on macOS 13 to 15.3).

### LogReport

From `log ID --json` and the MCP tool `get_logs`.

```json
{
  "id" : "work",
  "lines" : [
    "Peer Connection Initiated with [AF_INET]203.0.113.10:1194",
    "Initialization Sequence Completed"
  ],
  "source" : "raw",
  "truncated" : true
}
```

`source` is `raw` for the VPN tool's log (OpenVPN or openfortivpn output of the current or last
session) and `activity` for `log ID --activity` / `get_logs` with `source: "activity"`: the profile's
activity log, what PassTunnel did and saw, also for sessions the app or another terminal started. Then
`lines` words each event in the user's language with its local time ("2026-10-25 09:41:02  Connecting
to vpn.example.com:1194 (UDP)") and `events` has the same events as [ActivityEvent](#activityevent)
objects, oldest first. On Windows it is always `activity`. `truncated`: the log has more lines (or events) than were returned. In both,
anything that looks like a credential is replaced by `<redacted>`.

### ActivityEvent

One event of the activity log (`profiles/<id>/activity.jsonl`, on Windows `activity\<id>.jsonl`, the last 500 events): `at` (ISO 8601),
`event`, and the fields of that event.

```json
{
  "at" : "2026-10-25T09:41:02Z",
  "code" : true,
  "event" : "sending",
  "format" : "{password}{otp}",
  "password" : true,
  "seconds_left" : 22,
  "username" : "alice"
}
```

| `event` | Fields | When |
|---|---|---|
| `connecting` | `host`, `port` (absent when unknown), `protocol` (`udp`, `tcp`) | The VPN tool is started for this server (OpenVPN: the first `remote`) |
| `waiting_for_code` | `reason` (`used`: this period's code was already sent; `expiring`: 5 s or less left), `seconds` | The next one-time code is waited for |
| `sending` | `username`, `password` (a password was sent), `code` (a code was sent), `seconds_left` (the code's, from a TOTP secret), `format` (the template, e.g. `{password}{otp}`, or `separate`; only with a code) | The credentials were handed to the VPN tool |
| `auth_accepted` | | The server accepted the sign-in |
| `trying_last_known_address` | `host`, `server_address`, `confirmed_at` | The server's name (`host`) was not found before anything was sent; the address it had at the last connection by it (`server_address`, used then at `confirmed_at`) is tried instead. The events after it are that try's |
| `connected` | `address` (the tunnel's; `""` when unknown), `via_server_address` (only when the server was reached at its last known address: that address) | The tunnel is up |
| `link_dropped` | `will_reconnect` | The connection ended without anyone stopping it |
| `reconnecting` | `attempt`, `of` | An automatic reconnect attempt starts |
| `unreachable` | `tries`, `reason` (the tool's words, e.g. `Connection refused`) | The server did not answer; the sign-in was not sent |
| `next_try` | `next_at` | The next automatic attempt starts then |
| `rejected` | `reply` (what the server answered, e.g. `AUTH_FAILED`; absent when it said nothing) | The server refused the sign-in; not retried |
| `last_known_address_failed` | `server_address`, `confirmed_at`, `outcome`, `reason` (absent when empty), as in [ConnectionFailure](#connectionfailure)'s `last_known_address` | The try at the last known address failed too, with nothing sent. The connect ends with it |
| `failed` | `failure` (a [ConnectionFailure](#connectionfailure) `kind`: `host_not_found`, `configuration`, `setup`, `timeout`, `tool_unsupported`, `host_scan_required`, `sso_required` or `failed`), `reason`, `credentials_sent` | The attempt failed otherwise |
| `stopped_by_user` | | A connect, a code wait or the automatic reconnects were stopped |
| `disconnected_by_user` | | A connection that was up was ended |
| `dns_restored` | `service` (the network service, e.g. `Wi-Fi`), `settings` (what of the VPN's was still set: its DNS servers, or its search domains) | After an OpenVPN session ended, the helper gave that service its own DNS back |
| `dns_left_behind` | `service`, `settings` (the VPN's DNS servers still set) | A VPN's DNS is still set on that service with no session to undo it: the helper could not give it back yet and tries again, or nothing showed that PassTunnel set it and it was left as it is; while the Mac uses that service, no name resolves |
| `server_route_removed` | `server_address`, `gateway`, `interface` | Before a try: the helper removed a host route to that address that an ended session of the user's added (it had recorded it) and left through `gateway`, a router of a network the computer is no longer on (macOS only: on Linux PassTunnel removes no route) |
| `network_route_removed` | `network` (e.g. `10.1.0.0/16`), `gateway`, `interface` | Before a try: the helper removed a route to that network that an ended session of the user's put around its tunnel and left (it had recorded it, and it led nowhere now; macOS only) |
| `server_route_left_behind` | `server_address`, `gateway`, `interface`, `reason` | Before a try: a host route to the profile's server through a router of a network the computer is no longer on is there and was not removed; `reason` says why (no record shows a PassTunnel session added it, it may still work, more than one route leads there, a session of its profile is running, the routing table could not be read, removing it failed, the helper did not say what it did with it, did not answer in time, could not be asked or turned the request down; on Linux that PassTunnel does not remove routes on that computer); every connection to that address fails on the computer until it is gone |
| `routes_not_recorded` | | Before a try: routes a VPN session added were not recorded, as the helper's records were full; they are never removed automatically (said once; the helper keeps saying it until the app has recorded it) |
| `route_events_omitted` | `count` | Before a try: `count` more route events than one try records (8) were left out of the activity |

`address` is always the tunnel's own address (`connected`); a server's address is `server_address` (or
`via_server_address`), so the two never share a key. In ConnectionFailure and DiagnoseReport the object
`last_known_address` holds the server's `address`, where no tunnel address exists.

Never a password and never a code digit: the file keeps at most the first three digits of a code
for the app, and the CLI and the MCP server leave them out. New kinds of events may be added; skip
the ones you do not know.

### UpdateReport

From `update` and `update --check`, on the Mac and on Windows with the same names and exit codes. Linux has no
`update`.

```json
{
  "ends_connections" : false,
  "new_version" : "1.9.0",
  "status" : "available",
  "version" : "1.8.11"
}
```

| Field | |
|---|---|
| `status` | `up_to_date`, `available` (only with `--check`), `installed`, or on Windows `installing` |
| `version` | the version that was installed when the command started |
| `new_version` | the version found, or now installed; absent when `up_to_date` |
| `ends_connections` | whether installing it ends (`available`) or ended (`installed`) a VPN connection; absent when `up_to_date`. Always `false` on the Mac: the helper keeps the connections while the app is replaced |
| `last_update` | Windows only, with `--check`: how the last installer that `update` or the app started ended: `version`, `at` (UTC), `status` (`installing`, `installed`, `failed`) and, once it ended, `exit_code` of the installer. Absent when there was none, or when a failed one no longer matters. It also stands beside `error` when `--check` gets no answer from GitHub, because that update may be why there is no network |

Exit code: 0 for `up_to_date` and `installed`, 8 for `available`. Everything else is an [error](#errors):
9 when it failed or cannot be done here, 4 when a question was answered no or could not be asked,
7 when PassTunnel did not close. `--yes` answers the question about a connection that would end, never one that
the system asks; on the Mac no connection ends, so there is no such question.

On the Mac the command stays until the app is replaced, so `installed` is the result, read from the app on the
disk. On Windows the command is one of the files that are replaced: it ends with `installing` (exit code 10), and
the next `update --check` tells in `last_update` how that went.

## Commands

### Copying to the clipboard

`passtunnel copy ID username|password|code` writes only to the clipboard. It has no `--json` option,
prints no value and exits 0 on success. Errors go to stderr. `username` and `password` are available
only for accounts. `code` works for any profile using TOTP. The clipboard clears on the same timer as
`code -c`. An account with `require_auth=always` requires confirmation for the password and code.

- Exit 2 (`invalid_argument`) covers an unknown field, a VPN user name or password, an empty user name,
  a profile without TOTP enabled, or a missing clipboard tool on Linux.
- Exit 3 (`profile_not_found`) means the ID does not exist.
- Exit 6 (`credentials_missing`) means the password is disabled or missing, or `otp_mode=totp` has no
  saved secret. `passtunnel code ID` makes the same distinction between a disabled code and a missing secret.
- Confirmation failures use exit 4 (`auth_cancelled` or `auth_unavailable`). Secret store failures use
  exit 1 (`keychain_error`).

### JSON results

| Command | `--json` result |
|---|---|
| `status` | array of ProfileStatus |
| `status ID` | ProfileStatus (exit 3 when not connected) |
| `connect [ID] [--force] [--wait] [--timeout S]` | ProfileStatus after connecting, with [`warnings`](#connectwarning) when tunnels overlap; already connected: its status |
| `disconnect [ID] [--wait] [--timeout S]` | ProfileStatus |
| `disconnect --all [--wait]` | array of ProfileStatus |
| `toggle [ID]` | ProfileStatus |
| `code [ID] [-c]` | `{"profile": "work", "code": "123456", "remaining": 17, "period": 30}` |
| `list` | array of ProfileSummary |
| `show ID` | `{"profile": {…settings…}, "is_default", "password_saved", "totp_saved", "password_encrypted", "totp_encrypted", "config_file", "remote", "connect_refusal"}` (a Cisco AnyConnect profile's settings also have `usergroup`, `authgroup`, `server_cert` and `tls_only`, a Palo Alto GlobalProtect profile's `gateway`, `skip_portal`, `server_cert`, `gateway_server_cert` and `tls_only`; `connect_refusal` only where this system cannot connect it) |
| `set ID key=value…` | the `show` object after the change |
| `add NAME --type T [--server URL]` | ProfileSummary of the new profile. `T`: `openvpn`, `forti`, `anyconnect`, `globalprotect` or `code` (an account with optional credentials and TOTP, no VPN); `--server https://vpn.example.com[:port][/usergroup]` (Cisco AnyConnect) sets `host`, `port` and `usergroup`, and `--server [https://]vpn.example.com[:port]` (Palo Alto GlobalProtect, no path) sets `host` and `port`; an address that is not one (another scheme, user info, a query or fragment, a bad port, a path that is not a user group, any path for GlobalProtect) is a usage error that never repeats the value. Where the type cannot connect (Cisco AnyConnect and Palo Alto GlobalProtect on a macOS older than 15.4) it fails with its `config_invalid` error and creates nothing. |
| `import FILE` | ProfileSummary of the new profile with `skipped` (below) |
| `export ID [-o FILE]` | `{"id": "work", "path": "/Users/alice/work.passtunnel"}` |
| `rm ID --yes` | `{"id": "work", "deleted": true}` |
| `secret ID password\|totp` | `{"id": "work", "secret": "totp", "saved": true, "encrypted": false}`, never the value or a code |
| `secret-store [STORE]` | Linux only: SecretStoreReport, after saving STORE when given (exit 1 when the store is not available) |
| `default [ID]` | `{"default": "work"}`; `null` and exit 1 when none is set |
| `pin ID`, `unpin ID` | ProfileSummary |
| `log ID [-n N]` | LogReport: `{"id": "work", "lines": […], "source": "raw", "truncated": false}`, the last N lines (at most 500) |
| `log ID --activity [-n N]` | LogReport with `"source": "activity"` and `events`, the last N events (at most 500) |
| `route TARGET` | [RouteReport](#routereport), also returned by `route_for` |
| `diagnose [--check-clock]` | DiagnoseReport; `--check-clock` asks the time server too (exit 0 also when that fails: `clock_error`) |
| `helper status` | HelperReport (exit 5 unless enabled, answering and current) |
| `update [--check] [--yes]` | [UpdateReport](#updatereport) (exit 8 when `--check` finds a newer version) |
| `version` | `{"version": "1.1.0", "build": "12", "app_path": "/Applications/PassTunnel.app", "helper_protocol_version": 6}` |

`import` adds `skipped` to the ProfileSummary: the lines of an `.ovpn` that PassTunnel left out of the
stored configuration (kept there as comments, see
[SECURITY.md](../SECURITY.md#importing-an-openvpn-configuration)); empty for a `.passtunnel` file.

```json
"skipped" : [
  {
    "directive" : "up",
    "line" : 5,
    "reason" : "program",
    "text" : "up /etc/openvpn/update-dns"
  }
]
```

`line` is the line number in the file; `directive` is the directive as the sanitizer names it (`up`,
`setenv PATH`); `text` is the line, trimmed, with control characters shown as `�` and cut to 232 bytes.
`reason` is one of `program` (runs a program), `script_security` (a level above 1),
`dns` (a DNS script), `process` (how OpenVPN runs, or a file it writes as root), `logging`,
`management`, `environment` (a `setenv` for scripts) and, on Windows only, `windows` (the service there leaves it out). A line that refuses the file fails the
command with `config_invalid` instead, its message listing every such line.

The file that `export` writes has no password and no TOTP secret, but the private key of the VPN. Only the user who has exported
it can read it.

`connect`, `disconnect` and `toggle` always waited for the result; `--wait` makes that explicit and
`--timeout` bounds it. A `connect` that runs out of time stops the half-started connection and
fails with `timeout`; a connection that was already on its way (started in the app or another
terminal) is left alone. The same goes for Ctrl-C on Windows. `log --json` drops OpenVPN's notes about PassTunnel's own management
polls and replaces anything that looks like a credential with `<redacted>`; `log -f` cannot be
combined with `--json` or, except on Windows, `--activity`. `helper install` and `helper uninstall` have no JSON output.

### Cisco AnyConnect profiles

```sh
passtunnel add Corp --type anyconnect --server https://vpn.example.com:8443/staff
passtunnel set corp username=sam authgroup=Employees tls_only=true set_dns=true
passtunnel secret corp password
passtunnel set corp server_cert=pin-sha256:…      # trust the server's key (check it first)
```

Keys of `set` and `show` besides the common ones: `host` (name or address, no scheme or port), `port` (default 443),
`usergroup` (the sign-in URL's path, `https://host/usergroup`), `authgroup` (matched against the server's group
list; empty takes the server's default), `server_cert` (`pin-sha256:` and the key's SHA-256 in base64; empty
verifies the server with the system's certificate authorities), `tls_only` (no DTLS), `set_dns` and `set_routes`
(as for FortiGate). `otp_delivery` is `separate` by default: the code is the answer to the server's second form
field. `password_mode` is `keychain` or `ask` (there is no certificate sign-in) and `trusted_cert` is FortiGate's alone
(`invalid_argument`). A host scan (Cisco Secure Desktop) is never run: `host_scan_required`. The aliases `user_group`
and `auth_group` work too. Nothing prints a password, a code or a session cookie.

### Palo Alto GlobalProtect profiles

```sh
passtunnel add Corp --type globalprotect --server https://vpn.example.com
passtunnel set corp username=sam gateway="Gateway 1" tls_only=true
passtunnel secret corp password
passtunnel set corp server_cert=pin-sha256:…      # the portal's key (check it first)
```

Keys of `set` and `show` besides the common ones: `host` and `port` (the portal, or with `skip_portal` the gateway),
`gateway` (a gateway's label as the portal lists it; empty takes the portal's choice, and fails with the list in
`failure.gateways` when the portal offers several), `skip_portal` (sign in to `host` as a gateway), `server_cert` (the
portal's, or the only server's, key as `pin-sha256:…`), `gateway_server_cert` (the gateway's key when it is not the
portal's), `tls_only` (no ESP), `set_dns`, `set_routes`, `otp_delivery` (`separate` by default) and the user name and
password keys. `usergroup`, `authgroup` and `trusted_cert` belong to other types (`invalid_argument`). Single sign-on
(SAML) is not supported: the connect fails with `failure.kind` `sso_required`. The gateway's request for a host
information report is never answered and is reported as the `hip_report_not_sent` notice of
[ProfileStatus](#profilestatus), also in the result of `connect --json` and the MCP tools. A rejected `--server` or
`set` value is never repeated in an error.

### Examples

```sh
# Connect, wait at most 90 s, fail instead of asking anything
passtunnel connect work --timeout 90 --no-input --json

# Is it up? (exit 0 connected, 3 not connected)
passtunnel status work --json | jq -r .ip

# Unattended: never show Touch ID; protected profiles fail with auth_unavailable (exit 4)
PASSTUNNEL_NO_INPUT=1 passtunnel connect work --no-auth-prompt --wait
```
