#!/usr/bin/env bash
# Self-test of scripts/windows-beta.sh. Runs in CI (ci.yml, "Release scripts") and locally. Everything is made here and thrown away: the keys, the
# files, a repository with a copy of the scripts, another one that stands for GitHub's, and a `gh` that keeps releases in a folder. Nothing of the
# real repository is asked or changed, and the real `gh` is never called.
set -euo pipefail

SCRIPTS="$(cd "$(dirname "$0")" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
cd "$WORK"
unset GH_TOKEN GITHUB_TOKEN GITHUB_ACTIONS

FAILED=0
fail() { echo "FAIL: $*" >&2; FAILED=1; }

# ---------------------------------------------------------------- a repository, and one that stands for GitHub's

export GIT_CONFIG_GLOBAL="$WORK/gitconfig" GIT_CONFIG_NOSYSTEM=1
ssh-keygen -q -t ed25519 -N '' -f tag-key
ssh-keygen -q -t ed25519 -N '' -f other-key
cat >gitconfig <<END
[user]
    name = alice
    email = alice@example.com
    signingkey = $WORK/tag-key
[gpg]
    format = ssh
[init]
    defaultBranch = main
END
git init -q --bare github.git
git init -q repo
mkdir -p repo/scripts repo/windows/Shared repo/.github
cp "$SCRIPTS/windows-beta.sh" "$SCRIPTS/sign-windows-update.sh" "$SCRIPTS/release.env" repo/scripts/
echo "alice@example.com $(cut -d ' ' -f 1,2 tag-key.pub)" >repo/.github/allowed_signers
for name in own other; do
    openssl ecparam -name prime256v1 -genkey -noout -out "$name.pem"
    openssl ec -in "$name.pem" -pubout -out "$name.pub" 2>/dev/null
done
openssl ecparam -name secp384r1 -genkey -noout -out long.pem
openssl ec -in long.pem -pubout -out long.pub 2>/dev/null
KEY=repo/windows/Shared/update-key.pem
cp own.pub "$KEY"
git -C repo add .
git -C repo commit -q -m "feat: something"
git -C repo remote add origin "$WORK/github.git"
for tag in v1.8.11 v1.9.0 v1.9.0-rc.1 v1.9.1-beta.2; do git -C repo tag "$tag"; done
git -C repo push -q origin main --tags
# What a clone does not know yet.
git -C repo tag -d v1.9.1-beta.2 >/dev/null

# ---------------------------------------------------------------- a gh that keeps releases/TAG/{draft,prerelease,notes,files/}

mkdir -p bin releases/v1.9.0/files
echo false | tee releases/v1.9.0/draft >releases/v1.9.0/prerelease
echo v1.9.0 >latest
cat >bin/gh <<'END'
#!/usr/bin/env bash
# What is not expected fails. GH_FAULT is one thing that goes wrong.
set -euo pipefail
cd "$FAKE_GITHUB"
echo "$*" >>calls
[[ "${GH_FAULT:-}" != offline ]] || exit 1
no() { echo "the test's gh does not know: $*" >&2; exit 9; }
flag() { local want="$1" one; shift; for one in "$@"; do [[ "$one" != "$want" ]] || return 0; done; return 1; }
case "$1 ${2:-}" in
"api --paginate")
    [[ "$3" == "repos/passtunnel/passtunnel/releases?per_page=100" && "$4 $5" == "--jq .[].tag_name" ]] || no "$@"
    ls releases ;;
"api repos/passtunnel/passtunnel/releases/latest") [[ "${GH_FAULT:-}" != quiet ]] || exit 1; cat latest ;;
"api repos/passtunnel/passtunnel/releases/tags/"*)
    release="releases/${2##*/}"
    echo "$(cat "$release/draft") $(cat "$release/prerelease")" ;;
