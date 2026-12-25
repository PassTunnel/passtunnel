#!/bin/bash
# Starts the stand-in for a FortiGate (server.py) in a throwaway Linux: the proof's WSL, or a container.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=/tmp/fortinet
umask 077
mkdir -p "$root"
cd "$root"
openssl req -x509 -newkey rsa:2048 -nodes -keyout ca.key -out ca.crt -days 2 -subj "/CN=PassTunnel trial CA" -addext "keyUsage=critical,keyCertSign,cRLSign" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -keyout server.key -out server.csr -subj "/CN=vpn.example.com" 2>/dev/null
printf 'subjectAltName=DNS:vpn.example.com\nbasicConstraints=CA:FALSE\nkeyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\n' >server.ext
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -out server.crt -days 2 -sha256 -extfile server.ext 2>/dev/null
openssl x509 -in server.crt -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | base64 >pin
openssl rand -hex 16 >token
openssl rand -hex 8 >password
echo 135790 >code
echo 10.91.0.2 >address
touch requests names tunnels server.log
for module in ppp_async tun; do modprobe "$module" 2>/dev/null || echo "no module $module" >&2; done
ip address add 10.99.0.1/32 dev lo
[ -e /dev/ppp ] || mknod /dev/ppp c 108 0
# An ordinary OpenVPN server too, for a second VPN beside this one.
if command -v openvpn >/dev/null; then
    openssl req -x509 -newkey rsa:2048 -nodes -keyout client.key -out client.crt -days 2 -subj "/CN=alice" 2>/dev/null
    openvpn --daemon --log openvpn.log --dev tun9 --dev-type tun --proto udp4 --port 11940 --topology subnet --server 10.77.0.0 255.255.255.0 --dh none \
        --cert server.crt --key server.key --peer-fingerprint "$(openssl x509 -in client.crt -noout -fingerprint -sha256 | cut -d= -f2)" --data-ciphers AES-256-GCM
fi
exec python3 "$here/server.py" "$root"
