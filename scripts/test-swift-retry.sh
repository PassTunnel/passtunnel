#!/bin/bash
# Self-test of swift-retry.sh with fake commands (no Swift needed): a crash of the build system (exit 139,
# "Program crashed" and a swift-build frame) is run once more, and passes or fails with the second run;
# a compile error, a crash without a build-system frame, "Program crashed" with an ordinary exit status
# and an exit of 139 without the report are not run again. A failed download of a dependency (SwiftPM's
# own error for a binary artifact, a clone or a fetch, with or without the package's name before it) is
# run again at most twice, after the pause SWIFT_RETRY_WAIT gives (in base 10); a failing test or a
# compiler diagnostic that quotes that error, a download error with exit 0, a compile error after a
# failed download and a second crash whose output also has a download error are not run again. The
# status of the command and its output are kept.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RETRY="$ROOT/scripts/swift-retry.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
export RUNNER_TEMP="$WORK"
export SWIFT_RETRY_WAIT=0    # no pause between the runs here

failures=0
pass() { echo "ok: $1"; }
failed() { echo "FAIL: $1" >&2; failures=$((failures + 1)); }

# A fake command, fake.sh MODE...: it counts its runs in $WORK/count and, on run N, does what the Nth
# word of MODES says. crash: the report of the build system and exit 139; appcrash: a report of our own
# code and exit 139; bare139: exit 139 and no report; error: a compile error and exit 1; softcrash: the
# report but exit 1; download, clone, fetch: SwiftPM's error for a binary artifact, a repository it
# could not clone and one it could not update (with the package's name, SwiftPM's diagnostic prefix),
# and exit 1; testquote: a failing test whose message quotes the download error, and exit 1; fixture: a
# diagnostic of a file that starts with the download error, and exit 1; crashdl: the crash of the build
# system with a download error in the same output, and exit 139; downloadok: the download error but
# exit 0; ok: success.
cat > "$WORK/fake.sh" <<'FAKE'
#!/bin/bash
count=$(( $(cat "$WORK/count" 2>/dev/null || echo 0) + 1 ))
echo "$count" > "$WORK/count"
read -r -a modes <<< "$MODES"
mode="${modes[$((count - 1))]:-ok}"
case "$mode" in
    crash)
        echo "Compiling something"
        echo "*** Program crashed: Bad pointer dereference at 0xffff002cd756f6fb ***" >&2
        echo "Thread 2 \"DispatchWorker\" crashed:" >&2
        echo "0 discoveredClangToolInfo(...) in swift-package at swift-build/Sources/SWBCore/ToolInfo/ClangToolInfo.swift:132:21" >&2
        exit 139 ;;
    appcrash)
        echo "*** Program crashed: Bad pointer dereference at 0x0 ***" >&2
        echo "0 main in PassTunnelTests at Sources/PassTunnelCore/Thing.swift:10:5" >&2
        exit 139 ;;
    bare139) echo "Segmentation fault"; exit 139 ;;
    error) echo "Sources/X.swift:1:1: error: cannot find 'x' in scope" >&2; exit 1 ;;
    softcrash)
        echo "*** Program crashed: Bad pointer dereference ***" >&2
        echo "0 f in swift-build at swift-build/Sources/SWBCore/X.swift:1:1" >&2
        exit 1 ;;
    download)
        echo "Fetching https://github.com/sparkle-project/Sparkle/releases/download/2.10.1/Sparkle-for-Swift-Package-Manager.zip"
        echo "error: failed downloading 'https://github.com/sparkle-project/Sparkle/releases/download/2.10.1/Sparkle-for-Swift-Package-Manager.zip' which is required by binary target 'Sparkle': badResponseStatusCode(618)" >&2
        exit 1 ;;
    clone)
        echo "Fetching https://github.com/apple/swift-crypto.git"
        echo "error: Failed to clone repository https://github.com/apple/swift-crypto.git:" >&2
        echo "    fatal: unable to access 'https://github.com/apple/swift-crypto.git/': The requested URL returned error: 502" >&2
        exit 1 ;;
    fetch)
        echo "error: 'swift-asn1': Couldn’t fetch updates from remote repositories:" >&2
        echo "    fatal: unable to access 'https://github.com/apple/swift-asn1.git/': Could not resolve host: github.com" >&2
        exit 1 ;;
    testquote)
        echo "Test Case 'DownloadTests.testMessage' started"
        echo "/src/Tests/X.swift:10: error: DownloadTests.testMessage : XCTAssertEqual failed: (\"error: failed downloading 'x'\") is not equal to (\"\")" >&2
        echo "Test Case 'DownloadTests.testMessage' failed (0.001 seconds)"
        exit 1 ;;
    fixture)
        echo "/path/File.swift:12: error: failed downloading 'fixture'" >&2
        exit 1 ;;
    crashdl)
        echo "error: failed downloading 'https://example.com/a.zip' which is required by binary target 'A': badResponseStatusCode(502)" >&2
        echo "*** Program crashed: Bad pointer dereference at 0xffff002cd756f6fb ***" >&2
        echo "0 discoveredClangToolInfo(...) in swift-package at swift-build/Sources/SWBCore/ToolInfo/ClangToolInfo.swift:132:21" >&2
        exit 139 ;;
    downloadok) echo "error: failed downloading 'https://example.com/a.zip' which is required by binary target 'A'"; exit 0 ;;
    ok) echo "Build complete!"; exit 0 ;;
