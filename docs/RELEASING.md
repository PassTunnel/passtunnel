# Releasing PassTunnel

A release is a signed and notarized disk image for people who download it, a zip archive plus a
signed `appcast.xml` for Sparkle (in-app updates), a Homebrew cask, and an MCP bundle (`.mcpb`) for
Claude Desktop and the MCP Registry. `scripts/release.sh` builds all of them into `dist/`; with
`--publish` it also tags the commit and creates the GitHub release.

The disk image is attached twice, as `PassTunnel-VERSION.dmg` and as `PassTunnel.dmg` (the same
bytes), so <https://github.com/PassTunnel/passtunnel/releases/latest/download/PassTunnel.dmg> always
downloads the latest one. Pre-releases never become "latest", and releases up to 1.1.3 have only the
versioned name.

Releases are made by GitHub Actions: merging `dev` into `main` starts
[`.github/workflows/release.yml`](../.github/workflows/release.yml), which works out the version and
the release notes, waits for the maintainer's approval, runs `release.sh --publish` on a macOS runner,
attaches signed build provenance, updates the Homebrew tap and the MCP Registry (see
[Automatic releases](#automatic-releases)).
Releasing from a Mac with the same script still works (see [Releasing from a Mac](#releasing-from-a-mac)).

Where things are published is set once, in [`scripts/release.env`](../scripts/release.env):

| Variable | Used for |
|---|---|
| `GITHUB_REPO` | GitHub releases, download URLs, the feed URL and links stamped into `Info.plist` (`SUFeedURL`, `PTGitHubRepository`) by `build-app.sh`, the cask |
| `TAP_REPO` | the Homebrew tap (`<owner>/homebrew-tap` → `brew trust <owner>/tap`, then `brew install --cask <owner>/tap/passtunnel`) |

If they change, also update the URLs written out in `README.md`, `SECURITY.md`,
`THIRD_PARTY_NOTICES.md` and the fallback in `AppInfo.repository`; `ProjectLinksTests` fails until
they all match.

## One-time setup

1. **Developer ID certificate.** A *Developer ID Application* certificate with its private key in the
   login keychain, for the Team ID in `Sources/PassTunnelShared/Identifiers.swift` (`PT.teamID`).
   `security find-identity -v -p codesigning` must list it. `release.sh` picks it by Team ID; set
   `PASSTUNNEL_SIGN_IDENTITY` to use another one.
2. **Notarization credentials.** Create an app-specific password in your Apple Account settings, then:

   ```sh
   xcrun notarytool store-credentials passtunnel \
       --apple-id "<Apple ID>" --team-id "<Team ID>" --password "<app-specific password>"
   ```

   `release.sh` uses the profile `passtunnel` (`NOTARY_PROFILE` overrides it).
3. **Sparkle signing key.** Updates are signed with an EdDSA key whose public half is
   `SUPublicEDKey` in `Resources/Info.plist`. The private key is in the login keychain of the
   release Mac (created with Sparkle's `generate_keys`, item "Private key for signing Sparkle
   updates"). It signs the update archives and the appcast itself. **Back it up** somewhere safe and
   offline; without it, installed copies can never be updated again. Export it to a path outside
   the repository (the export is the bare private key):

   ```sh
   swift package resolve
   SPARKLE=.build/artifacts/sparkle/Sparkle/bin
   $SPARKLE/generate_keys -x ~/Desktop/sparkle-private-key.txt   # export, outside the repository
   $SPARKLE/generate_keys -f ~/Desktop/sparkle-private-key.txt   # import on another Mac
   $SPARKLE/generate_keys -p                                     # show the public key
   ```

   Move the exported file to its offline storage and delete it from the Mac (`rm -P`). The
   `.gitignore` lists `sparkle-private-key.txt` and other key files as a safety net only.
   `release.sh` refuses to run when the key in the keychain does not match `SUPublicEDKey`.
4. **GitHub.** `gh auth login` with access to `GITHUB_REPO` and `TAP_REPO`. Once, as the owner, in
   the GitHub settings (`release.sh` does not change them):
   - `GITHUB_REPO` → Settings → General → Releases: enable **immutable releases**. A published
     release's assets and tag can then no longer be changed or replaced, so an `appcast.xml` or
     zip cannot be swapped later. `release.sh` already uploads everything to a draft before it
     publishes, which is what immutable releases need.
   - `TAP_REPO` → Settings → Rules: a ruleset for `main` that blocks force pushes and deletion and
     requires signed commits, with deploy keys allowed to bypass it (the release workflow pushes
     the cask with one, see [Automatic releases](#automatic-releases)). The cask is what
     `brew install` trusts.
5. **Tag signing key (optional, recommended).** `release.sh` signs the release tag (`git tag -s`)
   when git has a signing key, and otherwise creates an unsigned annotated tag with a warning
   (`REQUIRE_SIGNED_TAG=1` makes that an error and also requires the tag to verify against
   `.github/allowed_signers`; the release workflow sets it). The release tag key itself is only in
   the environment `release` (see [Signed tags](#signed-tags)), so a tag made on a Mac is signed
   with the maintainer's own key and does not verify against that file. With an SSH key, for
   example:

   ```sh
   git config gpg.format ssh
   git config user.signingkey ~/.ssh/id_ed25519.pub
   ```

   Add the same key to the GitHub account as a *signing* key so the tag shows as verified (GPG works
   too: `user.signingkey` set to the key ID).
6. **Tools.** Xcode (Swift 5.10+, `xcstringstool`, `notarytool`, `stapler`),
   `brew install openvpn openfortivpn openconnect` (bundled into the app, at the versions pinned in
   `release.env`; see [Bundled tools](#bundled-tools)) and `jq` (part of macOS 15 and later, else
   `brew install jq`). No Node.js or npm: the MCP bundle is built with macOS tools and `jq` only.
   Optional: `brew install mcp-publisher`, then `release.sh` also validates
   `dist/server.json` (it only validates; publishing is the workflow's job).

## Automatic releases

### How a release happens

1. Work is merged into `dev` through squash-merged pull requests whose titles follow Conventional
   Commits ([CONTRIBUTING.md](../CONTRIBUTING.md#pull-request-titles)).
2. A pull request from `dev` into `main` is merged with a merge commit. Its checks are the ones of
   `dev` plus `Source branch` (only `dev` may go into `main`).
3. The push to `main` starts **Release**:
   - **Plan** runs `scripts/next-version.sh --notes FILE`. It looks at the commit subjects since the
     highest `vX.Y.Z` tag (merge commits and subjects that are not Conventional Commits are ignored):
     a breaking change (`!` or a `BREAKING CHANGE:` footer) makes a major release, `feat` a minor
     one, `fix` or `perf` a patch; anything else releases nothing and the run ends there. A
     `Release-As: X.Y.Z` line in the merge commit's message sets the version instead
     ([Choosing the version](#choosing-the-version)). The notes
     list those subjects under *Breaking changes*, *New features* and *Fixes*, without the type and
     with GitHub's `(#123)`. They become the GitHub release notes and, together with the notes of
     the releases just before ([Update notes](#update-notes)), the text of the update window.
     Commits with the scope `linux` (`feat(linux): …`, `fix(linux)!: …`) are work on the Linux
     version, which has no release yet: they count for nothing, breaking or not, and are not in the
     notes. Phase 3 of [docs/LINUX.md](LINUX.md#phases), which releases Linux, revisits this.
   - **Build and publish** waits for approval in the environment `release` (Actions → the run →
     *Review deployments*). It then installs `openvpn`, `openfortivpn` and `openconnect` with Homebrew, puts the
     Developer ID identity and the notarytool profile into a temporary keychain, writes the Sparkle
     key and the tag signing key to files, sets up git to sign tags with the latter
     ([Signed tags](#signed-tags)) and runs
     `REQUIRE_SIGNED_TAG=1 scripts/release.sh VERSION --publish --draft --notes-file …`, which
     builds, creates the signed tag, checks its signature before pushing it and uploads everything
     to a **draft** release; the workflow then checks that the tag on GitHub is that verified tag. It then creates a build provenance
     attestation for the dmg, zip and MCP bundle (`actions/attest-build-provenance`), checks its
     Sigstore bundle against the three files and `PassTunnel.dmg` (the dmg's copy, same digest),
     attaches it to the draft as `PassTunnel-VERSION.intoto.jsonl` and publishes the draft with
     `scripts/release.sh VERSION --publish-draft --attach dist/PassTunnel-VERSION.intoto.jsonl`
     (which checks that the draft has all its files; a pre-release is marked as such and never
     becomes "latest"). The provenance has to be attached before publishing, because an immutable
     release takes no new files afterwards. Last, it pushes `dist/passtunnel.rb` to the tap as
     `Casks/passtunnel.rb` (commit `Update PassTunnel to VERSION`). The keychain and the secret
     files are deleted at the end, whatever happened.
   - **MCP Registry** runs `publish-mcp.yml` for the new tag.

### Choosing the version

The version the commits give can be replaced for one release: write a line `Release-As: X.Y.Z`
into the message of the merge commit of the release pull request. For example, the last release is
1.8.0 and `dev` holds one `feat` and some fixes; the commits give 1.9.0, and the release should be
1.8.1:

```sh
gh pr merge 280 --merge --body "$(printf 'Releases 1.8.1.\n\nRelease-As: 1.8.1')"
```

`--body` is the merge commit's message after its subject (the subject stays
`chore: merge dev into main (#280)`). In the web interface: *Create a merge commit* → *Confirm
merge*, and add the line on a line of its own to the extended description before confirming. The
repository fills that description from the pull request's description, so a `Release-As:` line
written there also counts when the description is kept as it is.

- **Plan** prints `PassTunnel 1.8.1 (Release-As in the merge commit; the commits alone give 1.9.0)`
  as its notice and in the run's summary. Check it before approving the release.
- The notes are those of the commits, as without the line: every counted commit under its usual
  heading, so the `feat` is still under *New features* in 1.8.1.
- The line must start the line (`release-as`, `Release-As :` and spaces around the version are
  accepted; text before it on the line is not), and the version must be a stable `X.Y.Z` (no `v`, no
  pre-release) higher than the last release. Several lines must name the same version. A lower or
  equal version, a malformed one or two different ones fail **Plan** with an error, and nothing is
  released.
- With nothing that counts for a release (only `docs`, `chore`, `ci`, … commits since the last
  release), a `Release-As:` line also fails **Plan** rather than releasing commits that change
  nothing for users with empty notes; the line is a mistake there, and it shows.
- Only the merge commit being released is read, and only when it is a merge commit. A
  `Release-As:` line anywhere else is ignored with a warning on the run: in a squash-merged commit on
  `dev` (pull requests into `dev` get blank bodies, but a body written by hand would not count), and
  in the merge of an earlier release pull request whose release never happened. So when a release
  fails and a new release pull request is merged to fix it, write the line again; without it the
  computed version is released.
- A wrong line on a merge that is already on `main` cannot be changed (the merge commit stays). The
  failed run releases nothing; the next release pull request (with a new commit on `dev`) is merged
  with a correct line, and its merge commit is the only one read.

The tagged commit keeps the line, so everything that works out a release's version again reads it
too: the re-run of an unfinished release ([When a run fails](#when-a-run-fails)), which needs the
version to equal the tag on `HEAD`, and `scripts/update-notes.sh`, which works out earlier releases'
notes ([Update notes](#update-notes)). `scripts/test-next-version.sh` and
`scripts/test-update-notes.sh` cover this.

Nothing in the repository is changed by a release: the version is in the tag only (`build-app.sh`
stamps it into the app), and `docs/CHANGELOG.md` is not updated (it covers 1.1.1 and earlier). The
tag is signed ([Signed tags](#signed-tags)); the tag signature, the attestations and the immutable
release are the proof of origin.

### Signed tags

The workflow signs each release tag with an SSH key of its own (ed25519, the secret
`TAG_SIGNING_KEY`), and the tagger is the maintainer's GitHub noreply address
(`Furkanprlk <18267444+Furkanprlk@users.noreply.github.com>`). The key is registered as a signing
key on that account, so GitHub shows the tag as **Verified**. Its public half is in
[`.github/allowed_signers`](../.github/allowed_signers), and anyone can check a tag against it
with git 2.34 or later:

```sh
git clone https://github.com/PassTunnel/passtunnel.git && cd passtunnel
git -c gpg.ssh.allowedSignersFile=.github/allowed_signers tag -v v1.6.0
```

It prints `Good "git" signature for 18267444+Furkanprlk@users.noreply.github.com with ED25519
key SHA256:…` and exits with 0; an unsigned tag (`no signature found`) or a tag signed with another
key (`No principal matched`) makes it fail. Take `.github/allowed_signers` from a checkout you
trust (or compare its key with the one above), not from the tag being checked. `release.sh` runs
the same check (`REQUIRE_SIGNED_TAG=1`) before it pushes the tag, so the workflow never pushes a
tag that fails it, and the workflow compares the tag on GitHub with the verified one afterwards.

Tags up to and including `v1.5.0` are not signed with this key: `v1.1.0` and `v1.1.1` (made on a
Mac) carry the maintainer's own signature, the others are unsigned annotated tags. Releases made on
a Mac ([Releasing from a Mac](#releasing-from-a-mac)) are signed with the maintainer's own key, if
one is set up, and also do not verify against `.github/allowed_signers`.

### Checking the provenance

Every release made by the workflow carries `PassTunnel-VERSION.intoto.jsonl`: the Sigstore bundle
(one JSON line) of the build provenance attestation of `PassTunnel-VERSION.dmg`,
`PassTunnel-VERSION.zip` and `PassTunnel-mcp-VERSION.mcpb`. `PassTunnel.dmg` has the same bytes as
`PassTunnel-VERSION.dmg`, and an attestation is found by the file's SHA-256 digest, not by its name,
so it covers that copy too. It says which commit and which run of `release.yml` built the files, and
is signed with the run's GitHub identity (Sigstore, recorded in the public transparency log). The same attestation is stored on GitHub, so either of these checks a
downloaded file:

```sh
gh attestation verify PassTunnel-1.2.0.dmg -R PassTunnel/passtunnel
gh attestation verify PassTunnel-1.2.0.dmg -R PassTunnel/passtunnel --bundle PassTunnel-1.2.0.intoto.jsonl
gh attestation verify PassTunnel.dmg -R PassTunnel/passtunnel
```

The first asks GitHub for the attestation; the second uses the bundle from the release instead
(offline, apart from Sigstore's trust root). Add
`--signer-workflow PassTunnel/passtunnel/.github/workflows/release.yml` to also require that the
release workflow made it (that value is case-sensitive). The bundle is not listed in `SHA256SUMS`:
that file is uploaded with the draft before the attestation exists, and the bundle is signed
itself. OpenSSF Scorecard's *Signed-Releases* check looks for such a file among the
release's assets (`.intoto.jsonl` counts as provenance). Releases made from a Mac have no
provenance: the attestation needs the workflow's GitHub identity.

### When a run fails

Fix the cause and use Actions → Release → Run workflow on `main`. When `HEAD` already has the tag of
an unfinished release, that version is built again: `release.sh` replaces the draft's files and
removes files it did not build (a provenance bundle of the earlier build would not match the new
files), and a new attestation is attached before the draft is published. `PassTunnel.dmg` is one
of the files it builds: it is copied again from the new disk image and replaces the draft's copy. A
published release is final, and the run then only reports it. The tag that is already on GitHub is
used as it is (the tag ruleset forbids changing or deleting `v*` tags); `release.sh` checks its
signature before the build and stops if it does not verify. Since the workflow checks a tag before
pushing it, that only happens with a tag pushed before tags were signed.

**A failure after the release was published.** The step *Attach the provenance and publish* comes
before *Update the Homebrew tap*. When the tap step (a missing or wrong `TAP_DEPLOY_KEY`, GitHub or
the tap being unavailable) fails, the tag and the published release exist and `appcast.xml` is live
(installed copies are offered the update), but the cask in the tap still has the previous version,
and the job *MCP Registry* is skipped, because it needs *Build and publish* to succeed. Running the
workflow again does not repair that: `HEAD` carries the tag of a published release, so the run only
reports "Already released" and the build job does not start (and a published release takes no new
files). Fix the cause, then do the two steps by hand: the tap as in step 4 of
[Releasing from a Mac](#releasing-from-a-mac), and the registry with Actions → Publish to MCP
Registry → Run workflow → tag `vX.Y.Z`. The cask is not kept anywhere (`dist/passtunnel.rb` was on
the runner): make it from `scripts/homebrew/passtunnel.rb.template` by replacing `@VERSION@` with the
version, `@SHA256@` with the SHA-256 of `PassTunnel-X.Y.Z.dmg` (the line in the release's
`SHA256SUMS`) and `@GITHUB_REPO@` with `GITHUB_REPO` from `release.env`, as `release.sh` does.

### Setup

The environment `release` (Settings → Environments) allows only the branch `main`, needs the
maintainer's approval, and holds these secrets:

| Secret | What |
|---|---|
| `DEVELOPER_ID_P12_BASE64`, `DEVELOPER_ID_P12_PASSWORD` | the Developer ID Application certificate and its private key, as a base64 `.p12` and its password. Export only that one identity. |
| `NOTARY_KEY_P8_BASE64`, `NOTARY_KEY_ID`, `NOTARY_ISSUER_ID` | an App Store Connect API key with the Developer role (Users and Access → Integrations → Team Keys), for notarytool |
| `SPARKLE_PRIVATE_KEY` | the Sparkle EdDSA private key, as `generate_keys -x` writes it |
| `WINDOWS_UPDATE_KEY` | the private key for the app's updates on Windows, as PEM. The workflow for [betas for Windows](#betas-for-windows) uses it ([Signing updates for Windows](#signing-updates-for-windows)) |
| `TAP_DEPLOY_KEY` | the private half of an ed25519 deploy key with write access on `TAP_REPO` |
| `TAG_SIGNING_KEY` | the private half of the ed25519 key that signs release tags, in OpenSSH format without a passphrase. Its public half is `.github/allowed_signers` and a *signing* key of the maintainer's GitHub account; the workflow stops when the secret does not match that file ([Signed tags](#signed-tags)) |

Secrets of an environment are only given to jobs that run in it, so pull requests and forks never
see them. Anyone who can approve a release can sign an update for every installed copy: keep the
GitHub account behind a passkey or security key, and keep the offline backup of the Sparkle key
(see One-time setup), since GitHub secrets cannot be read back.

The branch rulesets (Settings → Rules): `dev` and `main` refuse direct pushes, force pushes,
deletion and unsigned commits; `dev` takes squash merges, `main` merge commits; the required checks
are `Build and test`, `PR title`, `Release scripts`, `Site`, `Linux (x86_64)`, `Linux (aarch64)`,
`Bundled tools` and `Bundled tools on macOS 15`, plus `Source branch` on `main`. `Repeatable build
(macOS)` is not required. Actions must be pinned to full commit SHAs.

The checks on a Mac (`Build and test`, both `Bundled tools`, `Repeatable build (macOS)`) are skipped when
every changed file belongs to the version for Windows, the documents or the website with its checks; GitHub counts a
skipped check as passed. `scripts/needs-mac-checks.sh` has the list. A file that is not in it, or a change
that cannot be read, brings them back. `release.yml` builds the Mac app and holds the pins whatever CI skipped.

A change to the website alone (`site/`, its spec and its checks: `scripts/website-only.sh` has the list) also skips the
Linux builds, the Docker images, the test servers and the builds for Windows. `Linux (x86_64)` and `Linux (aarch64)`
then pass without a build; otherwise they pass only if the builds and tests of both architectures did.

The pins in `release.env` are not enforced by a required check: `Bundled tools` sets
`PASSTUNNEL_ALLOW_UNPINNED_TOOLS` (see [Bundled tools](#bundled-tools)). They are held by `Repeatable
build (macOS)`, which is not required, and by the scheduled `Bundled tool pins` check, which opens an
issue; the release workflow stops on them too, but only after the release is approved.

## Releasing from a Mac

The release workflow runs these same steps. Doing it by hand is for a release the workflow cannot
make (GitHub Actions down) or for test builds. `release.sh` refuses `--publish` except on `main`;
tag from the `main` that is on GitHub, and the tap and the MCP Registry are then not updated for you
(steps 4 and the workflow `Publish to MCP Registry`).


1. **Release notes.** Write them to a file outside the repository, for example with
   `scripts/next-version.sh --notes /tmp/notes.md` (it prints the version too, a `Release-As:` line
   of the merge commit at `HEAD` included, [Choosing the version](#choosing-the-version)), and pass `--notes-file /tmp/notes.md` to every
   `release.sh` call below. Without `--notes-file`, `release.sh` takes the section `## [1.2.0]` of
   [`CHANGELOG.md`](CHANGELOG.md) (a pre-release `1.2.0-rc.1` uses its own section if there is one,
   else the one of `1.2.0`). The notes become the GitHub release notes and, together with the notes
   of the releases just before ([Update notes](#update-notes)), the text of the update window.
2. **Build and check** (nothing is published):

   ```sh
   scripts/release.sh 1.2.0
   ```

   The script stops at the first problem: not on `main`, uncommitted changes, an existing tag, no
   changelog section, a missing identity, notarization profile or Sparkle key, Homebrew tool
   versions that differ from the pins in `release.env`, or no `jq`. It then builds with
   `build-app.sh --sign … --version 1.2.0` (`CFBundleShortVersionString` = the version,
   `CFBundleVersion` = the commit count, which Sparkle compares), notarizes and staples the app,
   makes the Sparkle zip, makes a signed disk image (the app and a link to Applications), notarizes
   and staples it, checks both with Gatekeeper (`spctl`), builds the MCP bundle, and writes:

   | File | |
   |---|---|
   | `dist/PassTunnel-1.2.0.dmg` | download for people |
   | `dist/PassTunnel.dmg` | the same disk image under a name without the version, for the `…/releases/latest/download/PassTunnel.dmg` link; written again by every build (a copy left by an earlier build is deleted first) |
   | `dist/PassTunnel-1.2.0.zip` | Sparkle update archive |
   | `dist/appcast.xml` | Sparkle feed: the feed and the zip are EdDSA-signed, download URLs on the `v1.2.0` release; its notes also cover the releases just before ([Update notes](#update-notes)) |
   | `dist/PassTunnel-mcp-1.2.0.mcpb` | MCP bundle for Claude Desktop and the MCP Registry |
   | `dist/SHA256SUMS` | checksums of the dmg (under both names), zip and MCP bundle |
   | `dist/passtunnel.rb` | Homebrew cask (from `scripts/homebrew/passtunnel.rb.template`) |
   | `dist/server.json` | the MCP Registry entry for this release (for reference; the workflow publishes its own copy) |
   | `dist/release-notes-1.2.0.md` | the changelog section |
   | `dist/notarization-1.2.0.txt` | notarization submission IDs |

   Try the disk image on a clean Mac (or user account) before publishing.
3. **Publish:**

   ```sh
   scripts/release.sh 1.2.0 --publish            # or --publish --draft to review it on GitHub first
   ```

   This repeats the build, creates the tag `v1.2.0` (signed if a signing key is set up, see
   One-time setup; the release tag key of [Signed tags](#signed-tags) is not on the Mac), pushes it, creates a **draft** GitHub release with the dmg (as
   `PassTunnel-1.2.0.dmg` and `PassTunnel.dmg`), zip, MCP bundle, `appcast.xml` and `SHA256SUMS`,
   checks that all six are attached, and only then publishes it (pre-releases are marked as such
   and never become "latest"). Publishing it starts the MCP Registry
   workflow; check that its run under Actions succeeds. With `--draft` it stops before publishing; publish
   the draft on GitHub, run the command again without `--draft`, or publish it without building
   again with `scripts/release.sh 1.2.0 --publish-draft` (`--attach FILE`, repeatable, first uploads
   further files to the draft; that is how the workflow adds the provenance). The feed URL in the app is
   `…/releases/latest/download/appcast.xml`, so installed copies see the update as soon as the
   release is published (not while it is a draft or a pre-release). Pre-release appcasts also use
   the Sparkle channel `beta`, which the app does not follow.
   If the push or the release fails, run the same command again: a tag at `HEAD` is reused, and a
   draft release of the tag gets its assets replaced, `PassTunnel.dmg` included (other files on the
   draft, such as a provenance bundle of an earlier build, are removed). A published release is
   final (with immutable releases GitHub refuses changes); fix problems with a new version.
4. **Homebrew tap.** Copy `dist/passtunnel.rb` to `Casks/passtunnel.rb` in the tap repository
   (`TAP_REPO`), check it and push:

   ```sh
   brew trust passtunnel/tap
   brew audit --cask --online passtunnel/tap/passtunnel
   brew style passtunnel/tap
   brew install --cask passtunnel/tap/passtunnel
   ```

   Since Homebrew 6, casks from a tap that is not trusted are not loaded, so the README's install
   instructions start with `brew trust passtunnel/tap`.

   The cask has `auto_updates true`: Sparkle updates the app, and `brew upgrade` only touches it
   with `--greedy`. Its `zap` also deletes the Keychain items of the service `PassTunnel` (as the
   user, through `security delete-generic-password`). Skip the tap for pre-releases.

## MCP bundle and MCP Registry

`PassTunnel-mcp-VERSION.mcpb` is an [MCP bundle](https://github.com/modelcontextprotocol/mcpb): a zip
with `manifest.json`, the launcher `server/passtunnel-mcp` and the app icon, from
[`packaging/mcpb/`](../packaging/mcpb). It does not contain the app. The launcher runs
`/Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp` (with `--allow-connect` when the
bundle's setting *Allow connect and disconnect* is on; clients pass it as
`PASSTUNNEL_MCP_ALLOW_CONNECT=true`), and prints an install hint and exits 127 when the app is
missing. It never downloads or installs anything. The name must contain "mcp": the registry
refuses bundle URLs without it.

`scripts/build-mcpb.sh VERSION [OUTPUT_DIR]` builds it (`release.sh` calls it with its work
directory; run it alone for a quick check, it signs and publishes nothing). It sets the version in
the manifest, converts `Resources/AppIcon.icns` to a 512×512 `icon.png`, checks the manifest, packs
the three files with `zip`, and checks the result again. It uses only macOS tools and `jq`, never a
package manager: the release Mac holds the signing identity, the Sparkle key and the notarization
credentials, and a three-file zip is no reason to run code fetched from a registry there.
`scripts/build-mcpb.sh --check` only checks that the tools are there (`release.sh` does that before
the build).

- **Reproducible.** The files are packed in a fixed order (`icon.png`, `manifest.json`,
  `server/passtunnel-mcp`) with fixed modes (644, and 755 for the launcher), all dated
  2020-01-01 00:00 UTC, without directory entries or extra attributes (`zip -X -D`). The same sources
  and version give the same SHA-256 on any Mac, whatever its time zone or umask.
- **Manifest checks** (jq, MCPB manifest 0.3, before and after packing): only fields the 0.3 schema
  knows; `manifest_version` `0.3`; `name`, `description` and `author.name` set; `version` is the
  version built; `server.type` `binary`; `server.entry_point` is an executable file in the bundle and
  `server.mcp_config` runs it (`command`, `args`), passing the setting as
  `PASSTUNNEL_MCP_ALLOW_CONNECT`; `compatibility.platforms` contains `darwin`; `tools` are named and
  unique (including the read-only `route_for`); `user_config.allow_connect` is a boolean that
  defaults to `false`; every `${user_config.…}` names a setting; the icon is a PNG.
- **Bundle checks:** `unzip -Z1` lists exactly the three files in order, the launcher is
  `-rwxr-xr-x` in the zip, the extracted files equal the staged ones, `unzip -p … manifest.json`
  reads back as the same JSON, and `unzip -t` passes.

To check a bundle with the official [mcpb CLI](https://github.com/modelcontextprotocol/mcpb) too
(after changing the manifest, or when the MCPB format moves on), do it by hand on a machine without
release credentials, or at least in an empty temporary directory with npm install scripts disabled:
extract the bundle and run the CLI's `validate` on the extracted `manifest.json` and `info` on the
`.mcpb` (it reports the bundle as not signed; MCPB signatures are not used). Then install the bundle in
Claude Desktop. The release itself never runs it.

The registry entry `io.github.PassTunnel/passtunnel` is published by
[`.github/workflows/publish-mcp.yml`](../.github/workflows/publish-mcp.yml), not by `release.sh`,
because the registry only accepts a bundle URL that is publicly reachable, which a draft's assets
are not. When a release is published, the workflow checks out its tag, downloads
`PassTunnel-mcp-VERSION.mcpb` from the release, checks it against `SHA256SUMS` and the version in its
manifest, writes `server.json` with `scripts/make-server-json.sh VERSION SHA256` (the repository's
`server.json` with `version` set to the release and a `packages` entry: `registryType` `mcpb`, the
asset's download URL, `fileSha256`, `transport` stdio), validates it and publishes it, logging in
with the job's GitHub OIDC token (no secret). `release.sh` writes the same file to
`dist/server.json`. So the release commit needs no change to `server.json`: it holds the metadata
(name, description, links), and its `version` is whatever was published last without a bundle; edit
the metadata there and it takes effect with the next release.

- The registry accepts each version once and keeps it. The workflow first asks the registry for the
  version and stops successfully when it is already there, so re-running it is safe; a failed run
  can be re-run as is.
- Pre-releases are skipped. To list one, or to publish a release again after a failed run, use
  Actions → Publish to MCP Registry → Run workflow with the tag (`v1.2.0`).
- A release without a `.mcpb` asset (1.1.0 and earlier) cannot be published by the workflow; the
  run fails with a message.

## Signed appcast

The app sets `SURequireSignedFeed` and `SUVerifyUpdateBeforeExtraction` (`Resources/Info.plist`):
Sparkle rejects an `appcast.xml` without a valid EdDSA signature of the feed itself, and checks the
zip's signature before unpacking it. `generate_appcast` signs the feed when the archived app
requires it (`release.sh` falls back to `sign_update` and checks the result with
`sign_update --verify`). The signature is an XML comment at the end of the file, so any edit to a
generated `appcast.xml` invalidates it; regenerate it instead.

Order of the switch-over: 1.0.0 does not require a signed feed and accepts the signed appcast of the
next release as is. Builds with these settings installed before that release is published (local
builds, a pre-release DMG) see only the unsigned 1.0.0 appcast as "latest", so their update check
fails until the first signed release is out; they never install anything from an unsigned feed.
`SUVerifyUpdateBeforeExtraction` also means the EdDSA key cannot be rotated any more (Sparkle would
otherwise accept a new key on an update signed with the same Developer ID): keep the key safe (see
One-time setup).

## Update notes

Sparkle's update window shows only the notes of the update it offers, so someone going from 1.7.0
straight to 1.8.1 would not see what 1.7.1 and 1.8.0 brought. The appcast item therefore carries
the notes of this release and of up to five releases before it, newest first, each under its
version heading (`## 1.8.1`, `## 1.8.0`, …). `release.sh` gets that Markdown from
`scripts/update-notes.sh VERSION NOTES_FILE` and turns it into the embedded HTML. Only the update
window gets it: the GitHub release, `dist/release-notes-VERSION.md`, the tap and the MCP Registry
keep this release's notes alone.

The earlier releases are the highest stable `vX.Y.Z` tags below the version in the history of the
released commit (pre-release tags never count, and a re-run's own tag is not an earlier release).
Their notes are worked out again from the commit subjects, offline, by
`scripts/next-version.sh --ignore-tag vX.Y.Z vX.Y.Z`, the same way the workflow made them (a
`Release-As:` line of the tagged merge commit included, so a release whose version it set keeps its
notes), rather
than read from the published GitHub releases: no network or `gh` in the build, the same result on
every run, and testable (`scripts/test-update-notes.sh`, in the *Release scripts* check). A tag
whose commits do not give its own version (history before Conventional Commits, such as 1.1.1 and
earlier, or a release made by hand from commits without a `feat`, `fix` or `perf`) has no notes this
way; the list then stops before it, so it never leaves out a release in the middle. A release from a
Mac with a hand-written `--notes-file` gets its notes from its commits here, not its own text.

None of this can stop a release: without earlier notes (the first release, a clone without its
tags, a gap right before this release) or if `update-notes.sh` fails or prints nothing, the window shows this
release's notes alone, as before, and the log has a `warning:` line (an annotation on the run in
GitHub Actions). The appcast also links the whole version history,
`https://github.com/PassTunnel/passtunnel/releases`, as `sparkle:fullReleaseNotesLink`
(`generate_appcast --full-release-notes-url`); it is part of the signed feed like everything else.

## Bundled tools

`openvpn`, `openfortivpn`, `openconnect` and their libraries come from the release Mac's Homebrew.
`bundle-tools.sh` prints the formula versions it bundles and stops the build unless each one
matches its pin in `release.env` (`OPENVPN_VERSION`, `OPENFORTIVPN_VERSION`, `OPENSSL4_VERSION`,
`LZ4_VERSION`, `LZO_VERSION`, `PKCS11_HELPER_VERSION`; for openconnect `OPENCONNECT_VERSION`,
`GNUTLS_VERSION`, `NETTLE_VERSION`, `GMP_VERSION`, `P11_KIT_VERSION`, `LIBTASN1_VERSION`,
`LIBIDN2_VERSION`, `LIBUNISTRING_VERSION`, `GETTEXT_VERSION`, `STOKEN_VERSION`,
`LIBTOMCRYPT_VERSION`, `LIBTOMMATH_VERSION`; the name is the formula in capitals without `@`, `-` as
`_`, so `openssl@3` would be `OPENSSL3_VERSION`). A pin is the Cellar directory name,
including a Homebrew revision such as `1.24.1_1`; a formula without a pin, or a pin that is not
bundled, also stops it. When Homebrew moves a tool to another library (openvpn 2.7.8_1 moved from
`openssl@3` to `openssl@4`), the build lists the new formula as not pinned and the old pin as not
bundled: add the one and remove the other.

To move to new versions:

```sh
brew update
brew outdated openvpn openfortivpn openconnect openssl@4 lz4 lzo pkcs11-helper gnutls nettle gmp \
    p11-kit libtasn1 libidn2 libunistring gettext stoken libtomcrypt libtommath
HOMEBREW_VERIFY_ATTESTATIONS=1 brew upgrade openvpn openfortivpn openconnect   # and the libraries
scripts/build-app.sh                                               # prints the versions it found
```

Read the upstream changelogs (security fixes in particular), set the new versions in `release.env`,
build again and send the pins as a pull request (`fix(deps): bundle openvpn 2.7.8`, so it releases).
The release workflow and the Repeatable build run `brew update`, install `openvpn`, `openfortivpn`
and `openconnect` and upgrade exactly the bundled formulas (the runner image ships older versions of some, which
`brew install` leaves alone), so both stop as soon as Homebrew has moved past a pin; the same pull
request fixes that.

Neither is a gate on pull requests, though: the required `Bundled tools` job runs
`bundle-tools.sh` with `PASSTUNNEL_ALLOW_UNPINNED_TOOLS=1`, so that every pull request does not turn
red the day Homebrew moves, and `Repeatable build (macOS)` is not required. The workflow `Bundled
tool pins` (`.github/workflows/tool-pins.yml`) therefore does the installation of the release
workflow and runs `bundle-tools.sh` without that variable every day (06:23 UTC, and by hand), on
`macos-26`. It builds nothing, and takes a few minutes of a runner (the installation of the
bottles). When a version differs from its pin, or the check fails for another reason, it opens one
issue, "Scheduled run failed: Bundled tool pins", with the table `bundle-tools.sh` printed (formula,
Homebrew's version now, status against the pin) and a link to the run, or adds a comment to that
issue while it is open. It does not close it when the check passes again: the pull request that
moves the pins does (`Closes #N`). The other scheduled workflows (`Fuzz` and `Cisco AnyConnect
tunnel`) report a failed or timed-out run the same way, in the issues "Scheduled run failed: Fuzz"
and "Scheduled run failed: Cisco AnyConnect tunnel" (`.github/actions/report-failure`). A new `OPENCONNECT_VERSION` also needs that tarball's SHA-256 (Homebrew's formula
pins it) in `Tests/globalprotect/fake-gp-server.sha256`, in the same pull request: the GlobalProtect sign-in
tests take their server from it and stop on a hash file for another version, and the required
`Release scripts` job checks that the file names the pinned version. For a local build against other
versions, `PASSTUNNEL_ALLOW_UNPINNED_TOOLS=1 scripts/build-app.sh` only warns; `release.sh`
refuses to run with it set.

### Minimum macOS of the tools

The bottles are built for the newest macOS. `bundle-tools.sh` (so every build, the release's
included) ends with `scripts/check-tool-symbols.sh`, which fails when a bundled tool or dylib imports
from macOS a symbol its minimum macOS does not export ([ARCHITECTURE.md](ARCHITECTURE.md), Minimum macOS
of the tools):

```
error: Frameworks/libopenconnect.5.dylib imports _strchrnul from /usr/lib/libSystem.B.dylib, which macOS 13.0 does not export (built for macOS 26.0)
```

A new tool version that does this would abort at launch on older Macs. Keep the old pin and report it
upstream, build the tool for the older macOS ourselves, or, for a tool the app can refuse below a later
macOS (as Cisco AnyConnect below 15.4), raise its minimum in `TOOL_MINIMUMS` together with that
refusal in the app. A weak import (the tool copes with the symbol missing) can be allowed in
`WEAK_IMPORTS` after reading the tool's code. `scripts/test-check-tool-symbols.sh` is its self-test
(the `Bundled tools` CI job runs it), and `Bundled tools on macOS 15` runs each tool with `--version`
on the oldest arm64 runner.

The symbol lists in `scripts/system-symbols/<version>/` come from SDKs of that macOS version
(`SOURCES` names them, with the checksums of the stubs read). When a tool starts to load another macOS
library ("has no symbol list"), or a tool needs a list for another version, write them with an SDK of
that version, or with the SDKs just before and after it (a symbol is then listed when both export it;
the script refuses a set of SDKs that are all newer than the version):

```sh
scripts/make-system-symbols.sh 13.0 MacOSX12.3.sdk MacOSX13.1.sdk -- /usr/lib/libSystem.B.dylib \
    /usr/lib/libresolv.9.dylib /usr/lib/libutil.dylib /usr/lib/libz.1.dylib   # a new library
scripts/make-system-symbols.sh 15.4 MacOSX15.4.sdk -- /usr/lib/libSystem.B.dylib …
```

Without install names it rewrites the libraries already listed for that version. An SDK is the
`Contents/Developer/Platforms/MacOSX.platform/Developer/SDKs/MacOSX*.sdk` of the Xcode that shipped it
(12.3: Xcode 13.3, 13.1: Xcode 14.2, 15.4: Xcode 16.3; the Command Line Tools for Xcode 26 also
install `/Library/Developer/CommandLineTools/SDKs/MacOSX15.4.sdk`, with the same stubs, which the 15.4
lists were made from); only its `SDKSettings.json` and the `.tbd` stubs are read (llvm-readtapi of
the current Xcode, and jq). The 15.4 lists are for openconnect's closure (`TOOL_MINIMUMS`); a library
it shares with `openvpn` or `openfortivpn` is held to 13.0, the lower of the two.

### Tool cdhash pins

The helper runs only the exact tool and library builds it shipped with: it copies `openvpn`,
`openfortivpn`, `openconnect` (not run yet) and the dylibs in `Contents/Frameworks` into `/var/run/passtunnel/tools/<helper build>/`
(root-owned) and checks every copy against the pins before running the tools from there.
`build-app.sh` therefore signs the bundled tools and their libraries **before** compiling, writes the
cdhash of every architecture of `openvpn`, `openfortivpn`, `openconnect`, `dns-updown` and every
`Contents/Frameworks/*.dylib` to `Sources/PassTunnelShared/PinnedTools+Generated.swift`
(gitignored, deleted when the script exits) and builds with `swift build -c release -Xswiftc
-DPASSTUNNEL_TOOL_PINS`. Without that define (`swift build`, `swift test`) nothing is pinned and the
helper only checks the tools' signing identifier and Team ID.

- Never re-sign anything in `Contents/Resources/bin` or a dylib in `Contents/Frameworks` after the
  build (by hand or in a script): a new signature changes the cdhash, and the helper then refuses to
  start the tools. To change a tool, a library or the identity, run `build-app.sh` again.
- The script checks that each bundled tool's and dylib's cdhashes are in the pins and in the signed
  helper binary, and a `--sign` build fails unless `openvpn`, `openfortivpn`, `openconnect` and every
  bundled dylib are pinned.
- A `PinnedTools+Generated.swift` left by an interrupted build changes nothing for `swift build` /
  `swift test` (its contents are inside `#if PASSTUNNEL_TOOL_PINS`); the next `build-app.sh` rewrites it.

## Linux tarball

Not part of a release yet: Linux is released from phase 3 of [docs/LINUX.md](LINUX.md#phases), and
`release.sh` and the release workflow build only the Mac files. `scripts/build-linux.sh --version
1.2.0` builds `dist/passtunnel-1.2.0-linux-<arch>.tar.gz` on Linux (in the `swift:6.4.1-jammy`
container, once per architecture), with the commit count as its build number, as `build-app.sh`
gives the app; the CI jobs `Linux release` build it for every pull request with the development
version `0.0.0-dev` and keep it as a workflow artifact. See [docs/LINUX.md](LINUX.md#distribution).
Its two product builds (`--product passtunnel` and `--product passtunneld`; not the
`--show-bin-path` call after them) run through `scripts/swift-retry.sh`, which runs a build once more
when the toolchain's build system crashed while planning it (exit 139, "Program crashed" with a
`swift-build` frame in the report), up to twice more when SwiftPM could not download a dependency (a
line of its output starting with SwiftPM's own `error: failed downloading …`, `error: Failed to clone
repository …` or `error: Couldn't fetch updates …`), and never otherwise. Both happen before anything is compiled and produce no output, so the tarball is the
same as without them. `release.sh` and `build-app.sh` resolve the dependencies through the same
script before they build (`swift package resolve`, which changes nothing that is built).

## Windows installer

`scripts/build-windows-installer.ps1` builds it on Windows, and the workflow "Windows installer" tries it. A stable release does not have it yet, only [betas](#betas-for-windows)
([WINDOWS_INSTALLER.md](WINDOWS_INSTALLER.md#publishing-it-with-a-release)). For that, `release.yml` would have to:

1. have a job on `windows-2025` after **Plan**, for which `.github/workflows/windows-build.yml` can be called with the planned version, as the betas do.
   It needs Python, which that runner has, and no secret while the installer is unsigned. It takes about 15 minutes, before the approval is asked for;
2. hand on the three files it makes: `PassTunnel-X.Y.Z-Windows-x64.exe`, `PassTunnel-X.Y.Z-Windows-SHA256SUMS.txt` and
   `PassTunnel-X.Y.Z-Windows-third-party-source.zip`. The last one is not optional: the GPL wants OpenVPN's source in the same place as the installer;
3. have the job **Build and publish** wait for it, check the files against the hashes, attest them like the Mac's
   ([Checking the provenance](#checking-the-provenance)), and add one `--attach` for each to the call of `release.sh --publish-draft`. Later is too late: a
   published release cannot be changed;
4. sign the installer for the app's own updates and add that file too ([below](#signing-updates-for-windows));
5. say in the notes that the installer is unsigned, and how to check its hash.

A stable release then has, beside the Mac's files and in the same draft:

| File | |
|---|---|
| `PassTunnel-X.Y.Z-Windows-x64.exe` | the installer |
| `PassTunnel-X.Y.Z-Windows-x64.update` | what the app checks it with. Without it the app shows the version and its page, but cannot install it |
| `PassTunnel-X.Y.Z-Windows-SHA256SUMS.txt` | for people who check by hand |
| `PassTunnel-X.Y.Z-Windows-third-party-source.zip` | the source the GPL wants |

The names must be exactly these: the app looks for the first two. A release without them, for the Mac alone, is fine: the app for Windows goes on offering the one before.

### Signing updates for Windows

```sh
scripts/sign-windows-update.sh X.Y.Z PassTunnel-X.Y.Z-Windows-x64.exe windows/Shared/update-key.pem < PRIVATE_KEY
```

writes the `.update` file beside the installer. It needs bash, openssl and perl, which a Mac has, so it can run on the Mac in **Build and publish**, after the hashes were checked. The key comes from standard input. It fails if the key
does not belong to the public one in the app, if the file does not say of itself that it is the installer of X.Y.Z, and if it is larger than the 512 MiB that the app takes. What a file says of itself, in its version
resource, finds a mix-up and proves nothing about where the file comes from: that is what the hashes are for. Nor does the script see which public key is inside the installer. `scripts/test-sign-windows-update.sh` tries it with keys of its own. If the installer gets an Authenticode signature one day, that comes first, because it changes the file.

**Once, by the owner**, before the first installer that is given to anybody. An installed version without the public key has to be updated by hand:

1. On the Mac, make the pair outside the repository:

   ```sh
   (
     set -e
     umask 077
     mkdir ~/.passtunnel-update-key
     tmutil addexclusion ~/.passtunnel-update-key
     openssl ecparam -name prime256v1 -genkey -noout -out ~/.passtunnel-update-key/private.pem
     openssl ec -in ~/.passtunnel-update-key/private.pem -pubout -out ~/.passtunnel-update-key/public.pem
     echo "The pair is ready"
   )
   ```

   It stops at the first problem, so go on only after "The pair is ready". If the folder is there already, it stops before anything else, and a key in it stays as it is: look what it is before you delete it.
   Not on the Desktop or in Documents: iCloud may copy these folders. `tmutil` keeps it out of Time Machine.
2. Keep a copy of the private file offline, beside Sparkle's. **Without it, installed copies cannot update themselves any more**, and need one update by hand.
3. Put it into the environment `release` as the secret `WINDOWS_UPDATE_KEY`: `gh secret set WINDOWS_UPDATE_KEY --env release --repo PassTunnel/passtunnel < ~/.passtunnel-update-key/private.pem`.
4. Copy the public half into the repository (`cp ~/.passtunnel-update-key/public.pem windows/Shared/update-key.pem`) and merge it through a pull request.
5. When the copy of step 2 can be read and the secret is there, delete the folder from the Mac (`rm -rf ~/.passtunnel-update-key`).

**If the key has to change**, the installed copies still know only the old one. So exactly one version carries the new public key and is signed with the old private one:

1. Keep the old public key: `git show origin/main:windows/Shared/update-key.pem > old-update-key.pem`. Make the new pair as above, and merge the new public key.
2. Sign that one version with `scripts/sign-windows-update.sh X.Y.Z INSTALLER old-update-key.pem < OLD_PRIVATE_KEY`. With the new public key as the third word the script refuses, and rightly: no installed copy would take it.
3. Then put the new private key into the environment. All later versions are signed with it. Whoever skipped that one version has to download by hand, which its notes and those of the next ones should say.

If the old key has leaked, do this at once: until a copy has the new key, whoever has the old one can sign for it.

**A release that must not be installed any more** needs a higher version. Taking it back does not end offers by an old answer ([Finding one](WINDOWS_INSTALLER.md#finding-one)).

### Betas for Windows

A beta for Windows is a GitHub release of its own, so that nothing changes for the Mac:

- The tag is `vX.Y.Z-beta.N`, where X.Y.Z is the version it leads to and higher than the last stable one. `v1.9.0-beta.2` comes after `v1.9.0-beta.1` and before `v1.9.0`.
- It is a **pre-release**, never "latest", and has the four files above, the proof of the build (`PassTunnel-X.Y.Z-beta.N-Windows.intoto.jsonl`) and nothing for the Mac: no disk image, zip or `appcast.xml`. The Homebrew tap and the MCP Registry stay as they are. `releases/latest` leaves pre-releases out, so
  Sparkle and the download links do not see it.
- `scripts/next-version.sh` counts only `vX.Y.Z` tags, so a beta changes no stable version.
- `scripts/build-app.sh` without `--version` takes the number from the nearest tag. A build made by hand on a Mac right after a beta's tag is therefore called X.Y.Z. A release always gives the version.
- The environment `release` is open to the branch `main` alone, so a beta is published only from there, and has what `main` has.
- Apps for Windows with a stable version do not offer it, unless "Get beta versions" is on ([Updates](WINDOWS_INSTALLER.md#finding-one)).

**To publish one**, start the workflow [`Windows beta`](../.github/workflows/windows-beta.yml) on `main`:

1. Everything the beta should have is on `main`. A merge of `dev` with a `feat` or `fix` also makes a stable release for the Mac, as always. Wait until that is published, because the beta has to be higher.
2. Choose the version: **one patch above the last stable release**, so `1.9.1-beta.1` after `1.9.0`, and then `-beta.2`. The next stable version is never below that. With `1.10.0-beta.1`, people who have the beta would
   not be offered a stable `1.9.1`. The workflow refuses every other X.Y.Z and names the version it expects. Only a rehearsal takes any higher one.
3. Actions → Windows beta → Run workflow → branch `main`, the version, and what is new. Or:
   `gh workflow run windows-beta.yml --ref main -f version=1.9.1-beta.1 -f changes='- First beta'`.
4. It checks the version and the public key, builds without any secret, and opens the installer on Windows 11. That takes up to an hour. Then approve it in the environment `release`.
5. It compares the files with the hashes that the build has told, signs the installer for the app's updates, attests the files, pushes the signed tag, makes a draft, compares what GitHub has with what it sent, publishes
   the pre-release, and compares the published files once more.

People download it at <https://passtunnel.github.io/windows/>, which always leads to the newest installer for Windows ([WEBSITE.md](WEBSITE.md#windows-page)), or on the page of the release. GitHub has no such link of its own for pre-releases.

**A rehearsal** (`-f rehearsal=true`, on any branch) does the same up to the notes, with a key that is made for the run and thrown away, and without the environment, secrets or rights to write. It also runs for pull requests that
change the two workflows or the script. It does not try the last part, which needs GitHub: `scripts/test-windows-beta.sh` (CI job "Release scripts") does that with a made-up one.

**When it fails** before "Publish the pre-release", nothing is published: fix the cause and start it again with the same version. After the tag was pushed, take the next number: a tag or release that is there, a draft too, is
never changed. Delete a draft that is left by hand.

A beta has not been through the [proof of the installer](WINDOWS_INSTALLER.md#checks): that ran for the pull requests that changed it. If in doubt, run "Windows installer" on `main` first.

## Verifying a release

The build is repeatable: building the same commit again, with the same Xcode and the same Homebrew
bottles of the bundled tools, gives the same `PassTunnel.app` byte for byte apart from the code
signatures. The signatures cannot be repeated (only the maintainer's Developer ID key makes them, and
they carry a secure time stamp), and neither can what contains them: the disk image and the zip
hold the signed and stapled app, and the disk image is signed and notarized itself. What is compared
is therefore the app inside them, with every signature removed: `codesign --remove-signature` on
copies of each Mach-O file, and the `_CodeSignature/CodeResources` files and the stapled ticket
(`Contents/CodeResources`) left out. `scripts/compare-app.sh A.app B.app` does exactly that.

To check a release (from the first one made with this script; earlier versions lack `--tools-from`):

```sh
git clone https://github.com/PassTunnel/passtunnel && cd passtunnel
git checkout v1.2.0
ditto -x -k PassTunnel-1.2.0.zip /tmp/release     # or copy PassTunnel.app out of the disk image
plutil -extract DTXcodeBuild raw /tmp/release/PassTunnel.app/Contents/Info.plist   # the Xcode to use
brew install openvpn openfortivpn openconnect      # the versions in scripts/release.env
scripts/verify-build.sh /tmp/release/PassTunnel.app
```

`verify-build.sh` refuses to run with another Xcode than the one in `DTXcodeBuild` (choose one with
`xcode-select -s` or `DEVELOPER_DIR`). It builds the checked-out commit in a new worktree with
`build-app.sh --version <the app's version> --tools-from <the app>` and compares the result with
`compare-app.sh`; it prints each file that differs and fails, or ends with `same apart from the code
signatures`. A difference in `Contents/Resources/bin` or `Contents/Frameworks` stops the build
earlier, at `--tools-from`. What it relies on:

- **The tools and the pins.** The helper and the app have the cdhashes of the signed tools compiled
  in ([Tool cdhash pins](#tool-cdhash-pins)), which depend on the Developer ID signature.
  `--tools-from` checks that each tool and dylib of the release is this build's apart from its
  signature and then uses the release's signed copies instead of signing its own, so the rebuild
  pins the same cdhashes.
- **The bundled tools** are Homebrew's bottles for the macOS version of the build (the release
  workflow runs on `macos-26`), copied unmodified apart from their load paths and the configuration
  paths overwritten in `libp11-kit` and `libgnutls` (the same bytes every time). They are the same
  only if the bottle is the same: Homebrew can publish a new bottle of the same version (a new
  `rebuild`), and bottles for other macOS versions are other builds. The build of the tools
  themselves is Homebrew's, outside this repository.
- **The length of the build path.** Swift (6.4.1 and earlier) compiles the length of each source
  file's absolute path, though not the path itself, into optimized code: the file-name length
  passed to `swift_isEscapingClosureAtFileLocation`, for example at every inlined
  `DispatchQueue.sync` (the Swift main branch no longer does it, swiftlang/swift `3cb4db3`). The
  rebuild must therefore run in a directory whose path has as many characters as the original
  build's. `verify-build.sh` makes its worktree at such a path in `/private/tmp`, by default 40
  characters, the length of the release workflow's `/Users/runner/work/passtunnel/passtunnel`; a
  release built on a Mac needs `--path-length` with the length of its checkout's path.
- **The version stamps.** `CFBundleVersion` is the commit count (a full clone, not a shallow one).
  `PTGitDescribe` is `git describe` of the commit with a 12-digit hash, leaving out the tags on the
  commit itself, so it is the same before the release's tag exists (`release.sh` creates it after
  the build) and at the tag. `DTXcodeBuild` is the Xcode build.

`build-app.sh` links without a debug map (`-Xlinker -S`): the map named every object file by its
absolute path in `.build` with its modification time, so two builds of the same checkout differed.
No dSYM is made from it, and the symbol table stays. The workflow **Repeatable build**
(`.github/workflows/repeatable.yml`, not a required check) runs `verify-build.sh` on an ad-hoc build
of every pull request and push (with the Homebrew tools held to the pins in `release.env`, as in a release), and builds the Linux tarball twice, from two copies of the checkout, and compares
the two.

The [Linux tarball](#linux-tarball) is repeatable as well: `build-linux.sh` in the documented
container, with the checkout mounted at `/src`, gives the same tarball for the same commit, version
and build number. The fixed `/src` matters as on the Mac (the path is in BoringSSL's file names and
its length in Swift's code). The files are in name order, owned by root and dated at the commit (or
`SOURCE_DATE_EPOCH`), gzip writes no name or time stamp, and the build makes no debug information
(`-debug-info-format none`): Swift's named the Clang modules by their signatures in the module
cache, which change from one build to the next, and although `strip --strip-debug` removed it, the
build ID (a hash the linker computes over everything, debug information included) differed. Check a tarball by building it again and
comparing the SHA-256 digests.

## Local test runs

`scripts/release.sh 1.2.0-rc.1 --allow-branch` builds from the current branch (still needs a
clean tree); `--skip-notarize` skips notarization and stapling for a quick look. Neither can be
combined with `--publish`. Running the built app from `dist/` or `build/` never replaces the
installed helper on its own: the automatic helper update only runs from `/Applications`.

## Trying an update

`passtunnel update` and the app's own update can be tried without a release, the installed app or the real key:

1. Make a key with CryptoKit (`Curve25519.Signing.PrivateKey`, the base64 of its 32 bytes in a file), not with `generate_keys`, which
   uses the login keychain.
2. Build two copies of the app with another bundle identifier, two values of `CFBundleVersion`, the test key as
   `SUPublicEDKey`, `http://127.0.0.1:PORT/appcast.xml` as `SUFeedURL` and `NSAllowsLocalNetworking`; sign them ad hoc.
   Put a small program in as `CFBundleExecutable` beside `Contents/MacOS/PassTunnel`: macOS opens the app without the
   variables below, and PassTunnel itself would then use the real profiles.
3. Zip the newer one, sign the zip and then the appcast with `sign_update --ed-key-file`, and serve both with `python3 -m http.server`.
4. Run `Contents/MacOS/PassTunnel update` of the older one with `PASSTUNNEL_HOME` and `PASSTUNNEL_KEYCHAIN_SERVICE` set.

## After an update

Sparkle replaces the app while the helper keeps running the old build (and the tunnels it runs).
On launch the app sees that the helper's build differs. When the app runs from `/Applications` and
the helper is an older build (lower `CFBundleVersion`, which is why it must only grow), and no
PassTunnel session is active (no `openvpn`/`openfortivpn` started by a PassTunnel helper, for any
user), it re-registers the helper right away, which needs no approval. With sessions active,
Settings → Helper shows "Needs an update", the app notifies once, and the update runs as soon as the
last session ends. A newer helper is never replaced on its own. The decision is `HelperAutoUpdate`
in Core.
