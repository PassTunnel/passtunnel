#!/usr/bin/env bash
# Self-test of scripts/sign-windows-update.sh with a key made here. Runs in CI (ci.yml, "Release scripts") and locally. That the app takes what the
# script writes is checked in Tests/windows/setup.
set -euo pipefail

SCRIPT="$(cd "$(dirname "$0")" && pwd)/sign-windows-update.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
cd "$WORK"

FAILED=0
fail() { echo "FAIL: $*" >&2; FAILED=1; }

for name in own other; do
    openssl ecparam -name prime256v1 -genkey -noout -out "$name.pem"
    openssl ec -in "$name.pem" -pubout -out "$name.pub" 2>/dev/null
done

# expect_refused WHAT KEY VERSION FILE PUBLIC: it ends with an error and writes nothing.
expect_refused() {
    local what="$1" key="$2"
    shift 2
    if "$SCRIPT" "$@" <"$key" >/dev/null 2>&1; then fail "$what was signed"; else echo "ok: refuses $what"; fi
    if compgen -G "*.update" >/dev/null; then fail "$what left a file"; rm -f ./*.update; fi
}

# installer FILE VERSION [DESCRIPTION]: what the script looks at in an installer, and nothing else of one.
installer() {
    {
        printf 'MZ'
        for text in ProductName PassTunnel FileDescription "${3:-PassTunnel installer}" ProductVersion "$2"; do printf '%s' "$text" | sed 's/./&@/g'; printf '@@'; done
    } | tr '@' '\0' >"$1"
}

for version in 1.9.0 1.9.0-beta.2; do
    file="PassTunnel-$version-Windows-x64.exe"
    installer "$file" "$version"
    "$SCRIPT" "$version" "$file" own.pub <own.pem >/dev/null || { fail "$version was not signed"; continue; }
    statement="PassTunnel-$version-Windows-x64.update"
    expected="PassTunnel update 1
version $version
platform windows-x64
file $file
size $(wc -c <"$file" | tr -d '[:space:]')
sha256 $(openssl dgst -sha256 -r "$file" | cut -d ' ' -f 1)"
    [[ "$(sed '$d' "$statement")" == "$expected" ]] || fail "$version: the text is $(cat "$statement")"
    sed '$d' "$statement" >text
    sed -n '$s/^signature //p' "$statement" | openssl base64 -d -A >signature
    if openssl dgst -sha256 -verify own.pub -signature signature text >/dev/null 2>&1; then echo "ok: signs $version"; else fail "$version: the signature is wrong"; fi
    rm -f "$statement"
done

expect_refused "with a key that is not the app's" other.pem 1.9.0 PassTunnel-1.9.0-Windows-x64.exe own.pub
expect_refused "without a private key" own.pub 1.9.0 PassTunnel-1.9.0-Windows-x64.exe own.pub
expect_refused "a file of another version" own.pem 1.9.1 PassTunnel-1.9.0-Windows-x64.exe own.pub
expect_refused "a file that is not there" own.pem 1.9.1 PassTunnel-1.9.1-Windows-x64.exe own.pub
installer PassTunnel-1.9-Windows-x64.exe 1.9
expect_refused "what is no version" own.pem 1.9 PassTunnel-1.9-Windows-x64.exe own.pub

# The right name, and another file.
file=PassTunnel-2.0.0-Windows-x64.exe
printf 'an installer' >"$file"
expect_refused "what is no program" own.pem 2.0.0 "$file" own.pub
for version in 1.9.0 2.0.0-beta.1 2.0.01 12.0.0; do
    installer "$file" "$version"
    expect_refused "the installer of $version under the name of 2.0.0" own.pem 2.0.0 "$file" own.pub
done
installer "$file" 2.0.0 "PassTunnel"
expect_refused "the app under the name of its installer" own.pem 2.0.0 "$file" own.pub
installer "$file" 2.0.0
dd if=/dev/zero of="$file" bs=1 count=1 seek=$((512 * 1024 * 1024)) conv=notrunc 2>/dev/null
expect_refused "more than the app takes" own.pem 2.0.0 "$file" own.pub

if [[ $FAILED -eq 0 ]]; then echo "all ok"; fi
exit $FAILED
