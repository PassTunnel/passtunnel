# Website

The project website is a static site in [`site/`](../site), published with GitHub Pages at
<https://passtunnel.github.io/>. Its main page explains what PassTunnel does, how to install it, the
CLI and MCP setup and the security model. The [user guide](https://passtunnel.github.io/guide/)
links to separate guides for [automatic reconnect](https://passtunnel.github.io/guide/reconnect/)
and the [MCP server](https://passtunnel.github.io/guide/mcp/). The [comparison page](https://passtunnel.github.io/compare/)
explains when to keep the vendor’s VPN client. The site also serves the
[privacy policy](https://passtunnel.github.io/privacy/) and `llms.txt` for tools that read it. The
main page also exists in Turkish (<https://passtunnel.github.io/tr/>, see [Turkish page](#turkish-page)).
Every page describes itself to search engines and other tools with structured data (see
[Structured data and search](#structured-data-and-search)).

This document is the spec for the site: what is on it, the rules it follows and how it is
maintained. The code in `site/` is the source of truth for the exact look.

## Rules

- **Static and self-contained.** Plain HTML, one stylesheet, three small vanilla scripts. No
  framework, no build step, no package manager, no CDN, no web fonts, no trackers, analytics,
  cookies or third-party requests of any kind. Everything a page loads comes from `site/`. The one
  exception is a click on the download of the [Windows page](#windows-page), which asks GitHub's API.
- **Strict Content Security Policy** (meta tag): `default-src 'none'; script-src 'self';
  style-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'`. That means no inline `<script>`, no `style="…"` attributes and no
  `on…=` handlers anywhere; SVG presentation attributes (`fill`, `stroke`, …) are fine. The one
  exception is the structured data block, `<script type="application/ld+json">`: with a type that is
  not JavaScript, the browser treats it as a data block and never runs it, so `script-src` does not
  apply to it and the policy stays as it is.
- **Facts only.** Every claim must match the app (`docs/APP.md`, `docs/ARCHITECTURE.md`,
  `SECURITY.md`). No testimonials, user counts, download numbers, ratings, logos or "trusted by".
  No PassTunnel version numbers either, so the site never goes stale between releases.
- **Generic examples only**: profile names like Work, Lab, Data Center; hosts like
  `vpn.example.com`, `203.0.113.10`.
- **Real app visuals only.** Screenshots come from the app's own renderer (see
  [Images](#images)); the UI is never redrawn with different features. The live code demo is the
  one exception and says on the page that its codes are not real.
- **Light and dark.** Follows `prefers-color-scheme`; a header button overrides it (Auto → Light →
  Dark), saved in `localStorage` (wrapped in try/catch; the page works without it).
- **Accessible**: WCAG 2.1 AA contrast in both themes, visible focus, 44 px targets, keyboard
  operable, meaningful `alt` text, `prefers-reduced-motion` respected (no drifting, pulsing or
  ring animation; the demo still works).
- **Light on the wire**: screenshots are near-lossless WebP (indistinguishable from lossless,
  about 30% smaller) in three widths, 1x, 1.5x and 2x of the displayed size, listed with width
  descriptors and a `sizes` that matches the layout, so every screen downloads only the width it
  needs. Small images (icons) stay lossless with 1x/2x `srcset`. All images have
  real `width`/`height` and `loading="lazy"`, which keeps the theme not shown from downloading
  (a lazy image that is not displayed is never fetched). The hero screenshot gets no fetch
  priority: on phones it is below the fold and would compete with `style.css`. Scripts never force
  a layout at start-up (measure in `requestAnimationFrame` or a `ResizeObserver`). The whole first
  view stays well under 500 KB.
- **Known limits**: `style.css` and `theme.js` block rendering on purpose (the CSP forbids inline
  styles and scripts, and the theme must be set before the first paint), and GitHub Pages caches
  everything for 10 minutes; neither can be changed here.
- **Translatable.** Copy lives in the HTML; the strings scripts show live in `main.js`, one set per
  page language (`<html lang>`), English when a language has none. The main page has a Turkish
  version (see [Turkish page](#turkish-page)); the guides, comparison, privacy policy and 404 page are
  English only.

## Files

| Path | What |
|---|---|
| `site/index.html` | The main page |
| `site/tr/index.html` | The main page in Turkish (see [Turkish page](#turkish-page)) |
| `site/guide/index.html` | The user guide (see [User guide](#user-guide)) |
| `site/guide/reconnect/index.html` | [Automatic reconnect](#automatic-reconnect) |
| `site/guide/mcp/index.html` | [MCP server](#mcp-server) |
| `site/compare/index.html` | [Comparison page](#comparison-page) |
| `site/windows/index.html` | [Windows page](#windows-page): the download of the newest beta |
| `site/privacy/index.html` | The privacy policy (see [Privacy policy](#privacy-policy)) |
| `site/assets/style.css` | All styles; design tokens as custom properties on `:root` |
| `site/assets/theme.js` | Loaded in `<head>` before the stylesheet paints: applies the saved theme (no flash) |
| `site/assets/main.js` | Theme button, mobile menu, copy buttons, format picker, live code demo (strings in English and Turkish) |
| `site/assets/windows.js` | Only on the Windows page: finds the newest installer when its button is clicked |
| `scripts/test-windows-download.js` | Self-test of that script, with a made-up GitHub (CI job **Site**, needs Node) |
| `site/assets/img/` | Generated images (do not edit by hand) |
| `site/llms.txt` | Plain-text summary for language-model tools: what it is, install, CLI, MCP setup, the agent skill, links (including the FAQ) |
| `site/404.html`, `site/robots.txt`, `site/sitemap.xml` | The usual (the sitemap lists every indexable page with its `lastmod`, and both main pages with their `xhtml:link` language alternates) |
| `scripts/site-assets.sh` | Regenerates everything in `site/assets/img/` |
| `scripts/site/og.html` | Source of the social preview image (not published) |
| `scripts/check-site.sh` | Static checks run by CI (see [Checks](#checks)) |
| `.github/workflows/site.yml` | Hands a new `site/` on `main` to the deploying repository (see [Preview and deploy](#preview-and-deploy)) |

## Look

Calm and mostly monochrome: lots of white (pure black in dark mode), generous whitespace, large
and tight system-font headings (weight 500, negative tracking), black pill buttons (white in dark
mode), soft rounded cards with 1 px borders instead of heavy shadows. The color comes from the app icon:
its flat blue (`--brand`) behind the two windows below the hero and behind the final call to action, and its
amber strip (`--code`) behind a one-time code, and only there. No gradients or glow. Besides these only the
green/amber state colors (connected, waiting) that the app itself uses. Monospace only for code, commands and
one-time codes.

Mac and Windows stand side by side: every feature that only one of them has says so ("Mac only"), and nothing
is promised for Windows that the beta does not do.

## Sections

Header (sticky, translucent): app icon + name, section links, "Compare" (the [comparison page](#comparison-page)), "Guide" (the user guide), GitHub, theme button, Download.
Every page with the header has the same links; the comparison page and the user guide mark their own
with `aria-current="page"`.
The header's Download button leads to the Install section of the home page, where the visitor chooses Mac or
Windows. "Download for Mac" (hero, Install, call to action) links straight to the latest disk
image, <https://github.com/PassTunnel/passtunnel/releases/latest/download/PassTunnel.dmg> (every
release also uploads its DMG under that name without the version, see
[RELEASING.md](RELEASING.md)); "Download for Windows" leads to the [Windows page](#windows-page), which finds
the newest beta. Release notes and the footer's Releases link go to
<https://github.com/PassTunnel/passtunnel/releases/latest>.
`theme.js` names the visitor's system in `data-os` (`mac` or `windows`, from the user agent, nothing is sent);
`style.css` then leaves that system's download filled in the hero and outlines the other one. Without a
known system or without scripts both are filled.
Below 900 px the section links move into a menu button (disclosure pattern: `aria-expanded`,
closes on Escape, on outside click and when a link is chosen). From 900 px up the links stay on one
line: `style.css` tightens their spacing and hides the GitHub link below 1200 px, and tightens once more
below 1024 px. A new or longer label has to fit at 900 px in both languages, with 15 px to spare for a
visible scrollbar.
Below 400 px the header keeps the page gutters but uses tighter spacing. Below 360 px the text
gets smaller. Below 340 px the app icon stays visible and the name "PassTunnel" remains
available only to screen readers.

1. **Hero.** The tagline as `h1`, one sentence of explanation, "Download for Mac" and "Download for Windows", each
   with what it needs below it (Windows: beta, OpenVPN only), "Free and open source" with a link to the other
   ways to install. Next to it the live code demo. Below, on the blue panel: the main window on the Mac and on
   Windows, overlapping from 980 px up, stacked below that.
2. **One-time codes, handled.** Format picker (Append, Prepend, password:code, password,code,
   Custom template (Mac only), Sent separately) showing what the server receives; Custom template shows the
   `{password}` / `{otp}` placeholders; Sent separately shows the password and the code as two
   fields (OpenVPN static challenge, FortiGate OTP field, the second password field of Cisco AnyConnect and Palo Alto GlobalProtect). Next to it the profile editor
   screenshot (a saved profile with its code and what the server receives). Four cards: authenticator-style window (live codes, countdown ring,
   click to copy, clipboard cleared after 1 minute), QR import (scan on screen, drop,
   choose or paste), both for Mac and Windows; Touch ID per profile (secrets then encrypted with a Secure Enclave
   key) and the auto-type shortcut ⌃⌥C, both Mac only.
3. **VPN client.** The four types on the Mac, OpenVPN on Windows, with the VPN tools bundled on both.
   Card with the menu bar panel (Mac) and the panel of the notification area (Windows). The Windows window
   while it reconnects. Cards: stays connected (both; the health check only on the Mac), several VPNs at once
   and shareable `.passtunnel` profiles that never contain passwords, TOTP secrets or user names (Mac only).
   **Mac and Windows** (`#platforms`): a table of what each version does today. Update it, and the "Mac only"
   notes, with every Windows release that adds one of these features.
4. **CLI & MCP.** The lead says what the command does on Windows (connections, profiles, status, codes, log). CLI card (same features, `--json`, stable exit codes, copyable example block:
   `passtunnel connect work`, `passtunnel code work -c`, `passtunnel status --json`). MCP card:
   `passtunnel mcp` works with Claude Code, Claude Desktop, Codex, Cursor, Gemini CLI, VS Code and
   other MCP clients to check status, read logs and diagnose; read-only by default, connecting needs
   `--allow-connect`, Touch ID-protected profiles still ask on the Mac, never hands out passwords,
   secrets or codes; copyable `claude mcp add passtunnel -- passtunnel mcp`; the Claude Desktop
   `.mcpb` bundle from the latest release (double-click); the agent skill for Claude Code, Codex,
   Cursor and Gemini CLI (`skills/passtunnel/SKILL.md`), linked to the guide's Agent skill section.
5. **Security model.** Two diagrams, each with a text equivalent for screen readers. Mac: PassTunnel.app
   (Developer ID, notarized, signature-checked updates) → XPC → privileged helper (approved once in System
   Settings, accepts only the signed app) → bundled `openvpn` / `openfortivpn` / `openconnect` (signed, sanitized
   OpenVPN configurations). Windows: the app without administrator rights → named pipe → the service that comes
   with the installer and accepts only users who were given access → the `openvpn.exe` installed with the app.
   Two cards: where secrets are kept (login Keychain without iCloud sync; DPAPI for the Windows user), and that
   they go only to the VPN server.
   First-run screenshot (Add your first VPN, with the Install the helper card). Link: "Read the full security model" → SECURITY.md.
   Touch ID/Secure Enclave is covered in section 2 and the FAQ, not repeated here.
6. **Comparison** (`#compare`). Who PassTunnel is for and when to keep the vendor’s client, then a
   short version of the comparison page’s “At a glance” table: the same five clients, the same legend
   and marks, and six rows (fills in the one-time code, reconnects after a drop, free, single sign-on,
   host checks, client certificates), so it shows PassTunnel’s limits as well as its strengths. Below it
   the note that the PassTunnel column is the Mac app, the documentation reading date, what “Not documented” means and a link to the
   [comparison page](#comparison-page), whose rules apply here too.
7. **Install.** Two cards. Mac: what it needs, "Download for Mac", drag to Applications, release notes, Homebrew (the
   two commands, copyable). Windows: what it needs, "Download for Windows" (the Windows page), the warning about
   the installer, the administrator's approval, updates that install themselves. Below them build from source (README). The
   lead points to the user guide.
8. **FAQ** (`<details>`), questions phrased the way people ask them and answers that each read
   correctly when quoted alone. First, open by default, "What is PassTunnel?": the definition (free,
   open-source VPN client for Mac and Windows, the types on each, TOTP secret encrypted on the computer, code sent
   with the password on Connect, what each needs, CLI and MCP server). Then: free and open source
   (MIT, GitHub, no accounts or tracking, link to the privacy policy), which Macs and macOS versions
   (13 on Apple silicon, 15.4 for Cisco AnyConnect and Palo Alto GlobalProtect, 14 for scanning a QR
   code on screen), "Does PassTunnel work on Windows?" (yes, as a beta: what it does,
   what it needs, what only the Mac app has, link to the Windows page),
   which VPN types, when PassTunnel can replace another client (link to `/compare/`),
   how the one-time code is sent (the formats, waiting for a fresh
   code, never twice), does it work without TOTP ("None" or "Ask each time"), where passwords and TOTP
   secrets are stored, why a privileged helper, the command line, the MCP server, the agent skill
   (which clients, its rules, the `npx skills add` install command), install, uninstall
   and where to get help (troubleshooting, `passtunnel diagnose`, issues, the security policy). Most
   answers link to the matching guide section (`class="text-link"`). The VPN types answer names the four types and
   what Cisco AnyConnect does not do (browser/SAML sign-in, host scan, RSA SecurID) and
   needs (macOS 15.4), and the same for Palo Alto GlobalProtect (no single sign-on,
   the host information report is never sent so access may be limited; macOS 15.4).
   The FAQ covers file-based client certificates and the limits described below.
   The FAQ is mirrored word for word in the page's `FAQPage` structured data (see below).
9. **Call to action** on the blue panel, with both downloads, then **footer**: GitHub, Releases, Security, Guide, Reconnect, MCP server, Compare, Privacy, Code signing policy, License (MIT), Türkçe
   (the Turkish page, `hreflang="tr"`), and
   "PassTunnel is not affiliated with OpenVPN Inc., Fortinet, Cisco, Palo Alto Networks or the Tunnelblick project. OpenVPN, FortiGate,
   FortiClient, Cisco AnyConnect, Cisco Secure Client, Palo Alto GlobalProtect and Tunnelblick
   are trademarks of their respective owners." (the pages that do not compare clients name only the VPN types). In the footer, the privacy page and the 404 page omit the topic and comparison links.

## Privacy policy

`site/privacy/index.html`, linked from the footer of every page; both app stores and both mobile
apps link to it ([MOBILE.md](MOBILE.md), phase 0). The same header (section links point to `/#…`) and footer as
the main page, then one readable column (`.doc`): eyebrow "Privacy", `h1`, a one-sentence summary,
"Last updated" with a `<time>`, an "In short" card, and short sections: who publishes PassTunnel,
what the policy covers (the Mac app and CLI, the Windows beta, the Android and iPhone apps, described as in
development, and this website), information collected (none), what stays on the device (per
platform), network connections (per platform: the user's VPN servers, the Mac's health check and
*Fetch fingerprint* (FortiGate and Cisco AnyConnect), its clock checks (the FortiGate gateway after a rejected sign-in, Apple's time
server on request), Sparkle update checks to GitHub, the local MCP server), permissions (per
platform), this website, children, changes (the public repository history) and contact (GitHub
issues and the security policy; no email address). Every statement must match `SECURITY.md`,
`docs/APP.md`, `docs/ARCHITECTURE.md` and `docs/MOBILE.md`: a change to what the apps store, send or
ask for updates this page and its date in the same pull request.

## User guide

`site/guide/index.html`, linked from the header ("Guide") and the footer of every page. The same header
(section links point to `/#…`) as the privacy page and a footer with both topic links and Compare, then one readable column (`.doc`):
eyebrow "Guide", `h1`, a one-sentence summary and a table of contents (`nav.doc-toc`) that links to every
section. Each section is a `section` with an `id`, so it can be linked directly (`/guide/#helper`).
Short paragraphs, numbered steps (`ol.steps`) and the exact labels the app uses. In order: Install, Approve the
helper, Add a profile (per VPN type), Add the one-time code, Choose how the code is sent, Connect and
disconnect (main window, menu bar panel, copying, hiding and typing codes), Protect a profile with Touch ID,
Stay connected, Share profiles, Command line, Use with AI assistants (MCP), Agent skill (what it does,
its rules, the skill folder of each client, and the install commands: `npx skills add`, `curl`, and the
Gemini CLI and Codex installers), Updates, Troubleshooting and
Uninstall. It reuses the existing screenshots (first run, profile editor, menu bar panel, General settings)
with the same `srcset`/`sizes`/`loading="lazy"` rules as the main page; it has no renders of
its own. Every statement must match `README.md`, `docs/APP.md`, `docs/ARCHITECTURE.md` and `SECURITY.md`; a
step that is not documented there stays out. **An app change that shows in the guide (a label, a menu path,
a setting, a default, a limit) updates the guide in the same pull request.**

The two English topic pages reuse the guide layout and navigation. Their footers link to the
guide’s affiliation and trademark notice. Both home pages and the user guide link to each topic
in the matching section and in the footer.

### Automatic reconnect

`site/guide/reconnect/index.html` expands “Stay connected”. It covers the profile switches,
health checks, wake and login, the retry delays and stopping conditions, CLI settings, Activity,
diagnosis and Touch ID. Keep ordinary drop retries distinct from the app’s unreachable-server retries.

### MCP server

`site/guide/mcp/index.html` expands “Use with AI assistants (MCP)”. It explains the read-only tools,
optional connect and disconnect, privacy and confirmation, setup for each client, the agent skill
and platform availability. Keep commands in sync with `README.md` and `site/llms.txt`.

## Windows page

`site/windows/index.html`, English only: the link for people that always leads to the newest installer
for Windows. GitHub's `releases/latest` leaves pre-releases out, and betas are pre-releases
([RELEASING.md](RELEASING.md#betas-for-windows)). One readable column (`.doc`): the button, what it needs,
install (with what Windows shows for an unsigned installer), check the file, update, uninstall, code signing policy, problems.
Every statement must match the notes in `scripts/windows-beta.sh` and `docs/WINDOWS_INSTALLER.md`.

- **The button** asks `https://api.github.com/repos/PassTunnel/passtunnel/releases` only when it is
  clicked, without cookies or referrer, and never when the page opens. It takes the highest version that
  has the installer, of all releases up to the fifth page of 100, by the rules of the app for versions
  (`windows/PassTunnel.App/Live/Updates.cs`), and builds the address itself. Without scripts,
  and when GitHub does not answer, it leads to the list of releases.
- **While nothing is published** it says so after the click. The page has no version and no date, so it
  is never out of date.
- **Policy.** Only this page has `connect-src https://api.github.com` in its Content Security Policy;
  `check-site.sh` refuses it on any other page.
- **Code signing policy** (`#code-signing`), linked from the footer of every page. [SignPath Foundation](https://signpath.org/terms)
  asks for that term on the home page and the download page, for its sentence "Free code signing provided by …" word for
  word with both links, for the roles with their members, and for the privacy policy. The README has the same text and those
  two links, because pages here link only to github.com; the section leads there. While the
  installer is not signed, both say so; the first signed version changes that, and the warnings under Install, in the same pull request.
- **No Download button in the header**, because that is the disk image for the Mac.
  `llms.txt`, the FAQ of both home pages, the guide and the comparison, together with a link to this page.

## Comparison page

`site/compare/index.html` is English only. Every page with the header links to it there ("Compare").
Both home pages also link to it from their comparison section, the FAQ and the footer, and the guide
and both topic pages from their footers. Start with the sign-in requirements
and when to keep the vendor’s client. Give each product a separate three-column table with a
caption, scoped headers and a labelled, keyboard-focusable scroll region. Show PassTunnel’s
limits for the corresponding VPN type. Name every compared product in the trademark notice.

Immediately after the article header, before “On this page”, the “At a glance” table compares
all five clients. Its legend pairs each mark with a label. A check in a filled circle means
“Yes”, a half-filled circle means “Depends”, an × means “No” and a dash means “Not documented”.
Each “Depends” cell names the condition below the mark. The four other clients’ names link to
their detailed tables. The comparison section of both home pages repeats six of its rows; every
mark and condition there means the same as here, and it adds no claim of its own. **When a detailed
table changes, update the corresponding marks and notes in “At a glance” and in the tables of both
home pages in the same pull request, and keep the reading date the same on all three pages.**

For client certificates, mark PassTunnel “Depends” in all three summary tables. OpenVPN,
FortiGate SSL VPN, Cisco AnyConnect and GlobalProtect accept `.p12`, `.pfx` or PEM files only.
Smart cards, tokens and private keys that cannot be exported from the macOS Keychain are
unsupported. GlobalProtect gateways must not ask for the certificate again during tunnel setup.
Keep that condition visible alongside the file requirement in the summaries and the GlobalProtect row.

Use only facts from the vendors’ public documentation. State the reading date above the tables
(16 December 2026 for this review). “Not documented” means the pages read did not mention the
feature. It may still be available. Keep edition, licence and platform distinctions explicit.
Name the source pages in plain text beneath each table. Keep vendor URLs here as text only.
No vendor logos, rankings, security or quality claims, or Product, Review or Rating markup.
Recheck the comparison when a vendor releases a new major version and update the reading date.

### FortiClient

- `https://docs.fortinet.com/document/forticlient/7.4.3/administration-guide/269779/standalone-vpn-client`
- `https://docs.fortinet.com/document/fortigate/7.6.3/fortios-release-notes/173430/ssl-vpn-tunnel-mode-no-longer-supported` (server release notes, excluded)
- `https://docs.fortinet.com/document/forticlient/7.4.5/administration-guide/484723/connecting-vpn-with-fortitoken-mobile`
- `https://docs.fortinet.com/document/forticlient/7.4.2/administration-guide/269675/forticlient-standalone-and-licensed-version-feature-comparison`
- `https://docs.fortinet.com/document/forticlient/7.4.7/administration-guide/678449/ipsec-and-ssl-vpn-feature-comparison`
- `https://docs.fortinet.com/document/forticlient/7.4.4/administration-guide/437773/save-password-auto-connect-and-always-up`
- `https://docs.fortinet.com/document/forticlient/7.4.6/administration-guide/952200/forticlient-macos-cli-commands`
- `https://docs.fortinet.com/document/fortiaiops/3.6.0/user-guide/406337/model-context-protocol-mcp-server` (search result for another product, excluded)
- `https://www.fortinet.com/content/dam/fortinet/assets/legal/EULA.pdf` (generic agreement, no client-specific evidence)
- `https://docs.fortinet.com/document/forticlient/7.4.0/licensing-guide/305570/windows-macos-and-linux-licenses`

### GlobalProtect

- `https://docs.paloaltonetworks.com/compatibility-matrix/reference/globalprotect/what-features-does-globalprotect-support`
- `https://docs.paloaltonetworks.com/globalprotect/10-1/globalprotect-admin/globalprotect-user-authentication/set-up-two-factor-authentication/enable-two-factor-authentication-using-one-time-passwords-otps`
- `https://docs.paloaltonetworks.com/ngfw/help/10-1/globalprotect/network-globalprotect-portals/globalprotect-portals-agent-configuration-tab/globalprotect-portals-agent-app-tab`
- `https://docs.paloaltonetworks.com/globalprotect/user-guide/6-3/globalprotect-app-for-mac/use-the-globalprotect-app-for-mac`
- `https://docs.paloaltonetworks.com/globalprotect/user-guide/6-0/globalprotect-app-for-linux/use-the-globalprotect-app-for-linux`
- `https://www.paloaltonetworks.com/content/dam/pan/en_US/assets/pdf/legal/palo-alto-networks-end-user-license-agreement-eula.pdf` (generic agreement, no client-specific evidence)
- `https://docs.paloaltonetworks.com/globalprotect/activation-and-onboarding/your-globalprotect-license`
- `https://docs.paloaltonetworks.com/compatibility-matrix/reference/globalprotect/where-can-i-install-the-globalprotect-app`

### Cisco Secure Client

- `https://www.cisco.com/c/en/us/td/docs/security/vpn_client/anyconnect/Cisco-Secure-Client-5/feature/guide/cisco-secure-client-features-licenses-and-oss-release-5.html`
- `https://www.cisco.com/c/en/us/td/docs/security/vpn_client/anyconnect/Cisco-Secure-Client-5/admin/guide/b-cisco-secure-client-admin-guide-5-1/anyconnect-profile-editor.html`
- `https://www.cisco.com/c/en/us/support/docs/security/anyconnect-secure-mobility-client/213931-configure-anyconnect-secure-mobility-cli.html` (older client, no current macOS evidence)
- `https://www.cisco.com/c/en/us/td/docs/security/vpn_client/anyconnect/Cisco-Secure-Client-5/admin/guide/b-cisco-secure-client-admin-guide-5-1/m_configure_vpn_access-noth.html`
- `https://www.cisco.com/c/en/us/td/docs/security/vpn_client/anyconnect/Cisco-Secure-Client-5/admin/guide/b-cisco-secure-client-admin-guide-5-0/customize-localize-anyconnect.html`
- `https://www.cisco.com/c/en/us/about/legal/cloud-and-software/end_user_license_agreement.html` (unreadable, excluded)
- `https://www.cisco.com/c/en/us/products/collateral/security/anyconnect-secure-mobility-client/secure-client-og.html`

### Tunnelblick

- `https://tunnelblick.net/`
- `https://tunnelblick.net/cMultiFactorAuthentication.html`
- `https://tunnelblick.net/czUsing.html`
- `https://tunnelblick.net/cUsingScripts.html`
- `https://tunnelblick.net/cPreferences.html`
- `https://tunnelblick.net/cAppleScriptSupport.html`
- `https://github.com/Tunnelblick/Tunnelblick`
- `https://github.com/Tunnelblick/Tunnelblick/issues/676` (issue history only)
- `https://github.com/Tunnelblick/Tunnelblick/issues/896` (issue history only)
- `https://tunnelblick.net/cFAQ.html`
- `https://tunnelblick.net/cFileLocations.html`
- `https://tunnelblick.net/downloads.html`

## Turkish page

`site/tr/index.html` is the main page in Turkish, at <https://passtunnel.github.io/tr/>, for people who
search or ask in Turkish. It is a translation, not a different page: the same sections in the same
order, the same element ids (so `/tr/#faq` works like `/#faq`), the same images, the same 16 FAQ
items and the same structured data node types.

- **Same change, both pages.** A change to the text of the English main page (`site/index.html`) is
  made to the Turkish page in the same pull request, and the other way round. A change to the
  `main.js` strings updates both sets. `scripts/check-site.sh` fails when the two pages' element ids
  or FAQ item counts differ or their language links do not match; it cannot see a sentence that was
  changed on one page only, so the review has to.
- **Words.** Natural, concise Turkish in the same voice as the English page, not a word-for-word
  copy. Names of app UI elements (buttons, settings, menu paths, the code formats) are the app's own
  Turkish strings from `Sources/PassTunnel/Resources/Localizable.xcstrings`, so the page matches what a
  Turkish Mac shows (for example **Bağlan**, **Ayarlar → Genel → Diğer → Komut satırı aracı**,
  **Yardımcıyı Kaldır…**, **Her seferinde sor**, *parola:kod*); macOS's own places use Apple's Turkish
  names (Sistem Ayarları → Genel → Giriş Öğeleri, Anahtar Zinciri, Uygulamalar klasörü), as the app's
  strings do. Product and protocol names, commands and code stay as they are. "Yapay zekâ asistanları"
  appears only in the MCP card and the MCP answer, like "AI assistants" on the English page. The
  screenshots stay the English renders; their `alt` text describes them in Turkish, with the app's
  Turkish names for what they show.
- **Links to English pages.** The guides, comparison and privacy policy are English only. Every link to them
  from the Turkish page carries `hreflang="en"` and says so in its text ("Kılavuz (İngilizce)",
  "İngilizce kullanım kılavuzu"). In the header bar "(İngilizce)" does not fit, so from 900 px up it is
  hidden visually and kept for screen readers (`.nav-lang`); the mobile menu shows it. GitHub pages (README, SECURITY.md) are named as English where the
  text points to them. Paths are absolute (`/assets/…`, `/guide/…`), since the page lives one folder
  down.
- **Language links.** Both main pages carry `<link rel="alternate" hreflang="en">`,
  `hreflang="tr"` and `hreflang="x-default"` (the English page), `og:locale` with
  `og:locale:alternate`, and a footer link to the other language ("Türkçe" / "English", with `lang`
  and `hreflang`). `sitemap.xml` lists both with the same `xhtml:link` alternates. In the structured
  data the English `FAQPage` names the Turkish one as `workTranslation`, and the Turkish one names the
  English one as `translationOfWork`; both pages share the `Organization`, `WebSite`,
  `SoftwareApplication` and `SoftwareSourceCode` `@id`s, each describing them in its own language.
- **Social image.** The Turkish page uses the shared English `og.png`.

## Structured data and search

What search engines and other tools read besides the visible text. All of it says only what the
pages already say: no ratings, reviews, user counts, prices other than free, or version numbers.

The markup is not there for Google's rich results, and none are expected from it: Google shows FAQ
rich results only for a few authoritative government and health sites (since 2023), no longer shows
HowTo rich results at all, and wants ratings or reviews (which this site does not have and will not
invent) before it shows a `SoftwareApplication` result. It is there for the other consumers of
structured data, such as other search engines and tools that read a page's JSON-LD to understand
what the product is, what it needs and what its FAQ answers. The guide keeps its `HowTo` nodes for
the same reason.

- **Titles and descriptions** name the category in the words people search with (macOS VPN client,
  TOTP, OpenVPN, FortiGate SSL VPN, Cisco AnyConnect, GlobalProtect) and stay natural: a title of
  about 60 characters, a description of about 155. The `og:` and `twitter:` copies are the same text.
  - Home: "PassTunnel – macOS VPN client with auto TOTP and reconnect".
  - Turkish home: "PassTunnel – Otomatik TOTP ve yeniden bağlanma, Mac VPN istemcisi" (Turkish searches say
    "Mac" more than "macOS").
  - Guide: "PassTunnel user guide: set up a macOS VPN with TOTP codes".
  - Automatic reconnect: "VPN keeps disconnecting on your Mac? Set up auto-reconnect".
  - MCP server: "PassTunnel MCP server for AI assistants: VPN status and diagnosis".
  - Comparison: "FortiClient, GlobalProtect, Cisco and Tunnelblick alternative for Mac".
  - Windows: "PassTunnel for Windows (beta): download and install".
  - Privacy: "Privacy policy · PassTunnel".
- **JSON-LD**, one `<script type="application/ld+json">` block per page in `<head>`, a `@graph` of
  nodes that refer to each other by `@id` (`https://passtunnel.github.io/#organization`, `#website`,
  `#app`, `/guide/#article`):
  - Home (and the Turkish home, in Turkish): `Organization` (PassTunnel, the GitHub organization, the app icon as logo), `WebSite`,
    `SoftwareApplication` (macOS 13 on Apple silicon, 15.4 for Cisco AnyConnect and Palo Alto
    GlobalProtect, free, MIT license, the latest disk image as `downloadUrl`, the latest release as
    release notes, the guide as `softwareHelp`, a feature list taken from the page, two screenshots,
    English and Turkish), `SoftwareSourceCode` (the repository) and `FAQPage`, whose questions and
    answers are the visible FAQ as plain text, in the same order.
  - Guide: `TechArticle` (the section titles as `articleSection`, the requirements as
    `dependencies`), two `HowTo`s that follow the numbered steps on the page (install and approve the
    helper; uninstall) and a `BreadcrumbList`.
  - Automatic reconnect and MCP server: each has a `TechArticle` with its section headings and
    a `BreadcrumbList` from Home through User guide to that page.
  - Comparison: `TechArticle` with its section headings and a `BreadcrumbList` from Home to the comparison.
  - Windows: `WebPage` and a `BreadcrumbList`.
  - Privacy: `WebPage` with `dateModified` equal to its "Last updated" date, and a `BreadcrumbList`.
  - A change to the visible text that a block repeats (the FAQ, the guide's steps or section titles,
    the privacy date, a title or description) updates the block in the same pull request;
    `scripts/check-site.sh` catches the FAQ, the date, missing files and `#fragment`s.
- **`sitemap.xml`** gives each page a `lastmod`; change it when the page's content changes.
- **`llms.txt`** stays a short summary with links; the full text lives in the guide and the
  README it links to, so there is no second copy (`llms-full.txt`) to fall out of date.
- **`robots.txt`** allows everything and names the sitemap; it names no particular crawler.

## Live code demo

A card styled like a profile row: profile "Work", `vpn.example.com · OpenVPN`, a six-digit code
in two groups, a countdown ring, a Connect button and a "Sent to the server" line. It follows the
app's rule (with "Wait for a fresh code" on, the default): 30-second windows aligned to the clock;
with more than 5 seconds left, Connect sends the masked password plus the current code; with 5 or
less, it waits for the next window (ring and state turn amber), then shows Connecting… and
Connected, and Disconnect resets it. Codes come from a hash of the window number, not from a real
secret. The button never becomes `disabled` (it uses `aria-disabled` so keyboard focus stays on
it); state changes are announced through a polite live region, the ticking countdown is not. The
timer stops while the demo is off screen or the tab is hidden.

## Images

All screenshots are produced by the app's offscreen renderer with sample profiles and a throwaway
Keychain service, never from a real Mac's data:

```sh
scripts/site-assets.sh             # builds the app, renders, converts to WebP, writes site/assets/img/
scripts/site-assets.sh --windows   # only the screenshots of the Windows app and the social image
```

The script runs `PASSTUNNEL_RENDER=<tmp> .build/…/PassTunnel`, picks the screens the site uses
(the hero, the narrow split main window `main-split-hero` (800 pt, two tunnels) light/dark at identical sizes, also used for `og.png`; the wide `main-split` only for the README, the profile editor sheet, the
menu bar panel `menubar-panel`, General settings without its version line, the `first-run` view),
writes the screenshots as 1x, 1.5x and 2x near-lossless WebP and the icons as 1x and 2x lossless WebP,
the 2x screenshots the README shows as PNG in `docs/images/`,
the favicon and Apple touch icon from `Resources/AppIcon.icns`, and the 1200×630 social image from
`scripts/site/og.html` (headless Chrome). The screenshots of the Windows app (`win-main`, `win-reconnect`,
`win-tray`) come from `Tests/windows/app-pictures`, which draws its real views on a Mac too. It needs the .NET SDK,
`cwebp` (`brew install webp`) and Google Chrome. Rerun it after UI changes that show up in these screens.

## Checks

`scripts/check-site.sh` (CI job **Site**, also fine to run locally; needs `jq` 1.6 or later, which
macOS 15 and GitHub's runners have) fails when:

- any HTML file has a `style` attribute, an inline `<script>` or an `on…=` handler (a
  `<script type="application/ld+json">` block, written exactly like that, is allowed);
- a JSON-LD block is not one JSON object with `"@context": "https://schema.org"`, names a URL of
  this site with no file behind it or with a `#fragment` that is no `id` in that file (`@id` values
  are node names and are not checked), has a `dateModified` without the same `<time datetime>` on the
  page, or its `FAQPage` questions and answers differ from the visible FAQ (each item's question in
  `<summary><span>` and its whole answer after `</summary>`, as plain text, in order);
- a page's canonical URL is not its own address (written in any attribute order), a page with a
  canonical URL has no JSON-LD block or is missing from `sitemap.xml`, or a URL in the sitemap has no
  file;
- a local link (or a link to this site's address), `src` or `srcset` points to a missing file or
  outside `site/`, or an `#anchor` has no target in the page it points to (paths with `../` are
  resolved first; ids, URLs and language codes are compared in their exact letter case);
- a link to a page in another language has no `hreflang` with that page's `<html lang>`, or a wrong one;
- the pages of a translation set (`<link rel="alternate" hreflang>`) do not all list the same
  alternates, each itself under its own language plus `x-default`; their element ids (in order) or
  FAQ item counts differ; or `sitemap.xml` lists other alternates for them;
- a `srcset` has a malformed descriptor, mixes width and density descriptors, or has width
  descriptors without `sizes`;
- a resource loads from another origin (links to github.com and the site's own address are fine);
- an `<img>` lacks `alt`, `width` or `height`;
- the CSP meta tag is missing or changed (the [Windows page](#windows-page) has its own).

## Preview and deploy

Preview: `python3 -m http.server -d site 8000` and open <http://localhost:8000>.

The site is served from the root of the host, so every absolute path and URL in `site/` starts at
`/` (`https://passtunnel.github.io/…`). GitHub serves the root only from the repository named after
the host, so [PassTunnel/passtunnel.github.io](https://github.com/PassTunnel/passtunnel.github.io)
deploys it, while `site/` here stays the source:

- That repository's `site.ref` holds the commit of this repository's `main` whose `site/` is live.
  Its Pages workflow (on every push to its `main`, and by hand) checks out `site/` and
  `scripts/check-site.sh` at that commit, runs the checks, and deploys `site/` together with the
  few files of its own: the Search Console verification file and a redirect from the old address
  `/passtunnel/` to `/` that keeps the `#section`.
- `site.yml` here runs on every push to `main` that touches `site/` (and by hand, on `main`): it runs
  `scripts/check-site.sh`, then writes the pushed commit into `site.ref` and pushes it with a write
  deploy key of that repository (secret `SITE_DEPLOY_KEY` in the environment `website`, which allows
  only `main`). So the site always describes the released app: site changes go out with the next
  release merge, or by running `site.yml` by hand.
- To publish an older or newer `site/` by hand, change `site.ref` in that repository.

This repository has no GitHub Pages of its own.