"release create")
    tag="$3"
    flag --verify-tag "$@" && git --git-dir=github.git rev-parse -q --verify "refs/tags/$tag" >/dev/null || no "$@"
    mkdir -p "releases/$tag/files"
    if flag --draft "$@"; then echo true; else echo false; fi >"releases/$tag/draft"
    if flag --prerelease "$@"; then echo true; else echo false; fi >"releases/$tag/prerelease"
    shift 3
    while (($#)); do
        case "$1" in
            --repo) [[ "$2" == passtunnel/passtunnel ]] || no "$@"; shift ;;
            --title) shift ;;
            --notes-file) cp "$2" "releases/$tag/notes"; shift ;;
            --*) ;;
            *) cp "$1" "releases/$tag/files/" ;;
        esac
        shift
    done
    case "${GH_FAULT:-}" in
        lost) rm "releases/$tag/files/"*.update ;;
        changed) echo >>"$(ls "releases/$tag/files/"*.exe)" ;;
    esac ;;
"release download") [[ "$6" == --dir ]] || no "$@"; cp "releases/$3/files/"* "$7/" ;;
"release edit")
    tag="$3"
    flag --draft=false "$@" || no "$@"
    echo false >"releases/$tag/draft"
    if ! flag --prerelease "$@" || [[ "${GH_FAULT:-}" == stable ]]; then echo false >"releases/$tag/prerelease"; fi
    case "${GH_FAULT:-}" in
        lost-later) rm "releases/$tag/files/"*.update ;;
        changed-later) echo >>"$(ls "releases/$tag/files/"*.exe)" ;;
        more-later) echo >"releases/$tag/files/other.exe" ;;
    esac
    if ! flag --latest=false "$@" || [[ "${GH_FAULT:-}" == latest ]]; then echo "$tag" >latest; fi ;;
*) no "$@" ;;
esac
END
chmod +x bin/gh
export FAKE_GITHUB="$WORK" PATH="$WORK/bin:$PATH"

# ---------------------------------------------------------------- tools of this test

beta() { repo/scripts/windows-beta.sh "$@"; }
state() { git --git-dir=github.git for-each-ref; (cd "$WORK" && find releases latest -type f -exec cksum {} + | LC_ALL=C sort); }

# refuses WHAT WHY COMMAND...: it ends with an error that has the words WHY, and nothing on "GitHub" is changed.
refuses() {
    local what="$1" why="$2" before said
    shift 2
    before="$(state)"
    if said="$("$@" 2>&1)"; then fail "$what was not refused"
    elif [[ "$said" != *"$why"* ]]; then fail "$what was refused, but with: $said"
    else echo "ok: refuses $what"; fi
    [[ "$(state)" == "$before" ]] || fail "$what changed something on GitHub"
}
accepts() {
    local what="$1" said
    shift
    if said="$("$@" 2>&1)"; then echo "ok: $what"; else fail "$what: $said"; fi
}

# installer FILE VERSION: the smallest program that sign-windows-update.sh takes for an installer (test-sign-windows-update.sh).
eval "$(sed -n '/^installer() {$/,/^}$/p' "$SCRIPTS/test-sign-windows-update.sh")"

VERSION=1.9.1-beta.3
NAME="PassTunnel-$VERSION-Windows"
# What build-windows-installer.ps1 makes, and what its job says about it.
build() {
    rm -rf files
    mkdir files
    installer "files/$NAME-x64.exe" "$VERSION"
    echo "source" >"files/$NAME-third-party-source.zip"
    (cd files && openssl dgst -sha256 -r "$NAME-x64.exe" "$NAME-third-party-source.zip" | sed 's/ \*/  /') >"files/$NAME-SHA256SUMS.txt"
    (cd files && openssl dgst -sha256 -r PassTunnel-* | sed 's/ \*/  /') >hashes
}
sign() { local key="$1"; shift; beta sign "$VERSION" files hashes "$@" <"$key"; }

# ---------------------------------------------------------------- check

accepts "a version above all others" beta check "$VERSION"
for wrong in 1.9.1 v1.9.1-beta.3 1.9.1-beta.0 1.9.1-beta.03 1.9-beta.3 1.9.1-rc.3 1.9.1-beta.3.1 1.09.1-beta.3 '1.9.1-beta.3;id' $'1.9.1-beta.3\n' ''; do
    refuses "the version '$wrong'" "X.Y.Z-beta.N" beta check "$wrong"
