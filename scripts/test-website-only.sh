#!/bin/bash
# Self-test of scripts/website-only.sh. Runs in CI (ci.yml, "Release scripts") and locally:
#
#   scripts/test-website-only.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SCRIPT="$ROOT/scripts/website-only.sh"
FAILED=0

# expect true|false <file>...
expect() {
    local want="$1" got
    shift
    got="$(if [[ $# -gt 0 ]]; then printf '%s\n' "$@"; fi | "$SCRIPT" 2>/dev/null)"
    [[ "$got" == "$want" ]] || { echo "FAIL: '$got' instead of '$want' for: $*" >&2; FAILED=1; }
}

LIST=(site/index.html site/assets/img/og.png docs/WEBSITE.md scripts/check-site.sh scripts/test-windows-download.js
    .github/workflows/site.yml)
for file in "${LIST[@]}"; do expect true "$file"; done
expect true "${LIST[@]}"

# One file is enough, wherever it stands.
expect false site/index.html README.md
expect false Sources/PassTunnelCore/Profile.swift site/index.html

for file in README.md docs/APP.md windows/a.cs Package.swift scripts/website-only.sh .github/workflows/ci.yml \
    Sources/site/a.swift site.swift '"site/\303\274.html"' something-new; do
    expect false "$file"
done

# Nothing is known.
expect false
expect false ""

# The last name without an end of line.
[[ "$(printf 'site/index.html\nPackage.swift' | "$SCRIPT" 2>/dev/null)" == false ]] || { echo "FAIL: the last line is not read" >&2; FAILED=1; }

# The workflows that GitHub does not start for these files have the same list.
for workflow in windows repeatable; do
    for path in 'site/\*\*' docs/WEBSITE.md scripts/check-site.sh scripts/test-windows-download.js .github/workflows/site.yml; do
        grep -q "^      - '\{0,1\}$path'\{0,1\}$" "$ROOT/.github/workflows/$workflow.yml" ||
            { echo "FAIL: $workflow.yml does not ignore $path" >&2; FAILED=1; }
    done
done

[[ "$FAILED" == 0 ]] && echo "website-only.sh: ok"