esac
FAKE
chmod +x "$WORK/fake.sh"
export WORK

# check NAME "MODES" EXPECTED_STATUS EXPECTED_RUNS EXPECT_WARNING(yes|no)
check() {
    local name="$1" status=0 runs warned=no
    export MODES="$2"
    rm -f "$WORK/count"
    "$RETRY" "$WORK/fake.sh" > "$WORK/out" 2>&1 || status=$?
    runs="$(cat "$WORK/count")"
    grep -q '^::warning' "$WORK/out" && warned=yes
    if [[ $status -eq $3 && $runs -eq $4 && $warned == "$5" ]]; then
        pass "$name"
    else
        failed "$name: status $status (want $3), runs $runs (want $4), warning $warned (want $5)"
    fi
}

check "a crash of the build system is run once more and passes" "crash ok" 0 2 yes
check "a second crash fails with 139, run no more than twice" "crash crash ok" 139 2 yes
check "a crash and then a compile error fails with 1" "crash error" 1 2 yes
check "success is run once" "ok" 0 1 no
check "a compile error is not run again" "error ok" 1 1 no
check "a crash of our own code is not run again" "appcrash ok" 139 1 no
check "exit 139 without the report is not run again" "bare139 ok" 139 1 no
check "the report with an ordinary exit status is not run again" "softcrash ok" 1 1 no
check "a failed download is run again and passes" "download ok" 0 2 yes
check "two failed downloads are run again and pass" "download download ok" 0 3 yes
check "a third failed download fails with 1, run no more than three times" "download download download ok" 1 3 yes
check "a failed clone is run again" "clone ok" 0 2 yes
check "a failed fetch, with the package's name before it, is run again" "fetch ok" 0 2 yes
check "a compile error after a failed download fails with 1" "download error ok" 1 2 yes
check "a failing test that quotes the download error is not run again" "testquote ok" 1 1 no
check "a file's diagnostic that starts with the download error is not run again" "fixture ok" 1 1 no
check "a second crash fails with 139 although its output has a download error" "crashdl crashdl ok" 139 2 yes
check "the download error with exit 0 is success" "downloadok" 0 1 no
check "a crash and then a failed download are each run again" "crash download ok" 0 3 yes
check "a failed download and then a crash are each run again" "download crash ok" 0 3 yes
check "a second crash after a failed download fails with 139" "crash download crash ok" 139 3 yes

