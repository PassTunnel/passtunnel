<div align="center">

# PassTunnel

**Connect your VPN without ever typing a one-time code again.**

PassTunnel is an open-source macOS app for OpenVPN, FortiGate SSL VPN, Cisco AnyConnect and Palo Alto GlobalProtect. It keeps
your TOTP secret in the Keychain and fills in the current code (and your password) every time you connect.

[![macOS 13+](https://img.shields.io/badge/macOS-13%2B-blue)](#install)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![Swift 5.10](https://img.shields.io/badge/Swift-5.10-orange)](Package.swift)
[![CI](https://github.com/passtunnel/passtunnel/actions/workflows/ci.yml/badge.svg?branch=dev)](https://github.com/passtunnel/passtunnel/actions/workflows/ci.yml)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/PassTunnel/passtunnel/badge)](https://scorecard.dev/viewer/?uri=github.com/PassTunnel/passtunnel)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/15779/badge)](https://www.bestpractices.dev/projects/15779)
[![OpenSSF Baseline](https://www.bestpractices.dev/projects/15779/baseline)](https://www.bestpractices.dev/projects/15779)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/main-dark.png">
  <img src="docs/images/main-light.png" width="640" alt="PassTunnel main window: a sidebar of VPN profiles with their state and live code, and the selected profile with its current code, what the server receives and its activity">
</picture>

[Website](https://passtunnel.github.io/) ·
[Features](#features) ·
[Install](#install) ·
[Quick start](#quick-start) ·
[Code format](#configuring-the-code-format) ·
[Cisco AnyConnect](#cisco-anyconnect) ·
[Palo Alto GlobalProtect](#palo-alto-globalprotect) ·
[CLI](#command-line) ·
[AI assistants](#use-with-ai-assistants-mcp) ·
[Agent skill](#agent-skill) ·
[FAQ](#faq) ·
[Security](SECURITY.md) ·
[Project](#project) ·
[Türkçe](#türkçe)

</div>

---

## Features

**One-time codes, handled**

- **No more typing codes.** The TOTP secret lives in the macOS Keychain; PassTunnel generates the
  code and sends it with your password when you click Connect. If 5 seconds or less are left in
  the current window, it waits for a fresh code instead of racing the clock (a setting, on by
  default). A code that was already sent is never sent again.
- **Any format your server expects.** Append, prepend, `password:code`, `password,code`, or a custom
  template with any literal text, or send the code separately (OpenVPN static challenge, FortiGate
  OTP field, Cisco AnyConnect's second password field). See [Configuring the code format](#configuring-the-code-format).
- **Authenticator-style main window.** The sidebar lists every profile with its state and live code;
  the selected one shows its code in large digits with a countdown ring, and what the server
  receives. Click the code to copy; the clipboard is cleared again after 1 minute (or 30 seconds, or
  2 minutes, in Settings), unless you copied something else meanwhile. Codes can be hidden until
  you click them.
- **QR import.** Drop a screenshot of your provider's QR code, choose an image or paste from the
  clipboard, or (macOS 14 and later) scan the QR code where it is on screen, for example in your
  browser, without saving a screenshot. Digits, period and algorithm (SHA-1/256/512) are read from the
  `otpauth://` link. Pasting a Base32 secret or an `otpauth://` link works too.
- **Auto-type (optional, off by default).** With global shortcuts on, ⌃⌥C types the current code into
  the focused field (also in the menu bar panel), for web portals and other places that still ask for it. Needs Accessibility
  permission, which is only requested when you turn the feature on.
- **Accounts without a VPN.** Choose **File → New Account…** or select **Account** when adding a QR code.
  Save a user name and password, a one-time code, or all three. Group related accounts in the sidebar
  and copy each field from the detail view or the row’s menu. **Require Touch ID** protects the
  password and the code. Saving an account in an older version that knows only codes clears its user
  name and password setting. Re-enter the password in this version to use it again.
- **Confirm with Touch ID (optional, per profile).** Touch ID or your Mac password before connecting
  and before showing codes (the command line can also set it to ask before connecting only); the saved
  secrets are then encrypted with a key in the Mac's Secure Enclave, so a one-click connect needs you,
  not just your unlocked Mac.

**VPN client**

- **OpenVPN, FortiGate SSL VPN, Cisco AnyConnect and Palo Alto GlobalProtect**, using
  bundled, signed copies of `openvpn`, `openfortivpn` and `openconnect`. Nothing else to install. Cisco
  AnyConnect and Palo Alto GlobalProtect need macOS 15.4 or later; see
  [Cisco AnyConnect](#cisco-anyconnect) and [Palo Alto GlobalProtect](#palo-alto-globalprotect).
- **Menu bar panel.** Every pinned or active profile with its state, live code and a switch to
  connect or disconnect, plus copy and type for the current code. A colored badge (five palettes)
  marks a profile that needs attention, with a red dot when a connection dropped unexpectedly.
- **Stays connected.** Optional auto-reconnect with backoff, a health check host inside the VPN,
  reconnect after wake, chosen profiles connected at login, and a reminder before a server-side
  session limit runs out.
- **Several VPNs at once**, each with its own status, log and settings.
- **Shareable profiles.** Export a `.passtunnel` file for your team. It never contains passwords,
  TOTP secrets or user names.
- **Command-line tool.** `passtunnel connect`, `passtunnel code -c`, `--json` output, stable exit
  codes and shell completions: the same features as the app.
- **Works with AI assistants.** `passtunnel mcp` is an MCP server, so Claude Code, Claude Desktop
  and other MCP clients can check your VPNs, read logs and diagnose problems. Read-only unless
  you allow connecting, and it never hands out passwords, secrets or codes. An
  [agent skill](#agent-skill) for Claude Code, Codex, Cursor and Gemini CLI teaches the assistant
  how to use it.
- **No sudoers rule, no admin password at every connect.** A small privileged helper, registered
  through macOS's own `SMAppService` and approved once, runs only the VPN tools signed and shipped
  inside the app, with sanitized configurations. See [SECURITY.md](SECURITY.md).
- **English and Turkish** user interface (follows your macOS language).

## How it works

```
PassTunnel.app ──XPC──▶ PassTunnelHelper (root) ──▶ bundled openvpn / openfortivpn / openconnect
  │  (code-signature checked)                             │
  ├─ Keychain: password + TOTP secret                     └─ management socket (OpenVPN),
  └─ ~/Library/Application Support/PassTunnel                log file, status ──▶ back to the app
```

1. You click **Connect**. The app reads your password and TOTP secret from the Keychain, computes
   the current code and builds what the server expects (for example `secret123456`).
2. The app hands the request to the privileged helper over XPC. The helper accepts only the signed
   PassTunnel app, checks that the profile folder belongs to you, sanitizes the OpenVPN config (or
   writes the openfortivpn config itself from typed fields) and starts the bundled tool, which it
   lets run only after checking the signature of the code that was actually loaded. For Cisco
   AnyConnect, the app signs in first (as you, not as root) and hands the helper only the resulting
   session cookie, which the helper uses to build the `openconnect` configuration itself.
3. The app follows the connection state (OpenVPN through a management socket that only your user
   can open, FortiGate and Cisco AnyConnect through the log) and shows it in the window and the menu bar.

The full security model, including what is *not* protected, is in [SECURITY.md](SECURITY.md). The
code layout is described in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Install

Requires **macOS 13 Ventura or later** on a Mac with **Apple silicon**. Cisco AnyConnect and Palo Alto GlobalProtect profiles
need **macOS 15.4 or later**; on an older macOS the rest of the app works as usual.

**Windows:** there is a beta for OpenVPN profiles, for Windows 11 and Windows 10 (version 1809 or later) on x64. [Download it and read what it needs](https://passtunnel.github.io/windows/). The rest of this section is about the Mac.

### Download

[Download the disk image](https://github.com/PassTunnel/passtunnel/releases/latest/download/PassTunnel.dmg),
open it and drag PassTunnel to **Applications**. Launch it from there: the helper can only be
installed from the Applications folder. The app is signed with a Developer ID and notarized by
Apple. What changed is in the
[release notes](https://github.com/PassTunnel/passtunnel/releases/latest).

PassTunnel keeps itself up to date (Settings → Updates, or `passtunnel update`); updates are signed and checked before
they are installed. After an update, the helper is updated automatically as soon as no VPN
connection is active (only when PassTunnel runs from the Applications folder).

### Homebrew

```sh
brew trust passtunnel/tap
brew install --cask passtunnel/tap/passtunnel
```

Since Homebrew 6, casks from third-party taps load only once you trust the tap, hence the first
line. The cask also links the `passtunnel` command. Updates arrive through the app itself, so
`brew upgrade` leaves it alone unless you run `brew upgrade --greedy`.

### Build from source

You need Xcode 15.3 or later (Swift 5.10, plus `xcstringstool` for the Turkish strings) and
[Homebrew](https://brew.sh), which provides the VPN tools that get bundled into the app:

```sh
brew install openvpn openfortivpn openconnect
git clone https://github.com/passtunnel/passtunnel.git
cd passtunnel
scripts/build-app.sh                  # → build/PassTunnel.app (ad-hoc signed)
```

`build-app.sh` builds a release binary, assembles the bundle, copies `openvpn`, `openfortivpn`,
`openconnect` (Cisco AnyConnect, Palo Alto GlobalProtect) and their libraries in (`scripts/bundle-tools.sh`, with their license files), compiles the helper with
the code-signature hashes of exactly these tools and libraries, and signs everything inside-out with
the hardened runtime. An ad-hoc build signs the app without library validation: an ad-hoc signature
has no Team ID, so macOS would otherwise refuse to load `Sparkle.framework` into it.

> [!IMPORTANT]
> The helper only talks to an app, and only runs tools, signed with the project's Developer ID Team ID.
> An **ad-hoc build is fine for the window, codes, QR import, profiles and the CLI, but cannot
> connect**. To connect with your own build, set `teamID` in
> [`Sources/PassTunnelShared/Identifiers.swift`](Sources/PassTunnelShared/Identifiers.swift) to your
> Team ID and sign with your certificate:
>
> ```sh
> scripts/build-app.sh --sign "Developer ID Application: Your Name (TEAMID)"
> ```
>
> Then move `build/PassTunnel.app` to `/Applications` before installing the helper.

## Quick start

Without any profile, the window opens on **Add your first VPN**:

1. **Install the helper.** The card at the bottom explains what it is for. Click *Install Helper*,
   then turn PassTunnel on in **System Settings → General → Login Items** (macOS asks once). You
   can also do this later from **Settings → Helper**. If you check *Install and repair the helper
   automatically* (off by default), PassTunnel installs it now, or on its own the first time you
   connect without it after opening PassTunnel, and connects if you approve it within 5 minutes;
   macOS still asks in Login Items.
2. **Add a VPN.** Drop a file on the dashed area, or pick one of the other ways in.

<p align="center">
  <img src="docs/images/first-run-light.png" width="520" alt="First run: Add your first VPN, with a drop area for .passtunnel and .ovpn files, three ways to add a profile and an Install the helper card">
</p>

### Add a profile

Click **+** at the bottom of the sidebar (the same view, titled **Add a VPN**), or drop a file onto
the window. The File menu has the same items:

| You have… | Do this |
|---|---|
| An OpenVPN file (`.ovpn` / `.conf`) | Drop it on the dashed area or **Choose File…** (File → **Import .ovpn…**). You see a review of what is in the file before anything is saved; files it references (`ca ca.crt`, `tls-auth ta.key 1`, …) are embedded automatically. |
| A FortiGate gateway | **Enter details by hand**, choose FortiGate (File → **New FortiGate Profile…**), then enter host and port and **Fetch fingerprint** to pin the gateway certificate (SHA-256). |
| A `.passtunnel` file from a colleague | Double-click it (or open it from AirDrop), or drop it on the window. Then add your own user name, password and TOTP secret. |
| A Cisco AnyConnect server | **Enter details by hand**, choose Cisco AnyConnect (File → **New Cisco AnyConnect Profile…**), then paste the address your IT team gave you, for example `https://vpn.example.com/staff`. See [Cisco AnyConnect](#cisco-anyconnect). |
| A Palo Alto GlobalProtect portal | **Enter details by hand**, choose Palo Alto GlobalProtect (File → **New Palo Alto GlobalProtect Profile…**), then enter the portal's address, for example `vpn.example.com`. See [Palo Alto GlobalProtect](#palo-alto-globalprotect). |
| A QR code for your authenticator | **Scan a QR code on screen** (macOS 14 and later) or **Use a QR image**, or drop the screenshot onto the window or the editor. |

Then open the profile editor (**Edit** in the toolbar):

- **First card (no heading):** name, user name (leave empty to be asked each time) and password, saved in the Keychain.
  Under **Advanced** the password can be asked each time instead, or not used (certificate-only OpenVPN).
- **Client certificate:** All four VPN types support `.p12`, `.pfx` and PEM files. For OpenVPN, include
  the certificate and key in the configuration you import. For FortiGate SSL VPN, Cisco AnyConnect
  and GlobalProtect, use **Choose…** in the editor to add a certificate alongside your usual sign-in
  details. If the PEM key is separate, select it under **Private key**. For a locked file, enter the
  passphrase and choose **Unlock**. PassTunnel cannot use smart cards, tokens or private keys that
  cannot be exported from the macOS Keychain. GlobalProtect gateways that request the certificate
  again during tunnel setup are unsupported.
- **One-time code:** **Scan QR on screen** (macOS 14 and later), choose the QR code image or paste the
  secret (or drop the screenshot on the card),
  and compare the live code with your phone before saving. **Code format** sets how the code is sent;
  *Server receives* shows the result, with the password masked. Under **Advanced** the code can be asked
  each time or not used.

<p align="center">
  <img src="docs/images/editor-code-light.png" width="660" alt="Profile editor: name, configuration, user name and password; the one-time code with its live code; the Append format and what the server receives, with the password masked; switches for Touch ID and reconnecting">
</p>

Secrets are written to the Keychain only when you press **Save**.

### Connect

Click **Connect**. If the profile needs something that is not stored (for example, a password set to
*Ask each time*), a small sheet asks for just that, with the code already filled in.

Select a profile in the sidebar and click **Connect**; a failure explains what went wrong and
offers **Try again**. The menu bar panel does the same from anywhere: a switch per pinned or active
profile, with its live code, and copy items for the current code (Type code too while auto-type is on):

<p align="center">
  <img src="docs/images/menubar-panel-light.png" width="300" alt="Menu bar panel, light: three profiles with state, code and a switch, then copy, open, settings and quit items">
  &nbsp;
  <img src="docs/images/menubar-panel-dark.png" width="300" alt="Menu bar panel, dark">
</p>

Optional global shortcuts (**Settings → Shortcuts**, off by default): **⌃⌥V** connects or
disconnects the default profile, **⌃⌥C** copies the current code, or types it when auto-type is on.

<p align="center">
  <img src="docs/images/settings-general-light.png" width="400" alt="Settings, General: open at login, Dock icon, hide codes, clear copied code, connection and notification options, Touch ID timeout, appearance, command-line tool">
</p>

## Configuring the code format

Servers disagree on how the one-time code should arrive. Choose it per profile in the editor's
**Code format** popup.

**With the password** (Append, Prepend, password:code, password,code, Custom template): the code and
password are joined into one password using a template. `{password}` and `{otp}` are replaced; any other text is sent as typed. The template must
contain `{otp}`; `{password}` is optional.

With the password `secret` and the code `123456`:

| Format | Template | Sent as password |
|---|---|---|
| Append (default) | `{password}{otp}` | `secret123456` |
| Prepend | `{otp}{password}` | `123456secret` |
| Password:code | `{password}:{otp}` | `secret:123456` |
| Password,code | `{password},{otp}` | `secret,123456` |
| Custom | `{password}#{otp}` | `secret#123456` |
| Custom (code only) | `{otp}` | `123456` |

**Sent separately**: the password and the code are sent on their own:

- **OpenVPN:** as a static-challenge response (`SCRV1:…`). PassTunnel selects this automatically
  when the imported `.ovpn` contains `static-challenge`.
- **FortiGate:** in openfortivpn's separate OTP field. This is the default for new FortiGate
  profiles.
- **Cisco AnyConnect:** as the answer to the server's second password field. This is the default for
  new Cisco AnyConnect profiles; for a server that wants one field, choose a format that joins them.

As you change the format, the editor's *Server receives* shows the result with the profile's user
name and the live code; the password is always masked.

## Cisco AnyConnect

PassTunnel connects to servers that speak the Cisco AnyConnect protocol through the bundled
`openconnect`, with a user name, a password and, if the server asks for one, a one-time code. You can also
add a client certificate from a file. It needs **macOS 15.4 or later**; the rest of the app still runs on macOS 13.

**Add a profile.** Click **+**, choose **Enter details by hand**, then **Cisco AnyConnect** (or File →
**New Cisco AnyConnect Profile…**). In **Server**, paste the address as your IT team gave it,
`https://vpn.example.com[:port][/group]`; PassTunnel fills in the host, port and user group from it.
**Group** is the group the server offers at sign-in; leave it empty for the server's default. Add the
user name and password, and the TOTP secret as for any other profile. Under **Advanced**, the profile can
also ask for the password each time, or use TLS only (no DTLS).

**The one-time code** is sent as the answer to the server's second password field by default, which is
what most AnyConnect servers ask for. If yours wants the code inside the password, choose Append,
Prepend or a custom template in **Code format** ([see above](#configuring-the-code-format)).

**Trust the server.** If the server's certificate is signed by an authority your Mac trusts, there is
nothing to do. For a self-signed certificate or a private authority, **Fetch Fingerprint** in the editor
reads the server's key and asks whether to trust it; compare the fingerprint with the one your IT team
published first. Without it, the first connect stops at **Server not trusted** with the key shown and a
**Trust This Server…** button that asks the same question. PassTunnel then saves only that key
(`pin-sha256:…`) in the profile and accepts no other key from that server; if the server later presents a
different one, it warns instead of connecting.

**Not supported:**

- Sign-in through a web browser (SAML / single sign-on).
- Host scan: Cisco Secure Desktop, HIP and TNCC. PassTunnel never runs it; the connect stops at **Host
  scan required**. Ask your IT team whether your account can
  sign in without it.
- RSA SecurID tokens.
- A server that sends you to a different host after the sign-in.

**On the network.** The server's routes and DNS servers are applied when the tunnel comes up and removed
when it ends. Local networks stay local: a route from the server that lies inside a network your Mac is
attached to (your home or office LAN) is skipped, so a server cannot take over part of it. When all
traffic goes through the tunnel and the server assigns no IPv6 address, IPv6 is blocked so that it
cannot bypass the tunnel.

On a Mac with macOS 13 to 15.3, **Cisco AnyConnect** is shown in the type list as *Requires macOS 15.4
or later*. An existing or imported profile is listed with the same note and can still be shared or
deleted. On Linux, `passtunneld` uses the distribution's `openconnect` 9.01 or later (Ubuntu 22.04's
8.20 is too old); see [docs/LINUX.md](docs/LINUX.md#cisco-anyconnect).

The command line has the same: [`passtunnel add --type anyconnect`](#command-line) below.

## Palo Alto GlobalProtect

PassTunnel connects to Palo Alto GlobalProtect through the bundled `openconnect`, with a user name, a
password and, if the portal or gateway asks for one, a one-time code. You can also add a client
certificate from a file for sign-in. It needs **macOS 15.4 or later**; the rest of the app still runs on macOS 13.

**Add a profile.** Click **+**, choose **Enter details by hand**, then **Palo Alto GlobalProtect** (or File →
**New Palo Alto GlobalProtect Profile…**). In **Server**, enter the portal's address as your IT
team gave it, `[https://]host[:port]` without a path (for example `vpn.example.com`). A portal usually
names a gateway; if it lists several, the first connect stops at **Choose a gateway** and lists them, or set
**Gateway** in the profile. **Skip the portal** signs in to one gateway directly. Add the user name and
password, and the TOTP secret as for any other profile. Under **Advanced**, **Use TLS only** turns off
ESP (the UDP tunnel) so the tunnel runs over HTTPS only.

**The one-time code** is answered to the portal or gateway that asks for it. When both ask and the portal
gives no cookie to spare the second sign-in, PassTunnel waits for the next time window and answers the
gateway with that code, so the same code is never sent twice. If your server wants the code inside the
password, choose Append, Prepend or a custom template in **Code format**
([see above](#configuring-the-code-format)).

**Trust the server.** As for Cisco AnyConnect, a certificate signed by an authority your Mac trusts needs
nothing. Otherwise **Fetch Fingerprint** pins the portal's key, and the gateway, which is often another host,
is pinned with **Trust This Gateway…** on the failure card (it shows the gateway's key, and the portal's if
none is pinned yet, and asks first). Compare the fingerprints with the ones your IT team published.

**Not supported:**

- Sign-in through a web browser (SAML / single sign-on). The connect stops at **Single sign-on required**
  before anything is sent.
- Host information profile (HIP). PassTunnel never runs a HIP script. The connection goes on without a
  report, and the gateway may limit what you can reach or end the session; PassTunnel shows a notice that
  access may be limited. Ask your IT team if that happens.
- Gateways that ask for the client certificate again during tunnel setup.
- Pulse/Ivanti and other types (see the [roadmap](ROADMAP.md)).

**On the network.** The gateway's routes and DNS are applied when the tunnel comes up and removed when it
ends, with the same rules as Cisco AnyConnect: routes inside a network your Mac is attached to stay local,
and IPv6 is blocked in a full tunnel when the gateway assigns no IPv6 address.

On a Mac with macOS 13 to 15.3, the type is shown as *Requires macOS 15.4 or later*; existing profiles can
be shared and deleted but not connected. On Linux, `passtunneld` uses the distribution's `openconnect`
**9.11 or later** for GlobalProtect (9.01 or later for Cisco AnyConnect); see
[docs/LINUX.md](docs/LINUX.md#palo-alto-globalprotect). The command line has the same:
[`passtunnel add --type globalprotect`](#command-line) below.

## Command line

Install the `passtunnel` command from **Settings → General → Command-line tool**. It is a symlink to
the app binary in `/usr/local/bin`, or in `~/.local/bin` if that folder is not writable. Profile IDs
are derived from the profile name (`Work` → `work`).

On Windows the installer puts `passtunnel` on the PATH. It connects, disconnects, sets up profiles, and shows the status,
codes and logs with the same words; [what it has there](docs/WINDOWS_APP.md#command-line). The rest of this section is about the Mac.

```sh
passtunnel                          # status of all profiles
passtunnel connect                  # connect the default profile
passtunnel connect work             # connect a specific profile
passtunnel code work -c             # print the live code and seconds left, copy it (for 1 min by default)
passtunnel status work --json       # exit code 3 when not connected
passtunnel disconnect --all

passtunnel import ~/Downloads/work.ovpn --name Work
passtunnel secret work password     # prompts without echo
pbpaste | passtunnel secret work totp      # Base32 secret or otpauth:// link from stdin
passtunnel set work otp_mode=totp otp_template=prepend
passtunnel set work otp_template='{password}:{otp}'
passtunnel set work auto_reconnect=true health_host=10.0.0.1

passtunnel add Lab --type forti
passtunnel set lab host=203.0.113.10 port=443 username=sam

passtunnel add Corp --type anyconnect --server https://vpn.example.com/staff   # Cisco AnyConnect, macOS 15.4 or later
passtunnel set corp username=sam authgroup=Employees
passtunnel set corp server_cert=pin-sha256:…    # trust the server's key (compare it first)

passtunnel add Gp --type globalprotect --server vpn.example.com   # Palo Alto GlobalProtect, macOS 15.4 or later
passtunnel set gp username=sam gateway=Gateway1

passtunnel add Personal --type code          # an account without a VPN
passtunnel set personal username=user-1 otp_mode=none
passtunnel secret personal password          # prompts without echo
passtunnel copy personal username
passtunnel copy personal password            # copies without printing
passtunnel secret personal totp              # optional, enables code generation
passtunnel code personal -c

passtunnel log work -f
passtunnel log work --activity                # what PassTunnel did: connecting, codes, sign-in, drops
passtunnel helper status
passtunnel route 203.0.113.10 --json           # the route, interface, and any matching VPN profile
passtunnel diagnose --check-clock             # what would stop a connect; is the clock off?
passtunnel update                             # install the newest version; --check only looks
passtunnel completion zsh > ~/.zfunc/_passtunnel
```

`passtunnel set ID key=value…` accepts the editor settings and the sidebar group. Use
`passtunnel set ID group=Work` to join or create a group and `passtunnel set ID group=` to leave it.
`passtunnel help set` lists the keys and `passtunnel help` lists all commands.

**For scripts:** every command takes `--json` (results on stdout, errors as
`{"error":{"code":…,"message":…}}`), `--no-input` (never ask on the terminal; also
`PASSTUNNEL_NO_INPUT=1`) and `--no-auth-prompt` (fail instead of showing Touch ID);
`connect --wait --timeout 90` bounds the wait. Exit codes: `0` ok, `1` error, `2` usage, `3` not
found or not connected, `4` confirmation cancelled or not possible, `5` helper missing or outdated,
`6` connection failed, `7` timeout, `8` `update --check` found a newer version, `9` update failed. The objects and codes are described in
[docs/CLI-JSON.md](docs/CLI-JSON.md).

```sh
passtunnel connect work --timeout 90 --no-input --json
passtunnel status --json | jq '.[] | select(.state == "connected") | .id'
```

## Use with AI assistants (MCP)

`passtunnel mcp` runs a [Model Context Protocol](https://modelcontextprotocol.io) server on
standard input and output, so an AI assistant can answer “is my VPN up?”, read the log of a failed
connection and tell you what is wrong.

[![Install in Cursor](https://cursor.com/deeplink/mcp-install-dark.svg)](https://cursor.com/en/install-mcp?name=passtunnel&config=eyJjb21tYW5kIjoiL0FwcGxpY2F0aW9ucy9QYXNzVHVubmVsLmFwcC9Db250ZW50cy9NYWNPUy9QYXNzVHVubmVsIiwiYXJncyI6WyJtY3AiXX0%3D) [![Install in VS Code](https://img.shields.io/badge/VS_Code-Install_PassTunnel_MCP-0098FF?logo=visualstudiocode&logoColor=white)](https://insiders.vscode.dev/redirect?url=vscode%3Amcp%2Finstall%3F%257B%2522name%2522%253A%2522passtunnel%2522%252C%2522command%2522%253A%2522%2FApplications%2FPassTunnel.app%2FContents%2FMacOS%2FPassTunnel%2522%252C%2522args%2522%253A%255B%2522mcp%2522%255D%257D)

[![passtunnel MCP server – quality and maintenance score on Glama](https://glama.ai/mcp/servers/PassTunnel/passtunnel/badges/card.svg)](https://glama.ai/mcp/servers/PassTunnel/passtunnel)
[![Listed on mcpservers.org](https://mcpservers.org/badge.svg)](https://mcpservers.org/servers/passtunnel/passtunnel)

| Tool | What it does |
|---|---|
| `list_profiles` | Profiles with type, state, whether connecting asks for Touch ID, auto-reconnect, connect at login, and OpenVPN route settings |
| `get_status` | State, tunnel IP, since when, last error and why (sign-in rejected, server unreachable or not found, …; whether the sign-in was sent); whether the helper is installed and current |
| `route_for` | Read-only route, interface and gateway for an address, network or host name, with any matching connected profile or configured bypass entry |
| `get_logs` | The last lines (up to 500) of a profile's VPN log, with anything that looks like a credential redacted; with `source: "activity"`, what PassTunnel did instead (connecting, code waits, sign-in accepted or rejected, drops), without passwords or code digits |
| `diagnose` | App version and location, helper state, whether each bundled VPN tool starts on this macOS version (run with `--version`), whether the Mac is online and over what network (the system's own view, nothing is contacted), and per profile whether config, server and saved credentials are in place and the last clock measurement; routes to a VPN server or a network left behind through a router of another network and, on the Mac, a VPN's DNS left on a network service; with `check_clock`, also asks Apple's time server how far the clock is off |
| `connect`, `disconnect` | Only with `--allow-connect` |

**Read-only by default.** Without `--allow-connect` the assistant can look, not act. With it, it
can connect and disconnect profiles; a profile with *Confirm with Touch ID* still shows the Touch
ID prompt on your Mac, and nothing happens until you confirm. There is no tool for codes,
passwords or secrets, and none that creates, changes or deletes profiles. The server gets the same
access as the `passtunnel` command; see [SECURITY.md](SECURITY.md#mcp-server-and-automation) for
what that means, including prompt injection.

**Claude Code** (uses your shell's `PATH`; the `passtunnel` command comes with the Homebrew cask, or
from Settings → General → Command-line tool):

```sh
claude mcp add passtunnel -- passtunnel mcp                   # read-only
claude mcp add passtunnel -- passtunnel mcp --allow-connect   # may also connect and disconnect
```

Without the `passtunnel` command, use the app binary directly:

```sh
claude mcp add passtunnel -- /Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp
```

**Claude Desktop:** download `PassTunnel-mcp-<version>.mcpb` from the
[latest release](https://github.com/passtunnel/passtunnel/releases/latest) and double-click it;
Claude Desktop opens the MCP bundle and installs it. Its setting *Allow connect and disconnect*
(off by default) adds `--allow-connect`. The bundle holds only a launcher for the server built into
the app, so PassTunnel must be installed in `/Applications`; without it the server stops with an
install hint. The same bundle is the package of PassTunnel's
[MCP Registry](https://registry.modelcontextprotocol.io) entry, `io.github.PassTunnel/passtunnel`.

Or configure it by hand. Claude Desktop starts servers without your shell's `PATH`, so give the full
path. In `~/Library/Application Support/Claude/claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "passtunnel": {
      "command": "/Applications/PassTunnel.app/Contents/MacOS/PassTunnel",
      "args": ["mcp"]
    }
  }
}
```

**Codex** (the CLI, the IDE extension and the desktop app share `~/.codex/config.toml`):

```sh
codex mcp add passtunnel -- /Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp
```

**Gemini CLI** (`-s user` writes `~/.gemini/settings.json`; without it the entry goes to the
project's `.gemini/settings.json`):

```sh
gemini mcp add -s user passtunnel /Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp
```

**Cursor:** the button above, or the same `mcpServers` entry as for Claude Desktop in
`~/.cursor/mcp.json`.

The Cursor and VS Code buttons above add the same read-only entry. Add `"--allow-connect"` to `args` to allow connecting. Other MCP clients work the same way: the
command is the app binary (or `passtunnel`), the argument `mcp`. Diagnostics go to stderr. The
server speaks MCP 2026-07-28 and, for clients that start with an `initialize` handshake,
2025-11-25 back to 2024-11-05.

## Agent skill

[`skills/passtunnel/SKILL.md`](skills/passtunnel/SKILL.md) is an agent skill in the
[Agent Skills](https://agentskills.io) format for Claude Code, Codex, Cursor and Gemini CLI. It tells
the assistant when and how to check, connect, disconnect and troubleshoot your VPNs: with the MCP
tools above for state, logs and diagnosis, and with the `passtunnel` command (`--json`,
`--no-input`, the exit codes) for a one-time code you ask for, or when no MCP server is added. When
the server is read-only, it asks you before connecting or disconnecting through the command line.
It never asks for or prints passwords or TOTP secrets, shows a one-time code only when you ask for
it, connects and disconnects only when you ask (a Touch ID-protected profile may still ask on your
Mac), and changes no profile unless you ask.

Each client reads skills from its own folder:

| Client | Skill folder |
|---|---|
| Claude Code | `~/.claude/skills/passtunnel` |
| Codex | `~/.agents/skills/passtunnel` |
| Gemini CLI | `~/.agents/skills/passtunnel` (or `~/.gemini/skills/passtunnel`) |
| Cursor | `~/.cursor/skills/passtunnel` (recent versions also read `~/.agents/skills`) |

Install it for all four with the [`skills`](https://github.com/vercel-labs/skills) command (needs
Node.js; leave out the clients you do not use). It puts the skill in `~/.agents/skills/passtunnel`
and links it into `~/.claude/skills` for Claude Code:

```sh
npx skills add PassTunnel/passtunnel --skill passtunnel -g -a claude-code -a codex -a cursor -a gemini-cli
```

Without Node.js, download the file. This is for Claude Code; for another client, replace
`~/.claude/skills/passtunnel` with its folder. Run it again to update the skill.

```sh
curl -fsSL --create-dirs -o ~/.claude/skills/passtunnel/SKILL.md \
  https://raw.githubusercontent.com/PassTunnel/passtunnel/HEAD/skills/passtunnel/SKILL.md
```

Two clients have an installer of their own:

- **Gemini CLI:** `gemini skills install https://github.com/PassTunnel/passtunnel.git --path skills/passtunnel`
- **Codex:** in a Codex session, `$skill-installer install https://github.com/PassTunnel/passtunnel/tree/HEAD/skills/passtunnel`
  (into `~/.codex/skills/passtunnel`)

The client picks the skill up in a new session.

## Sharing profiles

**⋯ → Share…** (or `passtunnel export work -o work.passtunnel`) writes a `.passtunnel` file with
the connection settings, appearance, code format and, for OpenVPN, the configuration file.

It never contains your password, your TOTP secret or your user name; a user name and password or
proxy credentials embedded in the OpenVPN configuration are removed too. The recipient double-clicks
it (or opens it from AirDrop) and adds their own. The share excludes client certificates and keys added
in the profile editor. The embedded OpenVPN configuration can contain certificates and keys,
so the file is written with `0600` permissions; share it the way you would
share the `.ovpn` itself.

## FAQ

<details>
<summary><b>Does PassTunnel work on Windows?</b></summary>

Yes, as a [beta](https://passtunnel.github.io/windows/). It connects OpenVPN profiles, up to four at once, fills in the
one-time code and can reconnect after a drop, on Windows 11 and Windows 10 (version 1809 or later) with an x64 processor.
FortiGate, Cisco AnyConnect, Palo Alto GlobalProtect and the MCP server are only in the Mac app for now.
</details>

<details>
<summary><b>Why does PassTunnel need a privileged helper?</b></summary>

Creating a tunnel interface and changing routes and DNS requires root. Instead of asking for your
admin password at every connect or adding a sudoers rule, PassTunnel registers a small launchd
daemon with `SMAppService`, which you approve once in System Settings → General → Login Items. The
helper accepts requests only from the signed PassTunnel app, only runs the `openvpn`,
`openfortivpn` and `openconnect` that come with it (from a root-owned copy, together with their libraries), lets them
run only after checking their signature, and rejects dangerous OpenVPN directives. Details in [SECURITY.md](SECURITY.md).
</details>

<details>
<summary><b>Where are my password and TOTP secret stored?</b></summary>

In your login Keychain, as generic passwords with the service name `PassTunnel` (accounts
`<profile-id>/password` and `<profile-id>/totp`). They do not sync to iCloud Keychain; Migration
Assistant and backups carry them to a new Mac like the rest of your login keychain. A user name and
password embedded in an imported `.ovpn` are moved there too. Profile settings and OpenVPN
configurations are in
`~/Library/Application Support/PassTunnel/`, readable only by your user. Nothing is sent anywhere
except to your VPN server.
</details>

<details>
<summary><b>Which VPN types are supported?</b></summary>

OpenVPN (OpenVPN 2.x client configurations: user/password, certificate-only and static-challenge
setups), FortiGate SSL VPN (through openfortivpn) and Cisco AnyConnect (through openconnect, with a
password and a one-time code; macOS 15.4 or later) and Palo Alto GlobalProtect (also through
openconnect, with a password and a one-time code; macOS 15.4 or later).
All four support client certificates from `.p12`, `.pfx` or PEM files. Smart cards, tokens and keys
that cannot be exported from the macOS Keychain are unsupported. GlobalProtect gateways must not
ask for the certificate again during tunnel setup.
Pulse/Ivanti is on the [roadmap](ROADMAP.md). Other types can be added as new backends; see [Contributing](#contributing).
</details>

<details>
<summary><b>Why is Cisco AnyConnect or Palo Alto GlobalProtect greyed out?</b></summary>

The bundled `openconnect` needs macOS 15.4 or later, so on an older macOS the type is shown as
*Requires macOS 15.4 or later* and a Cisco AnyConnect or GlobalProtect profile can be listed, shared and
deleted but not connected or edited. PassTunnel itself still runs on macOS 13, with OpenVPN and FortiGate as usual.
</details>

<details>
<summary><b>My Cisco AnyConnect server asks me to sign in in a browser, or reports a host scan.</b></summary>

PassTunnel can use a file-based client certificate alongside your user name, password and one-time code.
Sign-in through a web page
(SAML / single sign-on) is not supported, and neither is the server's host scan (Cisco Secure Desktop,
HIP, TNCC): PassTunnel never downloads or runs it, stops the connection and shows **Host scan required**. Ask
your IT team whether your account can sign in with a password and code, or whether another group on the
server skips the host scan (the profile's **Group**).
</details>

<details>
<summary><b>My GlobalProtect portal asks for a browser sign-in, or the connection says access may be limited.</b></summary>

PassTunnel can use a file-based client certificate alongside your user name, password and one-time code.
A portal or gateway that signs in
through a web page (SAML / single sign-on) is refused before anything is sent (**Single sign-on required**).
When the gateway asks for a host information report (HIP), PassTunnel never sends one: the connection goes
on, the gateway may limit what you can reach, and the window says so. Ask your IT team whether your account
can sign in with a password and code and without the report.
[A report](https://github.com/PassTunnel/passtunnel/issues/new?template=globalprotect_report.md) of what you saw helps.
</details>

<details>
<summary><b>My .ovpn file is rejected. Why?</b></summary>

The helper runs OpenVPN as root, so it refuses directives that would run scripts, load plugins, or
read and write arbitrary files. When you import a file, lines whose only effect PassTunnel takes care
of itself (scripts such as `up` and `down` with `script-security 2`, `log`, `management`, `daemon`, …)
are skipped: you see them before the profile is added, and they stay in the saved configuration as
comments. Lines with a role in security (`tls-verify`, `plugin`, `config`, a `ca` file that is not
next to the `.ovpn`, …) still refuse the file, and the error lists every one. Files referenced at
import time are embedded automatically. The complete lists are in
[SECURITY.md](SECURITY.md#importing-an-openvpn-configuration).
</details>

<details>
<summary><b>My OpenVPN .p12 certificate does not load ("unsupported", "RC2-40-CBC"). Why?</b></summary>

Older PKCS#12 files are encrypted with RC2, which OpenSSL 3 and 4 only read through their legacy
provider. PassTunnel's OpenVPN loads no OpenSSL providers or modules (they would come from paths
outside the app), so such a file cannot be used as it is. Re-export it once with modern
encryption, using OpenSSL 3 (for example Homebrew's, `brew install openssl@3`; macOS's own
`/usr/bin/openssl` is LibreSSL and has no `-legacy` option):

```sh
OPENSSL="$(brew --prefix openssl@3)/bin/openssl"
"$OPENSSL" pkcs12 -legacy -in old.p12 -nodes -out temp.pem   # asks for the old password
"$OPENSSL" pkcs12 -export -in temp.pem -out new.p12          # asks for a new password
rm temp.pem                                                  # holds the unencrypted key
```

Then use `new.p12` in the configuration (or import the `.ovpn` again so it is embedded).
</details>

<details>
<summary><b>Does it work without a TOTP code?</b></summary>

Yes. Set the one-time code to *None* for a plain user/password or certificate-only VPN, or to *Ask
each time* if you use a hardware token or SMS.
</details>

<details>
<summary><b>Is there a VPN skill for Claude Code, Codex or other AI assistants?</b></summary>

Yes. [`skills/passtunnel`](skills/passtunnel/SKILL.md) is an agent skill for Claude Code, Codex,
Cursor and Gemini CLI that lets the assistant check, connect, disconnect and troubleshoot the Mac's
VPNs through PassTunnel, without ever handling passwords or TOTP secrets. Install it with
`npx skills add PassTunnel/passtunnel --skill passtunnel -g`, or see [Agent skill](#agent-skill) for
the other ways; add the [MCP server](#use-with-ai-assistants-mcp) too.
</details>

<details>
<summary><b>How do I uninstall PassTunnel completely?</b></summary>

1. **Disconnect** all profiles.
2. **Remove the helper:** Settings → Helper → *Remove Helper…*, or `passtunnel helper uninstall`.
   Do this *before* deleting the app.
3. **Turn off launch at login:** Settings → General → *Open at login, in the menu bar*. Check that nothing is left
   under System Settings → General → Login Items.
4. **Quit** PassTunnel and move `PassTunnel.app` to the Trash.
5. **Delete your data:**

   ```sh
   rm -rf ~/Library/Application\ Support/PassTunnel     # profiles, configs, logs, preferences
   defaults delete com.furkanprlk.passtunnel 2>/dev/null # open-at-login question
   rm -f /usr/local/bin/passtunnel ~/.local/bin/passtunnel   # CLI symlink, if installed
   ```

6. **Delete the Keychain items:** open Keychain Access and search for `PassTunnel`, or run

   ```sh
   while security delete-generic-password -s PassTunnel >/dev/null 2>&1; do :; done
   ```

   (Deleting a profile inside the app also removes its Keychain items.)

**With Homebrew**, `brew uninstall --zap --cask passtunnel` also deletes your data and the Keychain
items (steps 5 and 6). A plain `brew uninstall --cask passtunnel` keeps both.

The helper's runtime folder `/var/run/passtunnel` is root-owned and cleared at restart.
</details>

## Building and testing

```sh
swift build                 # debug build of the app, CLI and helper
swift test                  # unit tests
scripts/build-app.sh        # full app bundle in build/PassTunnel.app

# The portable library (PassTunnelKit) for iOS
xcodebuild -scheme PassTunnelKit -destination 'generic/platform=iOS Simulator' build
```

Releases (signing, notarization, the Sparkle feed and the Homebrew cask) are described in
[docs/RELEASING.md](docs/RELEASING.md).

Tests never touch your real data: they point `PASSTUNNEL_HOME` at a temporary folder and use a
throwaway Keychain service via `PASSTUNNEL_KEYCHAIN_SERVICE`.

**Screenshots.** The app can render its main screens to PNG files offscreen, with sample profiles,
a temporary support folder and a temporary Keychain service. Nothing is shown on screen and no VPN,
helper or system setting is touched:

```sh
swift build
PASSTUNNEL_RENDER=/tmp/passtunnel-shots "$(swift build --show-bin-path)/PassTunnel"
```

This writes the main window (light/dark, first run, every profile state, hidden and locked codes, the
import review, the error states), the credential sheet, the menu bar panel, the status item's badges for every
palette, every Settings tab, the profile editor states and the design system's tokens and components.
The images in [`docs/images`](docs/images) come from it.

## Contributing

Issues and pull requests are welcome. Please open an issue first for larger changes.

Work happens on `dev`: one branch per issue, a pull request into `dev` with a
[Conventional Commits](https://www.conventionalcommits.org/) title (`feat: …`, `fix: …`), squash-merged.
Merging `dev` into `main` releases. The workflow, title rules and checks are in
[CONTRIBUTING.md](CONTRIBUTING.md).

- Read [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) (targets, storage, helper protocol, security
  rules) and [docs/APP.md](docs/APP.md) (app and CLI behavior).
- **Adding a VPN type means adding a backend:** a new `VPNType` case, the profile fields it needs,
  a helper request whose configuration is rendered from typed fields or strictly validated, a tool
  bundled and signature-checked like `openvpn`/`openfortivpn`, and state tracking in
  `ConnectionManager`. Never let the helper run a client-supplied path or raw config.
- User-facing strings go through `String(localized:)` with a Turkish translation in
  `Sources/PassTunnel/Resources/Localizable.xcstrings`.
- A change to behavior the phone apps share (codes, otpauth links, OpenVPN configs, share files,
  slugs, profile merging) updates the golden cases in [`fixtures/`](fixtures/README.md) too.
- No third-party Swift dependencies besides Sparkle (updates) and swift-crypto (CryptoKit's API on
  Linux). Run `swift test` before sending a PR.

## Project

PassTunnel is maintained by one person, in the open.

- [GOVERNANCE.md](GOVERNANCE.md): how decisions are made, who does what, who holds which access, and
  the current bus factor.
- [ROADMAP.md](ROADMAP.md): what is planned for the next year, and what is not.
- [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md): the Contributor Covenant, and how to report conduct problems.
- [SECURITY.md](SECURITY.md): what is protected and what is not, supported versions, how to report a
  vulnerability and how reports are handled, and the cryptography used.
- [docs/ASSURANCE.md](docs/ASSURANCE.md): the assurance case (threat model, trust boundaries, design
  principles, weaknesses countered).
- [CONTRIBUTING.md](CONTRIBUTING.md): the workflow, coding standards, test policy and how to report bugs.

## Code signing policy

The Mac app is signed with an Apple Developer ID and notarized by Apple. The installer for Windows is not yet signed with a
certificate that Windows knows: PassTunnel is applying to SignPath Foundation, which signs open-source projects free
of charge. For the Windows versions that are signed:

- Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).
- Only files that GitHub Actions built from this repository are signed.
- Committer and reviewer: [Furkan Parlak](https://github.com/Furkanprlk). Changes from other people are reviewed before they are merged.
- Approver: [Furkan Parlak](https://github.com/Furkanprlk), who approves the signing of every release by hand.
- [Privacy policy](https://passtunnel.github.io/privacy/).

The same policy is on the [Windows page](https://passtunnel.github.io/windows/#code-signing).

## License

PassTunnel is released under the [MIT License](LICENSE). Copyright © 2026 Furkanprlk.

The app bundles `openvpn` (GPL-2.0), `openfortivpn` (GPL-3.0) and their libraries (OpenSSL, LZO,
LZ4, pkcs11-helper), and `openconnect` (LGPL-2.1) with its libraries (GnuTLS, nettle,
GMP and others, mostly LGPL). They are separate programs distributed alongside PassTunnel under their own
licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Their full license texts are inside
the app in `Contents/Resources/licenses` and under **Settings → Helper → Show Licenses…**.

PassTunnel is not affiliated with OpenVPN Inc., Fortinet, Cisco or Palo Alto Networks. OpenVPN, FortiGate,
Cisco AnyConnect and Palo Alto GlobalProtect are trademarks of their respective owners.

---

## Türkçe

**PassTunnel**, Apple silicon Mac'lerde macOS 13 ve üzeri için açık kaynaklı bir VPN uygulamasıdır. OpenVPN, FortiGate SSL
VPN, Cisco AnyConnect ve Palo Alto GlobalProtect bağlantılarını tek tıkla açar (Cisco AnyConnect ve GlobalProtect için macOS 15.4 ve üzeri gerekir; parola ve tek kullanımlık kod
ile oturum açılır, tarayıcıyla (SAML) oturum açma desteklenmez; GlobalProtect sizin için nasıl çalıştığını [bildirirseniz](https://github.com/PassTunnel/passtunnel/issues/new?template=globalprotect_report.md) sevinirim). TOTP anahtarınız Anahtar Zinciri'nde (Keychain) durur; PassTunnel
bağlanırken o anki tek kullanımlık kodu ve parolanızı sizin yerinize gönderir. Telefondan kod bakıp
yazmanız gerekmez.

Mac’te dört VPN türü de `.p12`, `.pfx` veya PEM dosyasından istemci sertifikası kullanabilir. Akıllı kartlar,
token’lar ve macOS Anahtar Zinciri’nden dışa aktarılamayan özel anahtarlar desteklenmez. Tünel
kurulurken sertifikayı yeniden isteyen GlobalProtect ağ geçitleriyle bağlantı kurulamaz.

**Windows:** OpenVPN profilleri için bir beta var; x64 işlemcili Windows 11 ve Windows 10 (1809 ve sonrası) ile çalışır.
[İndirin ve gerekenleri okuyun (İngilizce)](https://passtunnel.github.io/windows/). Buradaki diğer bilgiler Mac içindir.

Kodun nasıl gönderileceğini profil başına seçebilirsiniz: parolanın sonuna veya başına eklenmiş,
`parola:kod` gibi ayraçlı, kendi şablonunuzla ya da ayrı bir alan olarak. Ana pencere bir
authenticator uygulaması gibi canlı kodları gösterir. Menü çubuğundaki panelde her profilin durumu ve kodu görünür, bağlantı koparsa renkli bir rozet uyarır. QR kodu ekran görüntüsünden okunur. Profilleri kimlik bilgisi içermeyen `.passtunnel`
dosyalarıyla ekibinizle paylaşabilir, aynı işlemleri `passtunnel` komut satırı aracıyla da
yapabilirsiniz. `passtunnel mcp` ile Claude gibi yapay zekâ asistanları VPN durumunu okuyabilir ve
sorunları teşhis edebilir (varsayılan olarak yalnızca okur; parola, anahtar ya da kod vermez).
İsterseniz profil başına “Bağlanmadan önce Touch ID iste” seçeneğini açın: PassTunnel bağlanmadan
ve kodları göstermeden önce Touch ID ya da Mac parolanızla onay ister ve kayıtlı parola ile TOTP anahtarını
Mac'in Secure Enclave'indeki bir anahtarla şifreler. Arayüz Türkçe ve İngilizcedir ve macOS dilinizi izler.

**Kurulum:** İmzalı ve notarize edilmiş
[disk görüntüsünü indirin](https://github.com/PassTunnel/passtunnel/releases/latest/download/PassTunnel.dmg),
açın ve PassTunnel’ı **Uygulamalar** klasörüne sürükleyin
([sürüm notları](https://github.com/PassTunnel/passtunnel/releases/latest)) ya da Homebrew ile kurun:
`brew trust passtunnel/tap`, ardından `brew install --cask passtunnel/tap/passtunnel` (Homebrew 6
ve sonrası, üçüncü taraf bir tap'teki cask'ı ancak o tap'e güvendiğinizde yükler). Uygulama kendini
güncel tutar (Ayarlar → Güncellemeler). Kaynaktan derlemek için yukarıdaki
[Build from source](#build-from-source) bölümüne bakın.

İlk açılışta, VPN araçlarını yönetici yetkisiyle çalıştıran küçük yardımcıyı (helper) kurmanız
istenir. Bunu Sistem Ayarları → Genel → Giriş Öğeleri'nden bir kez onaylarsınız. Yardımcı yalnızca
uygulamanın içindeki imzalı `openvpn` ve `openfortivpn` kopyalarını çalıştırır; sudoers kuralı
gerekmez. Güvenlik modeli için [SECURITY.md](SECURITY.md), diğer her şey için bu belgenin İngilizce
bölümlerine bakın.

**Proje:** yönetim modeli için [GOVERNANCE.md](GOVERNANCE.md), yol haritası için [ROADMAP.md](ROADMAP.md),
davranış kuralları için [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md), güvence analizi için
[docs/ASSURANCE.md](docs/ASSURANCE.md), katkı kuralları için [CONTRIBUTING.md](CONTRIBUTING.md)
(belgeler İngilizcedir).
