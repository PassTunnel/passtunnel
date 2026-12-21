# Roadmap

What PassTunnel intends to do, and not to do, over the next twelve months (from October 2026). It is
a statement of intent by a single maintainer ([GOVERNANCE.md](GOVERNANCE.md)), not a promise: there
are no dates, and the order can change. The issues linked below are where the details and the
decisions are; a feature is only "done" when its pull request is merged and released.

OpenVPN, FortiGate SSL VPN, Cisco AnyConnect and GlobalProtect support client certificates from
`.p12`, `.pfx` or PEM files. Smart cards, tokens and private keys that cannot be exported from the
macOS Keychain are unsupported. GlobalProtect gateways that ask for the certificate again during
tunnel setup are also unsupported.

## Planned

| Area | What | Where |
|---|---|---|
| More VPN types | OpenConnect as a backend, bundled and signature-checked like `openvpn` and `openfortivpn`, with import and validation rules documented in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [SECURITY.md](SECURITY.md). **Phase 1, Cisco AnyConnect**, and **Phase 2, GlobalProtect**, support password and one-time code sign-in on macOS 15.4 and later and on Linux. Neither supports single sign-on (SAML). AnyConnect also lacks host scan and RSA SecurID. **Phase 3, Pulse/Ivanti**, remains open. | [#2](https://github.com/PassTunnel/passtunnel/issues/2) |
| Windows | A first beta will have OpenVPN profiles and live codes, followed later by FortiGate, AnyConnect and GlobalProtect. It is in development with no release date, and trials are complete in [#382](https://github.com/PassTunnel/passtunnel/issues/382), [#384](https://github.com/PassTunnel/passtunnel/issues/384) and [docs/WINDOWS_PRIVILEGED_SERVICE.md](docs/WINDOWS_PRIVILEGED_SERVICE.md) | [#386](https://github.com/PassTunnel/passtunnel/issues/386) |
| Mobile | An Android VPN client and an iPhone companion in their own repositories, sharing the code and test fixtures of this one. Android first ships codes and profiles, then the VPN; the iPhone gets AutoFill, App Intents and widgets later | [docs/MOBILE.md](docs/MOBILE.md#phases) |

Ongoing, not tied to an issue:

- Security fixes for the latest release, following [SECURITY.md](SECURITY.md#how-reports-are-handled).
- Keeping the bundled `openvpn`, `openfortivpn`, `openconnect` and their libraries current: the pinned versions in
  [`scripts/release.env`](scripts/release.env) are moved by pull request, and Dependabot proposes
  updates for GitHub Actions, Swift packages and the Docker base images.
- Keeping the documentation true to the code (the pull request checklist asks for it).
- Meeting the remaining [OpenSSF Best Practices](https://www.bestpractices.dev/projects/15779)
  criteria that need code or CI changes (stricter compiler warnings, test coverage measurement,
  dynamic analysis), separate from this documentation work.

## Not planned

- **A service of our own.** No accounts, no sync server, no analytics, no telemetry. The app talks
  only to the VPN servers, hosts the user sets up, and GitHub for updates
  ([SECURITY.md](SECURITY.md#network-connections)). Sync between devices would be its own decision,
  and today's design keeps secrets out of iCloud on purpose.
- **Running scripts or arbitrary options from a profile as root.** The sanitizer and the typed
  FortiGate fields stay strict ([SECURITY.md](SECURITY.md#openvpn-configuration-sanitizer)); a feature
  that needs a refused directive is a new backend with its own rules, not a relaxed rule.
- **FortiGate IPsec/IKEv2.** Its one-time-code prompts use extensions only FortiClient implements
  ([docs/LINUX.md](docs/LINUX.md#phases)).
- **FortiGate on the phones, for now.** There is no library under a compatible license, and recent
  FortiOS versions removed SSL VPN tunnel mode ([docs/MOBILE.md](docs/MOBILE.md#the-two-apps)).
- **Support for old versions.** Only the latest release gets fixes
  ([SECURITY.md](SECURITY.md#supported-versions)).
- **Intel Macs.** A universal build of the app, helper and CLI with x86_64 bundled tools and CI and release on both architectures is not planned ([#3](https://github.com/PassTunnel/passtunnel/issues/3)).
- **Shortcuts and Siri.** App Intents for connect, disconnect and status are not planned ([#4](https://github.com/PassTunnel/passtunnel/issues/4)).
- **A released Linux version.** The command line, MCP server and daemon exist and are built and tested in CI, as described in [docs/LINUX.md](docs/LINUX.md). Packages, release automation and a desktop app are not planned ([#5](https://github.com/PassTunnel/passtunnel/issues/5)).

## How to influence it

Open or comment on an issue. Requests that fit the principles above and come with a use case are
welcome; the maintainer decides ([GOVERNANCE.md](GOVERNANCE.md#decision-making)).
