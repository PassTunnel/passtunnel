#!/bin/bash
# Installs Debian or Ubuntu packages for a CI step, and tries again when apt-get fails for a moment. Runs
# as root, as the workflows' containers do (it never calls sudo).
#
#   scripts/apt-install.sh jq socat openvpn
#
# The mirrors fail now and then: on 2026-12-01 `apt-get install` got "404 Not Found" from
# ports.ubuntu.com for a jq that the index had just started to list, one address of the mirror being
# behind another (https://github.com/PassTunnel/passtunnel/issues/326). One try is `apt-get update`, then
# `apt-get install -y --no-install-recommends` of the packages; both retry a single file themselves
# (Acquire::Retries), and the update fails when any index could not be fetched
# (APT::Update::Error-Mode=any) instead of leaving the install to fail with "Unable to locate package".
# A failed try is followed by a pause (APT_RETRY_WAIT seconds, 0 to 600, default 20, times the number of
# the try) and a whole new try, with a new update: a mirror that is behind needs a fresh index, and often
# another address. At most APT_RETRY_ATTEMPTS tries (1 to 20, default 4, so about two minutes of pauses).
# Both are read in base 10.
#
# Every failure is tried again, not only a failed download: apt reports a mirror that is behind,
# unreachable or in the middle of a sync in many ways, and an index that could not be fetched shows as a
# package that cannot be found. A real mistake (a package that does not exist) therefore still fails the
# step, with apt's error, only after the last try.
#
# Packages that are already installed (dpkg's status "installed", held ones included; not one that is
# half-installed or half-configured) are left as they are, neither upgraded nor fetched again: a step
# needs the command, and the version the pinned image has is as good as a newer one that a mirror may
# not serve yet (the second failure of issue 326 was an upgrade of an installed jq). When every package
# is installed, nothing is fetched at all. A package is a name as apt-get takes it (pkg:arch is checked
# as given); an argument that starts with "-" is refused, the options being this script's.
#
# Quiet like `apt-get -qq`: on success one line, plus apt's warnings; after a failed try its whole
# output, then a GitHub Actions warning annotation when another try follows, so the flakiness stays
# visible. The exit status is that of the last try.
set -uo pipefail

usage() {
    echo "usage: apt-install.sh package..." >&2
    exit 2
}
[[ $# -gt 0 ]] || usage
for package in "$@"; do
    [[ -n "$package" && "$package" != -* ]] || usage
done
ATTEMPTS="${APT_RETRY_ATTEMPTS:-4}"
WAIT="${APT_RETRY_WAIT:-20}"
if [[ ! "$ATTEMPTS" =~ ^[0-9]{1,2}$ ]] || ((10#$ATTEMPTS < 1 || 10#$ATTEMPTS > 20)); then
    echo "apt-install.sh: APT_RETRY_ATTEMPTS must be a number of tries from 1 to 20: $ATTEMPTS" >&2
    exit 2
fi
if [[ ! "$WAIT" =~ ^[0-9]{1,4}$ ]] || ((10#$WAIT > 600)); then
    echo "apt-install.sh: APT_RETRY_WAIT must be a number of seconds from 0 to 600: $WAIT" >&2
    exit 2
fi
ATTEMPTS=$((10#$ATTEMPTS))
WAIT=$((10#$WAIT))

# dpkg's own state of each package (one line per installed architecture), read whole, so that no pipe
# can cut it short.
missing=()
for package in "$@"; do
    # shellcheck disable=SC2016 # ${db:Status-Status} is dpkg-query's field, not a shell variable.
    state="$(dpkg-query -W -f='${db:Status-Status}\n' "$package" 2>/dev/null || :)"    # unknown: exit 1
    grep -qx installed <<<"$state" || missing+=("$package")
done
if [[ ${#missing[@]} -eq 0 ]]; then
    echo "apt-install.sh: already installed: $*"
    exit 0
fi

export DEBIAN_FRONTEND=noninteractive
TEMP_DIR="${RUNNER_TEMP:-${TMPDIR:-/tmp}}"
if ! LOG="$(mktemp "$TEMP_DIR/apt-install.XXXXXX")" || [[ -z "$LOG" ]]; then
    echo "apt-install.sh: cannot create a temporary file in $TEMP_DIR" >&2
    exit 2
fi
trap 'rm -f "$LOG"' EXIT

install_once() {
    apt-get update -qq -o Acquire::Retries=3 -o APT::Update::Error-Mode=any \
        && apt-get install -y -qq --no-install-recommends -o Acquire::Retries=3 -- "${missing[@]}"
}

attempt=1
while :; do
    status=0
    install_once >"$LOG" 2>&1 || status=$?
    if [[ $status -eq 0 ]]; then
        grep -E '^(W|E): ' "$LOG" >&2 || :
        echo "apt-install.sh: installed ${missing[*]}"
        exit 0
    fi
    cat "$LOG" >&2
    if [[ $attempt -ge $ATTEMPTS ]]; then
        echo "apt-install.sh: installing ${missing[*]} failed with $status in each of $ATTEMPTS tries" >&2
        exit "$status"
    fi
    pause=$((WAIT * attempt))
    echo "::warning title=apt-get failed::installing ${missing[*]} failed with $status (the error above); trying again in $pause s, try $((attempt + 1)) of $ATTEMPTS (issue 326)"
    sleep "$pause"
    attempt=$((attempt + 1))
done
