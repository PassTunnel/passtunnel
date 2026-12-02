#!/bin/bash
# Self-test of apt-install.sh with a fake apt-get and dpkg-query first on PATH (nothing is installed, no
# root needed): a package that a mirror answers with 404 Not Found and an index that could not be
# fetched are tried again, with a new update, and pass with the next try; a failure in every try (a
# mirror that stays behind, a package that does not exist) still fails, with apt's status and its error
# in the output of each try; packages already installed (held ones too, not half-installed ones) are
# neither upgraded nor fetched, and nothing is run when all are installed; the options, "--" before the
# packages and DEBIAN_FRONTEND reach apt-get; the pause is read in base 10; an argument that starts with
# "-" is refused; it also works under bash -e -o pipefail.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
INSTALL="$ROOT/scripts/apt-install.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
export RUNNER_TEMP="$WORK"
export APT_RETRY_WAIT=0    # no pause between the tries here
export WORK
mkdir "$WORK/bin"
PATH="$WORK/bin:$PATH"

failures=0
pass() { echo "ok: $1"; }
failed() { echo "FAIL: $1" >&2; failures=$((failures + 1)); }

# The fake apt-get: each `update` starts try N (counted in $WORK/tries) and does what the Nth word of
# MODES says, and the `install` after it the same. Every call is written to $WORK/calls with the
# DEBIAN_FRONTEND it saw. ok: both pass; 404: the install gets 404 Not Found for a package (issue 326);
# indexfail: the update cannot fetch an index; nopkg: the install cannot find the package.
cat > "$WORK/bin/apt-get" <<'FAKE'
#!/bin/bash
echo "${DEBIAN_FRONTEND:-unset} $*" >> "$WORK/calls"
read -r -a modes <<< "$MODES"
case " $* " in
    *" update "*)
        tries=$(( $(cat "$WORK/tries" 2>/dev/null || echo 0) + 1 ))
        echo "$tries" > "$WORK/tries"
        if [[ "${modes[$((tries - 1))]:-ok}" == indexfail ]]; then
            echo "E: Failed to fetch http://ports.ubuntu.com/ubuntu-ports/dists/noble-updates/InRelease  Connection failed [IP: 192.0.2.10 80]" >&2
            echo "E: Some index files failed to download. They have been ignored, or old ones used instead." >&2
            exit 100
        fi
        exit 0 ;;
    *" install "*)
        tries="$(cat "$WORK/tries")"
        case "${modes[$((tries - 1))]:-ok}" in
            404)
                echo "E: Failed to fetch http://ports.ubuntu.com/ubuntu-ports/pool/main/j/jq/jq_1.7.1-3ubuntu0.24.04.3_arm64.deb  404  Not Found [IP: 192.0.2.10 80]" >&2
                echo "E: Unable to fetch some archives, maybe run apt-get update or try with --fix-missing?" >&2
                exit 100 ;;
            nopkg) echo "E: Unable to locate package nosuchpackage" >&2; exit 100 ;;
        esac
        echo "Setting up jq (1.7.1-3ubuntu0.24.04.3) ..."
        exit 0 ;;
esac
echo "fake apt-get: unexpected arguments: $*" >&2
exit 99
FAKE
# The fake dpkg-query: the packages in INSTALLED are known, as NAME (installed) or NAME=WANT/STATUS (for
# example jq=hold/installed, socat=install/half-installed); every other one is unknown. It prints the
# field the format asks for: ${db:Status-Status} (STATUS) or ${Status} ("WANT ok STATUS").
cat > "$WORK/bin/dpkg-query" <<'FAKE'
#!/bin/bash
package="${!#}"
format="$*"
for entry in ${INSTALLED:-}; do
    [[ "${entry%%=*}" == "$package" ]] || continue
    want=install
    state=installed
    if [[ "$entry" == *=* ]]; then
        want="${entry#*=}"
        state="${want#*/}"
        want="${want%%/*}"
    fi
    case "$format" in
        *'${db:Status-Status}'*) echo "$state" ;;
        *'${Status}'*) echo "$want ok $state" ;;
        *) echo "fake dpkg-query: unexpected format: $format" >&2; exit 99 ;;
    esac
    exit 0
