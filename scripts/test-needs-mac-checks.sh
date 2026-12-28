#!/bin/bash
# Self-test of scripts/needs-mac-checks.sh. Runs in CI (ci.yml, "Release scripts") and locally:
#
#   scripts/test-needs-mac-checks.sh
set -euo pipefail

SCRIPT="$(cd "$(dirname "$0")" && pwd)/needs-mac-checks.sh"
FAILED=0

# expect true|false <file>...
expect() {
    local want="$1" got
    shift
    got="$(if [[ $# -gt 0 ]]; then printf '%s\n' "$@"; fi | "$SCRIPT" 2>/dev/null)"
    [[ "$got" == "$want" ]] || { echo "FAIL: '$got' instead of '$want' for: $*" >&2; FAILED=1; }
}

expect false windows/PassTunnel.App/Live/Connector.cs
expect false Tests/windows/app/WindowsChecks.cs docs/WINDOWS_APP.md site/tr/index.html README.md
expect false .github/workflows/windows-beta.yml
expect false scripts/check-site.sh scripts/test-windows-download.js .github/workflows/site.yml site/index.html
expect true scripts/check-site.sh scripts/build-app.sh

# One file is enough, wherever it stands.
expect true windows/a.cs Sources/PassTunnelCore/Profile.swift
expect true Sources/PassTunnelCore/Profile.swift windows/a.cs
expect true docs/APP.md Tests/PassTunnelCoreTests/PlatformTests.swift

for file in Package.swift Package.resolved Resources/Info.plist THIRD_PARTY_NOTICES.md LICENSE fixtures/a.json \
    scripts/release.env scripts/bundle-tools.sh scripts/needs-mac-checks.sh \
    .github/workflows/ci.yml .github/workflows/release.yml Tests/ocserv/cut.sh; do
    expect true "$file"
done

# Names that only look like it, one that git quotes, and one that is new to the list.
expect true Sources/windows/a.swift
expect true windows.swift
expect true Sources/README.md
expect true '"docs/\303\274.md"'
expect true something-new

# Nothing is known.
expect true
expect true ""

# The last name without an end of line.
[[ "$(printf 'windows/a.cs\nPackage.swift' | "$SCRIPT" 2>/dev/null)" == true ]] || { echo "FAIL: the last line is not read" >&2; FAILED=1; }

[[ "$FAILED" == 0 ]] && echo "needs-mac-checks.sh: ok"
exit "$FAILED"
