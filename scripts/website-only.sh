#!/bin/bash
# Says whether a change is about the website alone (docs/WEBSITE.md), which needs only the checks of the
# website: .github/workflows/ci.yml skips the builds then. The names of the changed files come in, one a
# line, as `git diff --name-only --no-renames` writes them; `true` or `false` goes out.
#
# `true` only if every file is in the list below. No names at all is `false`: of such a change nothing is
# known. The lists of paths-ignore in windows.yml and repeatable.yml are the same as this one.
set -euo pipefail

any=false
while IFS= read -r file || [[ -n "$file" ]]; do
    [[ -n "$file" ]] || continue
    any=true
    case "$file" in
        site/* | docs/WEBSITE.md) ;;
        scripts/check-site.sh | scripts/test-windows-download.js | .github/workflows/site.yml) ;;
        *)
            echo "not the website: $file" >&2
            echo false
            exit 0
            ;;
    esac
done

echo "$any"
