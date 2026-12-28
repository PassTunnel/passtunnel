#!/bin/bash
# Says whether a change needs the checks that run on a Mac (.github/workflows/ci.yml and
# repeatable.yml). The names of the changed files come in, one a line, as `git diff --name-only
# --no-renames` writes them; `true` or `false` goes out.
#
# `false` only if every file is in the list below: the version for Windows, the documents and the
# website with its checks. Neither the Mac app nor its bundled tools are made from them, and the tests that read them
# (ProjectLinksTests) run on Linux as well. Everything else needs a Mac, and so does a change of which
# nothing is known: no names at all.
set -euo pipefail

any=false
while IFS= read -r file || [[ -n "$file" ]]; do
    [[ -n "$file" ]] || continue
    any=true
    case "$file" in
        windows/* | Tests/windows/*) ;;
        .github/workflows/windows*.yml) ;;
        docs/* | site/*) ;;
        # The checks of the website and the workflow that publishes it.
        scripts/check-site.sh | scripts/test-windows-download.js | .github/workflows/site.yml) ;;
        # Not THIRD_PARTY_NOTICES.md and not LICENSE: they are about what the app brings with it.
        README.md | SECURITY.md | CONTRIBUTING.md | GOVERNANCE.md | ROADMAP.md | CODE_OF_CONDUCT.md) ;;
        *)
            echo "needs a Mac: $file" >&2
            echo true
            exit 0
            ;;
    esac
done

if [[ "$any" == true ]]; then echo false; else echo true; fi
