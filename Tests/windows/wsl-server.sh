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
# A second server that wants a password with a one-time code, or the password alone, and asks again after 20 seconds.
# It writes down who signed in how, but not the secret.
touch sign-ins used-codes
openssl rand -hex 12 > password
cat > verify.sh <<'SH'
#!/bin/bash
cd /tmp/passtunnel-openvpn-proof
user=$(sed -n 1p "$1")
secret=$(sed -n 2p "$1")
password=$(cat password)
encoded=$(printf %s "$password" | base64 -w0)
six='[0-9][0-9][0-9][0-9][0-9][0-9]'
kind=unknown code= result=refused
case "$secret" in
    "$password") kind=password ;;
    "$password"$six) kind=appended code=${secret#"$password"} ;;
    $six"$password") kind=prepended code=${secret%"$password"} ;;
    "SCRV1:$encoded:"*) kind=challenge code=$(printf %s "${secret##*:}" | base64 -d) ;;
esac
if [ "$kind" = password ]; then
    result=accepted
elif [ "$kind" != unknown ] && [ -n "$code" ] && ! grep -qx "$code" used-codes; then
    echo "$code" >> used-codes
    result=accepted
fi
echo "$user $kind $result" >> sign-ins
[ "$result" = accepted ]
SH
chmod 700 verify.sh
sed -e 's/^port .*/port 11941/' -e 's/^dev .*/dev tun1/' -e 's/^server .*/server 10.79.0.0 255.255.255.0/' \
    -e '/^status/d' -e "s#^log .*#log $root/sign-in-server.log#" server.conf > sign-in-server.conf
cat >> sign-in-server.conf <<EOF2
tun-mtu 1400
reneg-sec 20
script-security 2
auth-user-pass-verify $root/verify.sh via-file
tmp-dir $root
EOF2
# The same with a session token, which the client then uses in place of the code when it signs in again.
sed -e 's/^port .*/port 11942/' -e 's/^dev .*/dev tun2/' -e 's/^server .*/server 10.80.0.0 255.255.255.0/' \
    -e "s#^log .*#log $root/token-server.log#" sign-in-server.conf > token-server.conf
echo 'auth-gen-token 3600 120' >> token-server.conf
cat > proof_server.py <<'PY'
import os, pathlib, socket, threading
root = pathlib.Path('/tmp/passtunnel-openvpn-proof')
token = (root / 'token').read_text().strip()

def give_up(error):
    threading.__excepthook__(error)
    os._exit(1)

threading.excepthook = give_up

def serve(device, own_address):
    listener = socket.socket()
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, device)
    listener.bind((own_address, 18080))
    listener.listen(4)
    ready.release()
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

ready = threading.Semaphore(0)
threads = [threading.Thread(target=serve, args=where)
           for where in ((b'tun0\0', '10.77.0.1'), (b'tun1\0', '10.79.0.1'), (b'tun2\0', '10.80.0.1'))]
for thread in threads:
    thread.start()
for thread in threads:
    ready.acquire()
(root / 'ready').touch()
PY
tcpdump -i any -nn -tttt -l 'udp portrange 11940-11942 or tcp port 18080' > "$root/packets.log" 2>&1 &
capture=$!
trap 'kill "$capture" 2>/dev/null || true' EXIT
openvpn --config server.conf &
server=$!
openvpn --config sign-in-server.conf &
sign_in_server=$!
openvpn --config token-server.conf &
token_server=$!
for ((i=0; i<30; i++)); do
    kill -0 "$server" "$sign_in_server" "$token_server" || exit 1
    if grep -q 'Initialization Sequence Completed' openvpn.log 2>/dev/null \
        && grep -q 'Initialization Sequence Completed' sign-in-server.log 2>/dev/null \
        && grep -q 'Initialization Sequence Completed' token-server.log 2>/dev/null; then
        python3 proof_server.py &
        # Keep WSL alive. Any child exiting invalidates the proof.
        wait -n
        exit 1
    fi
    sleep 1
done
echo 'OpenVPN server initialization timed out' >&2
exit 1