done
refuses "a tag that is only on GitHub" "exists" beta check 1.9.1-beta.2
refuses "a beta before one that is there" "not higher than v1.9.1-beta.2" beta check 1.9.1-beta.1
refuses "a beta of a version that is out" "not higher" beta check 1.9.0-beta.7
accepts "numbers are compared as numbers" beta check 1.9.1-beta.10
for wrong in 1.9.2-beta.1 1.10.0-beta.1 2.0.0-beta.1; do
    refuses "$wrong, which is not one patch above the last stable version" "above the last stable version, v1.9.0: the next beta is 1.9.1-beta.3" beta check "$wrong"
done
accepts "a rehearsal with any higher version" beta check 99.0.0-beta.1 --rehearsal
refuses "a rehearsal with a version that is not higher" "not higher" beta check 1.9.0-beta.7 --rehearsal
git --git-dir=github.git tag v1.9.1 main
refuses "a beta after its stable version" "not higher than v1.9.1, so nobody would be offered it: the next beta is 1.9.2-beta.1" beta check "$VERSION"
accepts "the first beta after a stable version" beta check 1.9.2-beta.1
git --git-dir=github.git tag v1.9.10 main
accepts "one patch above 1.9.10" beta check 1.9.11-beta.1
git --git-dir=github.git tag -d v1.9.1 v1.9.10 >/dev/null
git -C repo remote set-url origin "$WORK/nowhere.git"
refuses "a GitHub that does not answer" "cannot be read" beta check "$VERSION"
git init -q --bare empty.git
git -C repo remote set-url origin "$WORK/empty.git"
refuses "a GitHub without tags" "no tags" beta check "$VERSION"
git -C repo remote set-url origin "$WORK/github.git"

rm "$KEY"
refuses "a build without the key for updates" "update-key.pem is missing" beta check "$VERSION"
accepts "a rehearsal without the key" beta check "$VERSION" --rehearsal
cp own.pem "$KEY"
refuses "a private key in the repository" "private key in it" beta check "$VERSION"
refuses "the same in a rehearsal" "private key in it" beta check "$VERSION" --rehearsal
cp long.pub "$KEY"
refuses "a key of another kind" "not a public key" beta check "$VERSION"
cat own.pub other.pub >"$KEY"
refuses "two keys" "not a public key" beta check "$VERSION"
echo nothing >"$KEY"
refuses "what is no key" "not a public key" beta check "$VERSION"
cp own.pub "$KEY"

# ---------------------------------------------------------------- sign

build
refuses "a missing secret" "WINDOWS_UPDATE_KEY is not set" sign /dev/null
refuses "a key that is not the app's" "does not belong" sign other.pem
[[ ! -e "files/$NAME-x64.update" ]] || fail "a refused key left a file"
rm "$KEY"
refuses "to sign without the public key" "is missing" sign own.pem
cp own.pub "$KEY"
echo more >>"files/$NAME-x64.exe"
refuses "an installer that was changed after the build" "not the ones that were built" sign own.pem
build
echo more >>"files/$NAME-third-party-source.zip"
refuses "a source archive that was changed" "not the ones that were built" sign own.pem
build
sed 's/^./0/' "files/$NAME-SHA256SUMS.txt" >sums && mv sums "files/$NAME-SHA256SUMS.txt"
refuses "changed sums" "not the ones that were built" sign own.pem
(cd files && openssl dgst -sha256 -r PassTunnel-* | sed 's/ \*/  /') >hashes
refuses "sums of other files, from the build itself" "does not have the hashes" sign own.pem
for file in x64.exe third-party-source.zip SHA256SUMS.txt; do
    build
    rm "files/$NAME-$file"
    refuses "to go on without $file" "missing or empty" sign own.pem
