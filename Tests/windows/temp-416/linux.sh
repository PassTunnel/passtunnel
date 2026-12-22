#!/bin/bash
# One server, clients that start 1 s before a 30-second boundary or in the middle, with answers held for 2.5 s or not.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=$PWD/linux-results; mkdir -p "$out"; work=$(mktemp -d); cd "$work"
openssl req -x509 -new -nodes -newkey rsa:2048 -keyout ca.key -out ca.crt -days 1 -subj "/CN=proof CA" 2>/dev/null
for who in server client; do
  openssl req -new -nodes -newkey rsa:2048 -keyout $who.key -out $who.csr -subj "/CN=$who" 2>/dev/null
  printf "keyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=${who}Auth\n" > $who.ext
  openssl x509 -req -in $who.csr -CA ca.crt -CAkey ca.key -CAcreateserial -out $who.crt -days 1 -extfile $who.ext 2>/dev/null
done
openvpn --version | head -1 | tee "$out/version.txt"
sudo openvpn --port 11940 --proto udp4 --dev tun0 --topology subnet --server 10.77.0.0 255.255.255.0 --ca ca.crt --cert server.crt --key server.key \
  --dh none --duplicate-cn --keepalive 5 30 --verb 4 --log "$out/server.log" &
sleep 3
python3 "$here/late_relay.py" 11950 11940 2.5 > "$out/relay.log" &
client() { # name port
  timeout 25 openvpn --client --dev null --dev-type tun --proto udp4 --remote 127.0.0.1 "$2" --nobind --ca ca.crt --cert client.crt --key client.key \
    --ifconfig-noexec --route-noexec --connect-retry-max 1 --verb 3 > "$out/client-$1.log" 2>&1 || true
}
at() { python3 -c "import time;n=time.time();time.sleep((float($1)-n)%30)"; }
for round in 1 2 3; do
  for case in across:29:11950 middle:12:11950 plain:29:11940; do
    IFS=: read -r name second port <<< "$case"
    at "$second"
    for i in 1 2 3 4 5 6 7 8 9 10; do client "$name-$round-$i" "$port" & pids[$i]=$!; done
    for i in 1 2 3 4 5 6 7 8 9 10; do wait "${pids[$i]}"; done
  done
done
sudo chmod a+r "$out"/*
for name in across middle plain; do
  echo "$name: $(grep -l 'Initialization Sequence Completed' "$out"/client-$name-*.log | wc -l) of $(ls "$out"/client-$name-*.log | wc -l) connected, $(grep -l Unroutable "$out"/client-$name-*.log | wc -l) with unroutable packets"
done | tee "$out/summary.txt"
sudo pkill -x openvpn || true
kill %2 2>/dev/null || true
