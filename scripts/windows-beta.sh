#!/usr/bin/env bash
# A beta for Windows as a GitHub release of its own (docs/RELEASING.md, "Betas for Windows"). The workflow .github/workflows/windows-beta.yml runs
# these in this order:
#
#   scripts/windows-beta.sh check VERSION [--rehearsal]
#       Before the build: VERSION is X.Y.Z-beta.N, one patch above the last stable version and higher than every version there is a tag for, and
#       windows/Shared/update-key.pem is a public key for the app's updates. With --rehearsal, which publishes nothing, that file may be missing and
#       X.Y.Z may be any higher one.
#   scripts/windows-beta.sh sign VERSION FOLDER HASHES [PUBLIC_KEY] < PRIVATE_KEY
#       FOLDER must have the three files of build-windows-installer.ps1 and nothing else, with the hashes in the file HASHES ("hash  name" lines, which
#       the job that built them has told). Then writes the .update file (sign-windows-update.sh). PUBLIC_KEY is only for a rehearsal.
#   scripts/windows-beta.sh notes VERSION FOLDER [CHANGES]
#       Prints the release notes. CHANGES is a file with what is new, in Markdown.
#   scripts/windows-beta.sh publish VERSION FOLDER NOTES
#       Checks again, makes the signed tag and pushes it, makes a draft with the files, compares them with FOLDER, and publishes it as a pre-release that
#       is never "latest". Then compares what is published with FOLDER again. FOLDER must have the five files. A tag or a release that is
#       there, a draft too, is never changed: the next attempt takes the next N. Needs gh and a git that may push and has the key for tags.
#
# Runs on Linux and on a Mac. Only `publish` changes anything outside FOLDER.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck disable=SC1091 # Checked by whoever writes it: only names and versions.
source "$ROOT/scripts/release.env"
PAGE="https://passtunnel.github.io/windows/"

fail() {
    echo "windows-beta: $1" >&2
    [[ "${GITHUB_ACTIONS:-}" != true ]] || echo "::error title=Beta for Windows::$1" >&2
    exit 1
}
usage() { fail "usage: $0 check VERSION [--rehearsal] | sign VERSION FOLDER HASHES [PUBLIC_KEY] | notes VERSION FOLDER [CHANGES] | publish VERSION FOLDER NOTES"; }