done
build
: >"files/$NAME-third-party-source.zip"
refuses "an empty file" "missing or empty" sign own.pem
build
echo key >files/private.pem
refuses "a file that nobody expected" "more than the files" sign own.pem
build
grep -v exe hashes >fewer && mv fewer hashes
refuses "hashes without the installer" "not the ones that were built" sign own.pem
build
installer "files/$NAME-x64.exe" 1.9.0
(cd files && openssl dgst -sha256 -r "$NAME-x64.exe" "$NAME-third-party-source.zip" | sed 's/ \*/  /') >"files/$NAME-SHA256SUMS.txt"
(cd files && openssl dgst -sha256 -r PassTunnel-* | sed 's/ \*/  /') >hashes
refuses "an installer of another version" "is not PassTunnel's installer" sign own.pem
build
accepts "a rehearsal with a key of its own" sign other.pem other.pub
build
# As a Windows runner may write it.
sed $'s/$/\r/' hashes >windows && mv windows hashes
said="$(sign own.pem 2>&1)" || fail "the right files were not signed: $said"
[[ "$said" != *PRIVATE* && "$said" != *"$(sed -n 2p own.pem)"* ]] || fail "the private key was printed"
[[ -s "files/$NAME-x64.update" ]] || fail "there is no .update file"
sed '$d' "files/$NAME-x64.update" >text
sed -n '$s/^signature //p' "files/$NAME-x64.update" | openssl base64 -d -A >signature
if openssl dgst -sha256 -verify own.pub -signature signature text >/dev/null 2>&1; then echo "ok: signs"; else fail "the signature is wrong"; fi

# ---------------------------------------------------------------- notes

# shellcheck disable=SC2016 # Nothing in it may be run.
news='- Something $(id) `id` 100%'
echo "$news" >changes
said="$(beta notes "$VERSION" files changes)" || fail "there are no notes"
echo "$said" >notes
hash="$(openssl dgst -sha256 -r "files/$NAME-x64.exe" | cut -d ' ' -f 1)"
for words in "$hash" "Windows 10 from version 1809" "x64" "OpenVPN" "do not work on Windows yet" "Windows protected your PC" "More info" "Run anyway" "Unknown publisher" \
    "Get-FileHash .\\$NAME-x64.exe" "Installed apps" "Get beta versions" "https://github.com/passtunnel/passtunnel/releases/download/v$VERSION/$NAME-x64.exe" \
    "https://passtunnel.github.io/windows/" "$news"; do
    grep -qF -e "$words" notes || fail "the notes do not say: $words"
done
beta notes "$VERSION" files | grep -q "What is new" && fail "the notes promise news without any"
refuses "notes without an installer" "there is no" beta notes "$VERSION" repo
echo "ok: notes"

# ---------------------------------------------------------------- publish

refuses "to publish without the proof of the build" "intoto.jsonl is missing" beta publish "$VERSION" files notes
echo '{}' >"files/$NAME.intoto.jsonl"
mv "files/$NAME-x64.update" .
refuses "to publish without the .update file" "x64.update is missing" beta publish "$VERSION" files notes
mv "$NAME-x64.update" files/
cp own.pem files/
refuses "to publish a file that nobody expected" "more than the files" beta publish "$VERSION" files notes
rm files/own.pem
: >nothing
refuses "to publish without notes" "no release notes" beta publish "$VERSION" files nothing
git -C repo commit -q --allow-empty -m "fix: not merged"
refuses "a commit that is not on main" "not on main" beta publish "$VERSION" files notes
git -C repo reset -q --hard HEAD^
git -C repo remote set-url origin "$WORK/nowhere.git"
refuses "to publish when main cannot be read" "main on GitHub cannot be read" beta publish "$VERSION" files notes
git -C repo remote set-url origin "$WORK/github.git"
GH_FAULT=offline refuses "to publish when the releases cannot be read" "cannot be read" beta publish "$VERSION" files notes
mkdir -p "releases/v$VERSION/files"
echo true | tee "releases/v$VERSION/draft" >"releases/v$VERSION/prerelease"
refuses "to touch a draft that is there" "there is a release v$VERSION" beta publish "$VERSION" files notes
rm -r "releases/v$VERSION"
git --git-dir=github.git tag "v$VERSION" main
refuses "to touch a tag that came after the build began" "exists" beta publish "$VERSION" files notes
git --git-dir=github.git tag -d "v$VERSION" >/dev/null
git -C repo config user.signingkey "$WORK/other-key"
refuses "a tag with another signature" "not signed by the key" beta publish "$VERSION" files notes
git -C repo config --unset user.signingkey
[[ -z "$(git -C repo tag --list "v$VERSION")" ]] || fail "the refused tag is left"

