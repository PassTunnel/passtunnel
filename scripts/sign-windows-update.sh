#!/usr/bin/env bash
# Signs the installer for Windows for the app's own updates (docs/WINDOWS_INSTALLER.md, "Updates"):
#
#   scripts/sign-windows-update.sh VERSION INSTALLER PUBLIC_KEY < PRIVATE_KEY
#
# writes PassTunnel-VERSION-Windows-x64.update beside the installer. The private key is PEM and comes from standard input. It is in a folder of
# this user alone while openssl needs it, and never in the words of a program. PUBLIC_KEY is the file that the app was built with: a key that does not
# belong to it signs nothing. Runs on Linux, on a Mac and in Git's bash on Windows, and needs openssl. To make a pair for a test:
#
#   openssl ecparam -name prime256v1 -genkey -noout -out private.pem && openssl ec -in private.pem -pubout -out public.pem
set -euo pipefail

fail() { echo "sign-windows-update: $1" >&2; exit 1; }

[[ $# -eq 3 ]] || fail "usage: $0 VERSION INSTALLER PUBLIC_KEY < PRIVATE_KEY"
version="$1" installer="$2" public="$3"
[[ "$version" =~ ^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(-beta\.[1-9][0-9]{0,3})?$ ]] || fail "not a version: $version"
name="PassTunnel-$version-Windows-x64"
[[ "$(basename "$installer")" == "$name.exe" ]] || fail "the installer of $version is called $name.exe"
[[ -f "$installer" ]] || fail "there is no $installer"
[[ -f "$public" ]] || fail "there is no $public"
statement="$(dirname "$installer")/$name.update"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
(umask 077 && cat >"$work/key")
grep -q "PRIVATE KEY" "$work/key" || fail "no private key on standard input"

hash="$(openssl dgst -sha256 -r "$installer" | cut -d ' ' -f 1)"
size="$(wc -c <"$installer" | tr -d '[:space:]')"
[[ "$hash" =~ ^[0-9a-f]{64}$ && "$size" =~ ^[1-9][0-9]*$ ]] || fail "the installer cannot be read"
printf 'PassTunnel update 1\nversion %s\nplatform windows-x64\nfile %s\nsize %s\nsha256 %s\n' "$version" "$name.exe" "$size" "$hash" >"$work/text"
openssl dgst -sha256 -sign "$work/key" -out "$work/signature" "$work/text" 2>/dev/null || fail "openssl cannot sign with this key"
rm -f "$work/key"
# What the app will do. It also finds a private key of another pair.
openssl dgst -sha256 -verify "$public" -signature "$work/signature" "$work/text" >/dev/null 2>&1 || fail "the private key does not belong to $public"
{ cat "$work/text"; printf 'signature %s\n' "$(openssl base64 -A -in "$work/signature")"; } >"$work/statement"
mv "$work/statement" "$statement"
echo "$statement"
