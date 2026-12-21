#!/bin/bash
set -euo pipefail
trap 'echo "Server setup failed on line $LINENO" >&2' ERR
root=/tmp/passtunnel-openvpn-proof
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077
mkdir -m 700 "$root"
cd "$root"
openssl genrsa -out ca.key 2048 >/dev/null 2>&1
openssl req -x509 -new -nodes -key ca.key -sha256 -days 1 -out ca.crt -subj "/CN=PassTunnel proof CA" >/dev/null 2>&1
openssl genrsa -out server.key 2048 >/dev/null 2>&1
openssl req -new -key server.key -out server.csr -subj "/CN=PassTunnel proof server" >/dev/null 2>&1
printf "subjectAltName=IP:10.77.0.1\nkeyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\n" > server.ext
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -out server.crt -days 1 -sha256 -extfile server.ext >/dev/null 2>&1
openssl genrsa -out client.key 2048 >/dev/null 2>&1
openssl req -new -key client.key -out client.csr -subj "/CN=PassTunnel proof client" >/dev/null 2>&1
printf "keyUsage=digitalSignature\nextendedKeyUsage=clientAuth\n" > client.ext
openssl x509 -req -in client.csr -CA ca.crt -CAkey ca.key -CAcreateserial -out client.crt -days 1 -sha256 -extfile client.ext >/dev/null 2>&1
touch requests
openssl rand -hex 16 > token
cat > server.conf <<EOF2
port 11940
proto udp4
dev tun0
topology subnet
server 10.77.0.0 255.255.255.0
ca $root/ca.crt
cert $root/server.crt
key $root/server.key
dh none
remote-cert-tls client
data-ciphers AES-256-GCM:AES-128-GCM
keepalive 5 30
persist-key
persist-tun
verb 4
status $root/status.log 1
status-version 2
log $root/openvpn.log
EOF2
cat > proof_server.py <<'PY'
import pathlib, socket
root = pathlib.Path('/tmp/passtunnel-openvpn-proof')
token = (root / 'token').read_text().strip()
listener = socket.socket()
listener.setsockopt(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, b'tun0\0')
listener.bind(('10.77.0.1', 18080))
listener.listen(4)
(root / 'ready').touch()
while True:
    connection, address = listener.accept()
    with connection:
        connection.settimeout(5)
        if not connection.recv(4096).startswith(b'GET / HTTP/'):
            continue
        with (root / 'requests').open('a') as log:
            print(address[0], file=log)
        body = f'token={token};source={address[0]}\n'.encode()
        connection.sendall(b'HTTP/1.1 200 OK\r\nContent-Length: ' + str(len(body)).encode() + b'\r\nConnection: close\r\n\r\n' + body)
PY
tcpdump -i any -nn -tttt -l 'udp port 11940 or tcp port 18080' > "$root/packets.log" 2>&1 &
capture=$!
trap 'kill "$capture" 2>/dev/null || true' EXIT
openvpn --config server.conf &
server=$!
for ((i=0; i<30; i++)); do
    kill -0 "$server" || exit 1
    if grep -q 'Initialization Sequence Completed' openvpn.log 2>/dev/null; then
        python3 proof_server.py &
        # Keep WSL alive. Either child exiting invalidates the proof.
        wait -n
        exit 1
    fi
    sleep 1
done
echo 'OpenVPN server initialization timed out' >&2
exit 1