# Each run again leaves one warning, and SwiftPM's error stays in the output.
export MODES="download download download"
rm -f "$WORK/count"
"$RETRY" "$WORK/fake.sh" > "$WORK/out" 2>&1 || true
warnings="$(grep -c '^::warning title=Swift dependency download failed::' "$WORK/out" || true)"
errors="$(grep -c "^error: failed downloading 'https://github.com/sparkle-project/" "$WORK/out" || true)"
if [[ "$warnings" == 2 && "$errors" == 3 ]]; then
    pass "two warnings for two runs again, and the error of each run in the output"
else
    failed "$warnings warnings (want 2) and $errors errors (want 3) in the output"
fi

# The crash rule runs a crash with a download error once more, with its own warning only.
export MODES="crashdl crashdl ok"
rm -f "$WORK/count"
"$RETRY" "$WORK/fake.sh" > "$WORK/out" 2>&1 || true
if [[ "$(grep -c '^::warning' "$WORK/out")" == 1 ]] && grep -q '^::warning title=Swift build system crashed::' "$WORK/out"; then
    pass "a crash with a download error gets the crash warning alone"
else
    failed "the warnings of a crash with a download error: $(grep '^::warning' "$WORK/out" | tr '\n' '|')"
fi

# The pause is SWIFT_RETRY_WAIT seconds, then twice that, read in base 10 (08 is 8, not an error),
# measured with a fake sleep that records what it was asked for.
mkdir -p "$WORK/bin"
# shellcheck disable=SC2016 # the fake's own variables, expanded when it runs.
printf '%s\n' '#!/bin/bash' 'echo "$1" >> "$WORK/slept"' > "$WORK/bin/sleep"
chmod +x "$WORK/bin/sleep"
for wait in 08 010; do
    export MODES="download download ok"
    rm -f "$WORK/count" "$WORK/slept"
    status=0
    PATH="$WORK/bin:$PATH" SWIFT_RETRY_WAIT="$wait" "$RETRY" "$WORK/fake.sh" >/dev/null 2>&1 || status=$?
    slept="$(tr '\n' ' ' < "$WORK/slept" 2>/dev/null || true)"
    want="$((10#$wait)) $((2 * 10#$wait)) "
    if [[ $status -eq 0 && "$slept" == "$want" ]]; then
        pass "SWIFT_RETRY_WAIT=$wait pauses ${want% }"
    else
        failed "SWIFT_RETRY_WAIT=$wait: status $status, paused '$slept' (want '$want')"
    fi
done

# The output streams to the caller, and the command's arguments arrive as they are.
export MODES="ok"
rm -f "$WORK/count"
if [[ "$("$RETRY" "$WORK/fake.sh" 2>/dev/null)" == "Build complete!" ]]; then
    pass "the output of the command is passed on"
else
    failed "the output of the command is not passed on"
fi
args="$("$RETRY" printf '%s|' 'a b' c)"
if [[ "$args" == "a b|c|" ]]; then pass "arguments are kept"; else failed "arguments are changed: $args"; fi

# No command is a usage error; no temporary file is left behind.
status=0
"$RETRY" >/dev/null 2>&1 || status=$?
if [[ $status -eq 2 ]]; then pass "no command is refused"; else failed "no command gives $status"; fi
status=0
SWIFT_RETRY_WAIT=soon "$RETRY" true >/dev/null 2>&1 || status=$?
if [[ $status -eq 2 ]]; then pass "a pause that is not a number is refused"; else failed "SWIFT_RETRY_WAIT=soon gives $status"; fi
status=0
SWIFT_RETRY_WAIT=601 "$RETRY" true >/dev/null 2>&1 || status=$?
if [[ $status -eq 2 ]]; then pass "a pause over 600 s is refused"; else failed "SWIFT_RETRY_WAIT=601 gives $status"; fi
leftover="$(find "$WORK" -name 'swift-retry.*' | wc -l | tr -d ' ')"
if [[ "$leftover" == 0 ]]; then pass "no log is left behind"; else failed "$leftover logs left behind"; fi

if [[ $failures -gt 0 ]]; then
    echo "$failures failed" >&2
    exit 1
fi
echo "all passed"