(($# >= 2)) || usage
command="$1" version="$2"
shift 2
# What the app, the installer's script and sign-windows-update.sh take, and only betas. Nothing that was typed is printed before this.
number='(0|[1-9][0-9]{0,4})'
[[ "$version" =~ ^$number\.$number\.$number-beta\.([1-9][0-9]{0,3})$ ]] || fail "the version of a beta is X.Y.Z-beta.N, for example 1.9.1-beta.1"
tag="v$version"
name="PassTunnel-$version-Windows"
built=("$name-SHA256SUMS.txt" "$name-third-party-source.zip" "$name-x64.exe")
published=("${built[@]}" "$name-x64.update" "$name.intoto.jsonl")

hash_of() { openssl dgst -sha256 -r "$1" | cut -d ' ' -f 1; }

# expect_files FOLDER NAME...: these are there, not empty, and nothing else is.
expect_files() {
    local folder="$1" file
    shift
    for file in "$@"; do [[ -f "$folder/$file" && ! -L "$folder/$file" && -s "$folder/$file" ]] || fail "$file is missing or empty"; done
    [[ "$(find "$folder" -mindepth 1 | wc -l)" -eq $# ]] || fail "$folder has more than the files of $version"
}

# A number that sorts like the version. A stable version comes after its betas.
order() {
    [[ "$1" =~ ^v?$number\.$number\.$number(-beta\.([1-9][0-9]{0,3}))?$ ]] || return 1
    printf '1%05d%05d%05d%05d\n' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "${BASH_REMATCH[3]}" "${BASH_REMATCH[5]:-10000}"
}

# From GitHub and not from this clone, which may be older. With --rehearsal, X.Y.Z may be any higher one.
check_version() {
    local tags one highest="" stable="" value base expected next=1
    tags="$(git -C "$ROOT" ls-remote --tags --refs origin 'v*')" || fail "the tags on GitHub cannot be read"
    tags="$(cut -f 2 <<<"$tags" | sed 's|^refs/tags/||')"
    [[ -n "$tags" ]] || fail "GitHub has no tags, which cannot be"
    while IFS= read -r one; do
        [[ "$one" != "$tag" ]] || fail "the tag $tag exists. It is never changed: take the next number"
        value="$(order "$one")" || continue
        [[ -n "$highest" && "$value" < "$(order "$highest")" ]] || highest="$one"
        [[ "$one" == *-* || ( -n "$stable" && "$value" < "$(order "$stable")" ) ]] || stable="$one"
    done <<<"$tags"
    [[ -n "$stable" ]] || fail "GitHub has no tag of a stable version, which cannot be"
    base="${stable#v}"
    base="${base%.*}.$((${base##*.} + 1))"
    while IFS= read -r one; do
        if [[ "$one" =~ ^v([0-9.]+)-beta\.([1-9][0-9]{0,3})$ && "${BASH_REMATCH[1]}" == "$base" ]] && ((BASH_REMATCH[2] >= next)); then next=$((BASH_REMATCH[2] + 1)); fi
    done <<<"$tags"
    expected="the next beta is $base-beta.$next"
    # Otherwise the app and the page for downloads would go on offering the other one.
    [[ "$(order "$version")" > "$(order "$highest")" ]] || fail "$version is not higher than $highest, so nobody would be offered it: $expected"
    # Whoever has a beta of a later version would not be offered the next stable one.
    [[ "${1:-}" == --rehearsal || "${version%-beta.*}" == "$base" ]] || fail "$version is not one patch above the last stable version, $stable: $expected"
    echo "$version is higher than $highest"
}

check_public_key() {
    local file="$1" about
    ! grep -q "PRIVATE KEY" "$file" || fail "$file has a private key in it. If it was pushed, everybody has it: make a new pair (docs/RELEASING.md, Signing updates for Windows)"
    about="$(openssl ec -pubin -in "$file" -noout -text 2>/dev/null)" || about=""
    [[ "$(grep -c -e '-----BEGIN' "$file")" == 1 && "$about" == *prime256v1* ]] \
        || fail "$file is not a public key of the kind the app takes (docs/RELEASING.md, Signing updates for Windows)"
}

# same_files FOLDER TAG WHERE [ADVICE]: what GitHub gives for TAG is what is in FOLDER, no more and no less.
same_files() {
    local folder="$1" tag="$2" where="$3" advice="${4:-}" file
    rm -rf "$work/files"
    mkdir "$work/files"
    gh release download "$tag" --repo "$GITHUB_REPO" --dir "$work/files" || fail "the files of $where cannot be read$advice"
    for file in "${published[@]}"; do
        [[ -f "$work/files/$file" ]] || fail "$file is missing in $where$advice"
        cmp "$folder/$file" "$work/files/$file" || fail "$file in $where is not the one that was uploaded$advice"
    done
    expect_files "$work/files" "${published[@]}"
}

case "$command" in
check)
    [[ $# -eq 0 || ( $# -eq 1 && "$1" == --rehearsal ) ]] || usage
    check_version "$@"
    key="$ROOT/windows/Shared/update-key.pem"
    if [[ -e "$key" ]]; then
        check_public_key "$key"
        echo "windows/Shared/update-key.pem is a public key for updates"
    elif [[ $# -eq 1 ]]; then
        echo "windows/Shared/update-key.pem is missing: this installer could not update itself, and a beta would stop here"
    else
        fail "windows/Shared/update-key.pem is missing. Whoever installed this beta could not update it from the app (docs/RELEASING.md, Signing updates for Windows)"
    fi ;;

sign)
    [[ $# -eq 2 || $# -eq 3 ]] || usage
    folder="$1" hashes="$2" public="${3:-$ROOT/windows/Shared/update-key.pem}"
    # Only builtins see it on the way to the other script.
    private="$(cat)"
    [[ -n "$private" ]] || fail "the secret WINDOWS_UPDATE_KEY is not set in the environment 'release' (docs/RELEASING.md, Signing updates for Windows)"
    [[ -f "$public" ]] || fail "$public is missing (docs/RELEASING.md, Signing updates for Windows)"
    check_public_key "$public"
    expect_files "$folder" "${built[@]}"
    actual="$(for file in "${built[@]}"; do echo "$(hash_of "$folder/$file")  $file"; done)"
    [[ "$(tr -d '\r' <"$hashes" | sed '/^$/d' | LC_ALL=C sort -k 2)" == "$(LC_ALL=C sort -k 2 <<<"$actual")" ]] || fail "the files are not the ones that were built"
    # What people compare their download with.
    [[ "$(LC_ALL=C sort -k 2 "$folder/${built[0]}")" == "$(grep -v -F "  ${built[0]}" <<<"$actual" | LC_ALL=C sort -k 2)" ]] || fail "${built[0]} does not have the hashes of the other two files"
    printf '%s\n' "$private" | "$ROOT/scripts/sign-windows-update.sh" "$version" "$folder/$name-x64.exe" "$public" ;;

notes)
    [[ $# -eq 1 || $# -eq 2 ]] || usage
    installer="$1/$name-x64.exe"
    [[ -s "$installer" ]] || fail "there is no $installer"
    hash="$(hash_of "$installer")"
    download="https://github.com/$GITHUB_REPO/releases/download/$tag"
    cat <<END
This is a beta of PassTunnel for Windows. The version for Mac is on the [latest release](https://github.com/$GITHUB_REPO/releases/latest) and does not change with it.

**[Download the installer]($download/$name-x64.exe)** ($name-x64.exe)
END
    if [[ -n "${2:-}" && -s "${2:-}" ]]; then
        printf '\n### What is new\n\n'
        cat "$2"
        echo
    fi
    cat <<END

### What it needs

- Windows 11, or Windows 10 from version 1809, on a PC with an x64 processor (Intel or AMD). It does not run on ARM.
- An administrator of the PC for the installation.
- An OpenVPN profile. FortiGate, Cisco AnyConnect and Palo Alto GlobalProtect do not work on Windows yet.

### What Windows shows

The installer is not signed with a certificate that Windows knows. So Windows may show "Windows protected your PC". Check the file as below, then choose **More info** and **Run anyway**. When Windows asks whether the app may make changes, it says "Unknown publisher".

### Check the download

In PowerShell, in the folder with the download:

\`\`\`powershell
Get-FileHash .\\$name-x64.exe
\`\`\`

The hash must be this one. Capital and small letters are the same here:

\`\`\`text
$hash
\`\`\`

It is also in [$name-SHA256SUMS.txt]($download/$name-SHA256SUMS.txt). With the [GitHub CLI](https://cli.github.com) you can also check that this repository's workflow built the file:

\`\`\`sh
gh attestation verify $name-x64.exe --repo PassTunnel/passtunnel
\`\`\`

### Updating and uninstalling

- PassTunnel looks for a new version once a day and installs it in the background, while its window is closed and nobody on the PC is connected. To do it at once, click **Update** in the settings. To do it only with a click, turn off **Install updates automatically**. The next beta comes the same way, unless you turn off **Get beta versions**.
- To uninstall, open **Installed apps** (Windows 10: **Apps & features**) in the Windows settings. Your profiles stay unless you choose to delete them.

The newest installer for Windows is always at <$PAGE>.

$name-third-party-source.zip has the source code of the programs that come with PassTunnel, such as OpenVPN. You do not need it to use the app. The app itself uses the .update file, and the .intoto.jsonl file is the proof of the build.
END
    ;;

publish)
    [[ $# -eq 2 ]] || usage
    folder="$1" notes="$2"
    expect_files "$folder" "${published[@]}"
    [[ -s "$notes" ]] || fail "there are no release notes"
    git -C "$ROOT" fetch -q origin main || fail "main on GitHub cannot be read"
    git -C "$ROOT" merge-base --is-ancestor HEAD FETCH_HEAD || fail "this commit is not on main"
    check_version
    # Drafts are in the list too, for whoever may write.
    releases="$(gh api --paginate "repos/$GITHUB_REPO/releases?per_page=100" --jq '.[].tag_name')" || fail "the releases on GitHub cannot be read"
    ! grep -qxF "$tag" <<<"$releases" || fail "there is a release $tag, perhaps a draft. It is never changed: take the next number"

    git -C "$ROOT" tag -s "$tag" -m "PassTunnel $version for Windows"
    # Before it is pushed: a tag on GitHub cannot be changed or deleted.
    git -C "$ROOT" -c gpg.ssh.allowedSignersFile="$ROOT/.github/allowed_signers" tag -v "$tag" >/dev/null 2>&1 \
        || { git -C "$ROOT" tag -d "$tag" >/dev/null; fail "the tag is not signed by the key in .github/allowed_signers"; }
    git -C "$ROOT" push -q origin "refs/tags/$tag"

    files=()
    for file in "${published[@]}"; do files+=("$folder/$file"); done
    # Complete before it is published: afterwards nothing can be added.
    gh release create "$tag" --repo "$GITHUB_REPO" --verify-tag --draft --prerelease --latest=false --title "PassTunnel $version for Windows" --notes-file "$notes" "${files[@]}"
    work="$(mktemp -d)"
    trap 'rm -rf "$work"' EXIT
    same_files "$folder" "$tag" "the draft"
    gh release edit "$tag" --repo "$GITHUB_REPO" --draft=false --prerelease --latest=false

    [[ "$(gh api "repos/$GITHUB_REPO/releases/tags/$tag" --jq '"\(.draft) \(.prerelease)"')" == "false true" ]] || fail "$tag is not a published pre-release. Look at it on GitHub now"
    latest="$(gh api "repos/$GITHUB_REPO/releases/latest" --jq .tag_name)" || fail "GitHub does not say which release is the latest. Look at it now"
    [[ "$latest" != "$tag" ]] || fail "$tag became the latest release, which Mac users get. Make the last stable one the latest again now"
    # What people get from now on, and not only what the draft had.
    same_files "$folder" "$tag" "the published release" ". People can download it already: look at it on GitHub now"
    echo "Published: https://github.com/$GITHUB_REPO/releases/tag/$tag (the latest release is still $latest)" ;;

*) usage ;;
esac
