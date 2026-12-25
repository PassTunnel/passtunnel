#!/bin/bash
# The program with the compiler's sanitizers in a container: the cases against server.py, and the fuzzer for five minutes. Needs Docker only.
set -euo pipefail
repo=$(cd "$(dirname "$0")/../../.." && pwd)
docker build --quiet --tag passtunnel-connect-test "$repo/Tests/windows/connect" >/dev/null
docker run --rm --cap-add NET_ADMIN --device /dev/net/tun --add-host vpn.example.com:127.0.0.1 -v "$repo:/repo:ro" passtunnel-connect-test bash -euc '
    tests=/repo/Tests/windows/connect
    $tests/build.sh
    mkdir /t && cd /t && mkdir corpus
    openssl req -x509 -newkey rsa:2048 -nodes -keyout key.pem -out cert.pem -days 30 -subj /CN=vpn.example.com 2>/dev/null
    pin=pin-sha256:$(openssl x509 -in cert.pem -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | base64)
    python3 $tests/server.py cert.pem key.pem 10443 server.log & sleep 1
    result=0
    python3 $tests/cases.py signin /build/passtunnel-connect 127.0.0.1 10443 "$pin" || result=1
    python3 $tests/cases.py tunnel /build/passtunnel-connect 127.0.0.1 10443 "$pin" tun7 || result=1
    /build/fuzz -max_total_time=300 -max_len=8000 -verbosity=0 -print_final_stats=1 corpus || result=1
    exit $result'