done
echo "dpkg-query: no packages found matching $package" >&2
exit 1
FAKE
chmod +x "$WORK/bin/apt-get" "$WORK/bin/dpkg-query"

# attempt "MODES" INSTALLED package...: runs apt-install.sh with standard and error output in $WORK/out;
# sets status, tries (the number of updates), installs (the number of install calls) and warnings.
attempt() {
    export MODES="$1" INSTALLED="$2"
    shift 2
    rm -f "$WORK/tries" "$WORK/calls"
    touch "$WORK/calls"
    status=0
    "$INSTALL" "$@" > "$WORK/out" 2>&1 || status=$?
    tries="$(cat "$WORK/tries" 2>/dev/null || echo 0)"
    installs="$(grep -c ' install ' "$WORK/calls" || true)"
    warnings="$(grep -c '^::warning title=apt-get failed::' "$WORK/out" || true)"
}

# check NAME "MODES" EXPECTED_STATUS EXPECTED_TRIES EXPECTED_INSTALLS EXPECTED_WARNINGS
check() {
    local name="$1"
    attempt "$2" "" jq socat
    if [[ $status -eq $3 && $tries -eq $4 && $installs -eq $5 && $warnings -eq $6 ]]; then
        pass "$name"
    else
        failed "$name: status $status (want $3), tries $tries (want $4), installs $installs (want $5), warnings $warnings (want $6)"
        sed 's/^/    /' "$WORK/out" >&2
    fi
}

check "success is one try, without a warning" "ok" 0 1 1 0
check "404 Not Found from a mirror is tried again, with a new update, and passes" "404 ok" 0 2 2 1
check "an index that could not be fetched is tried again, without an install before" "indexfail ok" 0 2 1 1
check "three failed tries and a fourth that passes" "404 indexfail 404 ok" 0 4 3 3
check "four failed tries fail with apt's status, after three warnings" "404 404 404 404 ok" 100 4 4 3
check "a package that does not exist still fails after the last try" "nopkg nopkg nopkg nopkg" 100 4 4 3

# The error of each failed try is in the output, and the last line says that every try failed.
attempt "404 404 404 404" "" jq
if [[ "$(grep -c '404  Not Found' "$WORK/out")" == 4 ]] \
    && tail -n 1 "$WORK/out" | grep -qx 'apt-install.sh: installing jq failed with 100 in each of 4 tries'; then
    pass "the error of every try is shown"
else
    failed "the errors of the tries are not all shown"
    sed 's/^/    /' "$WORK/out" >&2
fi

# APT_RETRY_ATTEMPTS bounds the tries.
APT_RETRY_ATTEMPTS=2 attempt "404 404 ok" "" jq
if [[ $status -eq 100 && $tries -eq 2 && $warnings -eq 1 ]]; then
    pass "APT_RETRY_ATTEMPTS=2 stops after two tries"
else
    failed "APT_RETRY_ATTEMPTS=2: status $status, tries $tries, warnings $warnings"
fi

# Installed packages: none fetched or upgraded, and no apt-get at all when all are installed.
attempt "ok" "jq" jq socat
install_line="$(grep ' install ' "$WORK/calls" || true)"
if [[ $status -eq 0 && "$install_line" == *" socat" && "$install_line" != *" jq"* ]]; then
    pass "an installed package is left out of the install"
else
    failed "with jq installed: status $status, install call: $install_line"
fi
attempt "404" "jq socat" jq socat
if [[ $status -eq 0 && ! -s "$WORK/calls" ]] && grep -qx 'apt-install.sh: already installed: jq socat' "$WORK/out"; then
    pass "nothing is run when every package is installed"
else
    failed "with every package installed: status $status, calls: $(tr '\n' '|' < "$WORK/calls")"
fi

# A held package is installed; a half-installed or half-configured one is not.
attempt "ok" "jq=hold/installed socat=install/half-installed openvpn=install/half-configured" jq socat openvpn
install_line="$(grep ' install ' "$WORK/calls" || true)"
if [[ $status -eq 0 && "$install_line" == *" -- socat openvpn" ]]; then
    pass "a held package counts as installed, a half-installed or half-configured one does not"
else
    failed "held/half-installed/half-configured: status $status, install call: $install_line"
