#!/bin/bash
# Runs a SwiftPM command (`swift build`, `swift test`, `swift package resolve`) and runs it again when it
# failed for one of two reasons that are not ours, both of which stop it before anything is compiled:
#
#   scripts/swift-retry.sh swift build -c release --product passtunnel
#
# 1. The Swift build system itself crashed. The toolchain's build system (swift-build, run inside
#    swift-package) sometimes segfaults on the Linux runners while it plans a build, before any of our
#    code compiles: exit 139 and a crash report whose frames name swift-build / SWBCore
#    (https://github.com/PassTunnel/passtunnel/issues/202). A second run passes. The command is run again
#    exactly once for this, and only when both hold:
#
#      - it exited with a signal-like status (128 or more), and
#      - its output has "Program crashed" and a frame of the build system: swift-build, swift-package or
#        an SWB* module (SWBCore, SWBTaskConstruction, ...).
#
# 2. A dependency could not be downloaded. SwiftPM fetches the packages and the binary artifacts that
#    Package.resolved pins (Sparkle's from its GitHub release) before it plans a build, and a download
#    that fails for a moment ends the command there: "error: failed downloading '...' which is required
#    by binary target 'Sparkle': badResponseStatusCode(618)"
#    (https://github.com/PassTunnel/passtunnel/issues/326). The command is run again at most twice for
#    this, after a pause (SWIFT_RETRY_WAIT seconds, 0 to 600, default 15; then twice that), and only when
#    it exited with an ordinary failure (1 to 127, not a signal) and its output has a line that starts
#    with one of SwiftPM's own download errors, optionally after the package it concerns (SwiftPM's
#    diagnostic prefix, "error: 'swift-crypto': ..."):
#
#      error: failed downloading '...'                          a binary artifact
#      error: Failed to clone repository ...                    a package's repository
#      error: Couldn't fetch updates from remote repositories   a package's repository, already cloned
#
#    A compiler's or a test's diagnostic starts with its file ("/src/X.swift:12: error: ..."), so none of
#    them matches, whatever it quotes.
#
# The crash rule is checked first, and once it was used, a second crash of the build system ends the
# command with its status whatever else the output says. Every other result is returned as it is, so a
# compile error, a failing test, a crash of a test or of our own code (no build-system frame), a second
# crash of the build system and a third failed download all fail the step, with the status of the
# command itself. Each run again is announced with a GitHub Actions warning annotation, so the
# flakiness stays visible. The output (standard error included, merged into standard output) streams to
# the log as it comes and is kept in a temporary file only for the checks.
set -uo pipefail

if [[ $# -eq 0 ]]; then
    echo "usage: swift-retry.sh command [argument...]" >&2
    exit 2
fi
# Base 10 (a leading zero is not octal), at most ten minutes.
WAIT="${SWIFT_RETRY_WAIT:-15}"
if [[ ! "$WAIT" =~ ^[0-9]{1,4}$ ]] || ((10#$WAIT > 600)); then
    echo "swift-retry.sh: SWIFT_RETRY_WAIT must be a number of seconds from 0 to 600: $WAIT" >&2
    exit 2
fi
WAIT=$((10#$WAIT))

LOG="$(mktemp "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/swift-retry.XXXXXX")"
trap 'rm -f "$LOG"' EXIT

# The status of the command itself, not of tee.
run() {
    "$@" 2>&1 | tee "$LOG"
    return "${PIPESTATUS[0]}"
}

# Rule 1: the status ($1) and the output of the last run show a crash of the build system.
build_system_crashed() {
    [[ $1 -ge 128 ]] \
        && grep -q 'Program crashed' "$LOG" \
        && grep -Eq 'swift-build|swift-package|SWB[A-Za-z]+' "$LOG"
}

# Rule 2: the last run failed (status $1, not a signal) on one of SwiftPM's download errors. "Couldn't"
# has a typographic apostrophe in SwiftPM's message: one to three bytes, whatever the locale.
download_failed() {
    [[ $1 -ge 1 && $1 -le 127 ]] \
        && grep -Eq "^error: ('[^']+': )?(failed downloading '|Failed to clone repository |Couldn.{1,3}t fetch updates from remote repositories)" "$LOG"
}

crashes=0
downloads=0
status=0
run "$@" || status=$?
while [[ $status -ne 0 ]]; do
    if build_system_crashed "$status"; then
        # A second crash of the build system fails, as before the download rule existed.
        [[ $crashes -lt 1 ]] || break
        crashes=$((crashes + 1))
        echo "::warning title=Swift build system crashed::'$1 ${2:-}' exited with $status in the build system; running it once more (issue 202)"
    elif [[ $downloads -lt 2 ]] && download_failed "$status"; then
        downloads=$((downloads + 1))
        pause=$((WAIT * downloads))
        echo "::warning title=Swift dependency download failed::'$1 ${2:-}' could not download a dependency (the error above); running it again in $pause s, retry $downloads of 2 (issue 326)"
        sleep "$pause"
    else
        break
    fi
    status=0
    run "$@" || status=$?
done

exit "$status"
