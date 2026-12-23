#!/usr/bin/env bash
# Signs the installer for Windows for the app's own updates (docs/WINDOWS_INSTALLER.md, "Updates"):
#
#   scripts/sign-windows-update.sh VERSION INSTALLER PUBLIC_KEY < PRIVATE_KEY
#
# writes PassTunnel-VERSION-Windows-x64.update beside the installer. The private key is PEM and comes from standard input. It is in a folder of
# this user alone while openssl needs it, and never in the words of a program. PUBLIC_KEY is the one that the installed copies have: a key that does not
# belong to it signs nothing. Which key is inside INSTALLER this cannot see. INSTALLER must say of itself that it is PassTunnel's installer of VERSION, and
# be no larger than the app takes: a file with the right name can still be another one. Where it comes from, the caller has to know. Runs on Linux, on a Mac and in Git's bash on Windows, and needs openssl and perl. To make a
# pair for a test:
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
# UpdateStatement.MaxInstaller
((size <= 512 * 1024 * 1024)) || fail "the installer has $size bytes, which no app takes"
# Whether it is a 64-bit program whose version resource has what packaging/windows/PassTunnel.nsi writes there. This finds a wrong file, not a forged one:
# anybody can write these words into a program.
perl -e '
    my ($path, @texts) = @ARGV;
    open(my $file, "<:raw", $path) or exit 1;
    my $all = do { local $/; <$file> };
    sub number { my ($at, $kind) = @_; my $size = $kind eq "v" ? 2 : 4; exit 1 if $at + $size > length $all; return unpack($kind, substr($all, $at, $size)); }
    exit 1 unless substr($all, 0, 2) eq "MZ";
    my $head = number(0x3c, "V");
    exit 1 unless number($head, "V") == 0x4550 && number($head + 4, "v") == 0x8664 && number($head + 24, "v") == 0x20b;
    my $sections = $head + 24 + number($head + 20, "v");
    # Where something is in the file that has this address in memory.
    sub place {
        my $address = shift;
        for my $section (map { $sections + 40 * $_ } 0 .. number($head + 6, "v") - 1) {
            my $inside = $address - number($section + 12, "V");
            return number($section + 20, "V") + $inside if $inside >= 0 && $inside < number($section + 16, "V");
        }
        exit 1;
    }
    my $root = my $at = place(number($head + 24 + 112 + 16, "V"));
    # Three levels: the kind, 16 for a version, then the first name and the first language.
    for my $kind (16, undef, undef) {
        my $count = number($at + 12, "v") + number($at + 14, "v");
        my ($entry) = grep { !defined $kind || number($_, "V") == $kind } map { $at + 16 + 8 * $_ } 0 .. $count - 1;
        exit 1 unless defined $entry;
        $at = $root + (number($entry + 4, "V") & 0x7fffffff);
    }
    my $about = substr($all, place(number($at, "V")), number($at + 4, "V"));
    # Each is a text (1), its name, perhaps two bytes to fill up, and its value, in UTF-16.
    while (my ($name, $value) = splice(@texts, 0, 2)) {
        my ($first, $second) = map { join("", map { "$_\0" } split(//, $_)) } $name, $value;
        exit 1 unless $about =~ /\x01\0\Q$first\E\0\0(?:\0\0)?\Q$second\E\0\0/;
    }' "$installer" ProductName PassTunnel FileDescription "PassTunnel installer" ProductVersion "$version" || fail "$installer is not PassTunnel's installer of $version"
printf 'PassTunnel update 1\nversion %s\nplatform windows-x64\nfile %s\nsize %s\nsha256 %s\n' "$version" "$name.exe" "$size" "$hash" >"$work/text"
openssl dgst -sha256 -sign "$work/key" -out "$work/signature" "$work/text" 2>/dev/null || fail "openssl cannot sign with this key"
rm -f "$work/key"
# What the app will do. It also finds a private key of another pair.
openssl dgst -sha256 -verify "$public" -signature "$work/signature" "$work/text" >/dev/null 2>&1 || fail "the private key does not belong to $public"
{ cat "$work/text"; printf 'signature %s\n' "$(openssl base64 -A -in "$work/signature")"; } >"$work/statement"
mv "$work/statement" "$statement"
echo "$statement"