fi

# What apt-get is given: no prompts, no recommends, its own retries, and a failed index as an error.
attempt "ok" "" jq
update_line="$(grep ' update ' "$WORK/calls" || true)"
install_line="$(grep ' install ' "$WORK/calls" || true)"
if [[ "$update_line" == "noninteractive update "* && "$update_line" == *"-o Acquire::Retries=3"* \
    && "$update_line" == *"-o APT::Update::Error-Mode=any"* && "$install_line" == "noninteractive install -y "* \
    && "$install_line" == *" --no-install-recommends "* && "$install_line" == *"-o Acquire::Retries=3 -- jq" ]]; then
    pass "apt-get gets DEBIAN_FRONTEND and the options"
else
    failed "apt-get was called as: $update_line / $install_line"
fi
if grep -qx 'apt-install.sh: installed jq' "$WORK/out" && ! grep -q 'Setting up' "$WORK/out"; then
    pass "success is quiet"
else
    failed "the output of a success: $(tr '\n' '|' < "$WORK/out")"
fi

# Under bash -e -o pipefail, a success without any warning of apt's still exits with 0.
export MODES="ok" INSTALLED=""
rm -f "$WORK/tries"
status=0
/bin/bash -e -o pipefail "$INSTALL" jq > "$WORK/out" 2>&1 || status=$?
if [[ $status -eq 0 ]] && grep -qx 'apt-install.sh: installed jq' "$WORK/out"; then
    pass "a success exits with 0 under bash -e -o pipefail"
else
    failed "under bash -e -o pipefail: status $status, output: $(tr '\n' '|' < "$WORK/out")"
fi

# The pause is APT_RETRY_WAIT seconds times the number of the try, read in base 10 (08 is 8), measured
# with a fake sleep that records what it was asked for.
# shellcheck disable=SC2016 # the fake's own variables, expanded when it runs.
printf '%s\n' '#!/bin/bash' 'echo "$1" >> "$WORK/slept"' > "$WORK/bin/sleep"
chmod +x "$WORK/bin/sleep"
rm -f "$WORK/slept"
APT_RETRY_WAIT=08 attempt "404 404 ok" "" jq
slept="$(tr '\n' ' ' < "$WORK/slept" 2>/dev/null || true)"
rm -f "$WORK/bin/sleep"
if [[ $status -eq 0 && "$slept" == "8 16 " ]]; then
    pass "APT_RETRY_WAIT=08 pauses 8 and 16 s"
else
    failed "APT_RETRY_WAIT=08: status $status, paused '$slept' (want '8 16 ')"
fi

# Usage errors; no temporary file is left behind.
status=0
"$INSTALL" >/dev/null 2>&1 || status=$?
if [[ $status -eq 2 ]]; then pass "no package is refused"; else failed "no package gives $status"; fi
status=0
APT_RETRY_ATTEMPTS=0 "$INSTALL" jq >/dev/null 2>&1 || status=$?
if [[ $status -eq 2 ]]; then pass "zero tries are refused"; else failed "APT_RETRY_ATTEMPTS=0 gives $status"; fi
for bad in "APT_RETRY_ATTEMPTS=21" "APT_RETRY_WAIT=601" "APT_RETRY_WAIT=soon"; do
    status=0
    env "$bad" "$INSTALL" jq >/dev/null 2>&1 || status=$?
    if [[ $status -eq 2 ]]; then pass "$bad is refused"; else failed "$bad gives $status"; fi
done
rm -f "$WORK/calls"
status=0
"$INSTALL" jq -y socat > "$WORK/out" 2>&1 || status=$?
if [[ $status -eq 2 && ! -e "$WORK/calls" ]] && grep -q '^usage: ' "$WORK/out"; then
    pass "an argument that starts with - is refused, before anything runs"
else
    failed "jq -y socat: status $status"
fi
leftover="$(find "$WORK" -name 'apt-install.*' | wc -l | tr -d ' ')"
if [[ "$leftover" == 0 ]]; then pass "no log is left behind"; else failed "$leftover logs left behind"; fi

if [[ $failures -gt 0 ]]; then
    echo "$failures failed" >&2
    exit 1
fi
echo "all passed"