# From here on there is a tag, so each attempt needs a new "GitHub".
save() { rm -rf saved && mkdir saved && cp -R github.git releases latest saved/; }
restore() { rm -rf github.git releases latest && cp -R saved/. .; git -C repo tag -d "v$VERSION" >/dev/null; }
# stops WHAT WHY DRAFT: with this fault it fails, and the release is still a draft (true) or not (false).
stops() {
    local what="$1" why="$2" draft="$3" said
    if said="$(beta publish "$VERSION" files notes 2>&1)"; then fail "$what was not noticed"
    elif [[ "$said" != *"$why"* ]]; then fail "$what: it says $said"
    elif [[ "$(cat "releases/v$VERSION/draft")" != "$draft" ]]; then fail "$what: the release is in the wrong state"
    else echo "ok: notices $what"; fi
    restore
}
save
GH_FAULT=lost stops "a file that did not arrive" "x64.update is missing in the draft" true
GH_FAULT=changed stops "a file that arrived changed" "x64.exe in the draft is not the one that was uploaded" true
GH_FAULT=stable stops "a release that is no pre-release" "not a published pre-release" false
GH_FAULT=quiet stops "that nobody knows the latest release" "does not say" false
GH_FAULT=latest stops "a beta that became the latest" "became the latest" false
GH_FAULT=lost-later stops "a published release without a file" "x64.update is missing in the published release. People can download it already" false
GH_FAULT=changed-later stops "a published file that is another one" "x64.exe in the published release is not the one" false
GH_FAULT=more-later stops "a published file that nobody expected" "more than the files" false

: >calls
others="$(git --git-dir=github.git for-each-ref; cksum releases/v1.9.0/* latest 2>/dev/null || true)"
accepts "publishes" beta publish "$VERSION" files notes
[[ "$(cat "releases/v$VERSION/draft" "releases/v$VERSION/prerelease" latest | tr '\n' ' ')" == "false true v1.9.0 " ]] || fail "it is not a pre-release beside the latest one"
diff -r files "releases/v$VERSION/files" || fail "the release has other files"
cmp notes "releases/v$VERSION/notes" || fail "the release has other notes"
[[ "$(grep -n '^release' calls | cut -d ' ' -f 2 | tr '\n' ' ')" == "create download edit download " ]] || fail "it called gh in another order: $(cat calls)"
grep -q '^release create .*--draft .*--latest=false' calls || fail "it was not a draft first"
[[ "$(git --git-dir=github.git for-each-ref | grep -vF "refs/tags/v$VERSION"; cksum releases/v1.9.0/* latest 2>/dev/null || true)" == "$others" ]] || fail "it changed something else"
git --git-dir=github.git -c gpg.ssh.allowedSignersFile="$WORK/repo/.github/allowed_signers" tag -v "v$VERSION" >/dev/null 2>&1 || fail "the tag on GitHub is not signed"
[[ "$(git --git-dir=github.git rev-parse "v$VERSION^{commit}")" == "$(git -C repo rev-parse HEAD)" ]] || fail "the tag is on another commit"
refuses "to publish the same again" "exists" beta publish "$VERSION" files notes
# A stable release does not see the beta (next-version.sh).
git -C repo -c tag.gpgSign=false tag -f v1.9.0 HEAD >/dev/null 2>&1
git -C repo commit -q --allow-empty -m "fix: a fix"
[[ "$(cd repo && "$SCRIPTS/next-version.sh" 2>/dev/null)" == 1.9.1 ]] || fail "the beta changed the next stable version"

if [[ $FAILED -eq 0 ]]; then echo "all ok"; fi
exit $FAILED
