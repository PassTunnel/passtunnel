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
# Servers that push routes and DNS. Each answers names on its own tunnel address, and has a page at an address behind it.
# 10.99.0.1 stands for a network behind the server, 198.51.100.7 (a documentation address) for the internet, and 10.90.0.1 for a VPN
# server that Windows reaches through a gateway. Nothing is forwarded.
own=$(ip -4 route get 1.1.1.1 | sed -n 's/.* src \([0-9.]*\).*/\1/p')
echo "$own" > own-address
ip address add 10.99.0.1/32 dev lo
ip address add 198.51.100.7/32 dev lo
ip address add 10.90.0.1/32 dev lo
# For the check that IPv6 does not go around the tunnel.
ip -6 address add fd77:77::1/64 dev eth0 nodad || echo 'no IPv6 on eth0' >&2
# The network this machine shares with Windows, as OpenVPN wants it.
shared=$(python3 - "$(ip -4 -o address show dev eth0 | awk '{print $4; exit}')" <<'PY'
import ipaddress, sys
network = ipaddress.ip_interface(sys.argv[1]).network
print(network.network_address, network.netmask)
PY
)
pushing_server() { # name port device network, and the options to push on standard input
    sed -e "s/^port .*/port $2/" -e "s/^dev .*/dev $3/" -e "s/^server .*/server $4 255.255.255.0/" \
        -e '/^status/d' -e "s#^log .*#log $root/$1-server.log#" server.conf > "$1-server.conf"
    sed 's/.*/push "&"/' >> "$1-server.conf"
}
pushing_server split 11943 tun3 10.81.0.0 <<'EOF2'
route 10.99.0.0 255.255.255.0
dns server 1 address 10.81.0.1
dns server 1 resolve-domains corp.example
dns search-domains corp.example
EOF2
pushing_server full 11944 tun4 10.82.0.0 <<'EOF2'
redirect-gateway def1
dhcp-option DNS 10.82.0.1
dhcp-option DOMAIN corp.example
EOF2
pushing_server hostile 11945 tun5 10.83.0.0 <<EOF2
route $shared
route $own 255.255.255.255
route 127.0.0.0 255.0.0.0
route 224.0.0.0 240.0.0.0
route 10.98.0.0 255.255.0.0 10.66.0.1
route 10.99.0.0 255.255.255.0
route-ipv6 2001:db8:5::/48
ifconfig-ipv6 fd00::2/64 fd00::1
dhcp-option DNS 10.83.0.1
dhcp-option DNS6 fd00::1
block-outside-dns
register-dns
ip-win32 netsh
script-security 2
up calc.exe
setenv PATH x
verb 11
EOF2
pushing_server loopback-dns 11946 tun6 10.84.0.0 <<'EOF2'
route 10.99.0.0 255.255.255.0
dhcp-option DNS 127.0.0.1
EOF2
pushing_server narrow 11947 tun7 10.85.0.0 <<'EOF2'
route 10.90.0.0 255.255.255.0
EOF2
echo 'local 10.90.0.1' >> narrow-server.conf
# For the app: a sign-in, a network and names. It does not ask again in the time of the proof.
pushing_server app 11948 tun8 10.86.0.0 <<'EOF2'
route 10.99.0.0 255.255.255.0
dns server 1 address 10.86.0.1
dns server 1 resolve-domains corp.example
EOF2
cat >> app-server.conf <<EOF2
script-security 2
auth-user-pass-verify $root/verify.sh via-file
tmp-dir $root
EOF2
# The same over TCP.
pushing_server tcp 11949 tun9 10.87.0.0 <<'EOF2'
route 10.99.0.0 255.255.255.0
dns server 1 address 10.87.0.1
dns server 1 resolve-domains corp.example
route-delay 0
EOF2
sed -i 's/^proto .*/proto tcp4-server/' tcp-server.conf
cat >> tcp-server.conf <<EOF2
script-security 2
auth-user-pass-verify $root/verify.sh via-file
tmp-dir $root
EOF2
# For two connections that do not go together: a network inside that of the first server, and a second one that wants all traffic.
pushing_server overlap 11950 tun10 10.77.0.128 <<'EOF2'
route 10.97.0.0 255.255.255.0
EOF2
sed -i 's/^server .*/server 10.77.0.128 255.255.255.128/' overlap-server.conf
pushing_server second-full 11951 tun11 10.88.0.0 <<'EOF2'
redirect-gateway def1
EOF2
# For the rules between connections: one on the port of DNS, whose server wants networks of others past its tunnel, and their names, and one with too much for
# beside a full tunnel. Nobody on the runner needs 25.0.0.0/8 and 26.0.0.0/8.
pushing_server greedy 53 tun12 10.91.0.0 <<'EOF2'
route 198.51.100.0 255.255.255.0 net_gateway
route 10.99.0.0 255.255.255.0 net_gateway
route 10.94.0.0 255.255.255.0
dns server 1 address 10.91.0.1
dns server 1 resolve-domains corp.example
dns server 1 resolve-domains example
dns server 1 resolve-domains greedy.proof.example
EOF2
echo 'local 10.90.0.1' >> greedy-server.conf
pushing_server much 11952 tun13 10.92.0.0 <<'EOF2'
route 25.0.0.0 255.0.0.0
route 26.0.0.0 255.0.0.0
EOF2
# Its DNS server is in a network that the first server has, too.
pushing_server leans 11953 tun14 10.93.0.0 <<'EOF2'
route 10.99.0.0 255.255.255.0
dns server 1 address 10.99.0.1
dns server 1 resolve-domains leans.proof.example
EOF2
# Servers for Cisco AnyConnect. Nobody signs in to them by OpenVPN's rules, so they have a password only. What is behind them is on addresses of this machine,
# which Windows has no way to but the tunnel: the first of them has a network, the second everything, and the third names of its own.
for address in 10.73.0.53 10.73.0.80 10.72.1.53 198.51.100.8 10.74.0.53; do ip address add "$address/32" dev lo; done
touch ocpasswd
printf '%s\n%s\n' "$(cat password)" "$(cat password)" | ocpasswd -c ocpasswd alice
openssl x509 -in server.crt -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | base64 | sed 's/^/pin-sha256:/' > pin
anyconnect=()
anyconnect_server() { # name port network, and what it gives a client on standard input
    cat > "$1.conf" <<EOF2
auth = "plain[passwd=$root/ocpasswd]"
tcp-port = $2
udp-port = $2
run-as-user = nobody
run-as-group = nogroup
socket-file = /run/$1.socket
occtl-socket-file = /run/$1-occtl.socket
use-occtl = true
pid-file = /run/$1.pid
server-cert = $root/server.crt
server-key = $root/server.key
isolate-workers = false
max-clients = 16
max-same-clients = 0
max-ban-score = 0
min-reauth-time = 0
auth-timeout = 60
cookie-timeout = 300
keepalive = 30
dpd = 30
mobile-dpd = 30
tls-priorities = "NORMAL:%SERVER_PRECEDENCE"
cisco-client-compat = true
dtls-legacy = true
device = $1
predictable-ips = true
ipv4-network = $3
ipv4-netmask = 255.255.255.0
EOF2
    cat >> "$1.conf"
    anyconnect+=("$1")
}
anyconnect_server ac-split 4431 10.71.0.0 <<'EOF2'
route = 10.73.0.0/255.255.0.0
no-route = 10.73.9.0/255.255.255.0
dns = 10.73.0.53
default-domain = corp.example
EOF2
# For the app itself (WholeAnyConnect.cs): a one-time code, and a choice of groups.
echo 'HOTP/T30/6 alice - 3132333435363738393031323334353637383930' > oath
chmod 600 oath
anyconnect_server ac-code 4436 10.70.0.0 <<'EOF2'
route = 10.73.0.0/255.255.0.0
dns = 10.73.0.53
default-domain = corp.example
EOF2
sed -i "s#^auth = .*#auth = \"plain[passwd=$root/ocpasswd,otp=$root/oath]\"#" ac-code.conf
anyconnect_server ac-groups 4437 10.69.0.0 <<'EOF2'
route = 10.73.0.0/255.255.0.0
dns = 10.73.0.53
default-domain = corp.example
select-group = eng[Engineering]
select-group = ops[Operations]
auto-select-group = false
EOF2
printf '%s\n%s\n' "$(cat password)" "$(cat password)" | ocpasswd -g eng,ops -c ocpasswd-groups alice
sed -i "s#^auth = .*#auth = \"plain[passwd=$root/ocpasswd-groups]\"#" ac-groups.conf
anyconnect_server ac-full 4432 10.72.0.0 <<'EOF2'
route = default
no-route = 203.0.113.0/255.255.255.0
dns = 10.72.1.53
default-domain = corp.example
EOF2
anyconnect_server ac-names 4433 10.75.0.0 <<'EOF2'
route = 10.74.0.0/255.255.0.0
dns = 10.74.0.53
split-dns = corp.example
split-dns = names.proof.example
EOF2
anyconnect_server ac-bad 4434 10.76.0.0 <<EOF2
route = ${shared/ //}
route = $own/255.255.255.255
route = 127.0.0.0/255.0.0.0
route = 224.0.0.0/240.0.0.0
route = 10.73.0.0/255.255.0.0
no-route = 0.0.0.0/128.0.0.0
dns = 10.73.0.53
default-domain = corp.example
EOF2
anyconnect_server ac-loop 4435 10.78.0.0 <<'EOF2'
route = 10.73.0.0/255.255.0.0
dns = 127.0.0.1
EOF2
touch dns-queries first-packets links
# When something changes in Windows' network, as with every tunnel, Hyper-V tells this machine, and its network driver then takes eth0
# down for two seconds, sometimes twice in a row (Linux, netvsc_drv.c, `netvsc_link_change`; `links` shows it). What comes in still arrives, but
# no answer leaves, through the tunnel or not. So a check that needs an answer waits until eth0 has been up without a change for longer than that.
cat > steady_link.py <<'PY'
import pathlib, sys, time
links = pathlib.Path('/tmp/passtunnel-openvpn-proof/links')
start = time.time()
while time.time() - start < 30:
    changed, carrier = links.read_text().splitlines()[-1].split()[:2]
    if carrier == '1' and time.time() - float(changed) > 2.5:
        print(f'{time.time() - start:.1f}')
        sys.exit()
    time.sleep(0.05)
sys.exit('eth0 does not stay up')
PY
cat > proof_server.py <<'PY'
import os, pathlib, socket, threading, time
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

def note_first_packets(device, own_address):
    """Writes down each datagram. Nothing is answered: what counts is that it arrives."""
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, device)
        listener.bind((own_address, 18080))
        ready.release()
        while True:
            text, address = listener.recvfrom(100)
            with (root / 'first-packets').open('a') as log:
                print(address[0], text.decode('ascii', 'replace'), file=log)

def watch_link():
    device = pathlib.Path('/sys/class/net/eth0')
    before = None
    while True:
        now = (device / 'carrier').read_text().strip(), (device / 'carrier_changes').read_text().strip()
        if now != before:
            with (root / 'links').open('a') as log:
                print(f'{time.time():.3f}', *now, time.strftime('%H:%M:%S'), file=log)
            if before is None:
                ready.release()
            before = now
        time.sleep(0.02)

def serve_plain(family, address, port):
    """A page that is reached without a tunnel."""
    with socket.socket(family) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind((address, port))
        listener.listen(4)
        ready.release()
        while True:
            connection, _ = listener.accept()
            with connection:
                connection.settimeout(5)
                try:
                    connection.recv(4096)
                    connection.sendall(b'HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nplain')
                except OSError:
                    pass

def resolve(place, device, own_address, inside, outside):
    """Writes down every question, and answers names of the proof with `inside` or `outside`. Others fail at once, or go on to the
    server in the file `upstream`: while the decoy is Windows' only DNS server, the runner needs its own names."""
    def ask_upstream(query, client):
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as upstream:
                upstream.settimeout(3)
                upstream.sendto(query, ((root / 'upstream').read_text().strip(), 53))
                server.sendto(upstream.recv(4096), client)
        except OSError:
            pass

    server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    server.setsockopt(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, device)
    server.bind((own_address, 53))
    ready.release()
    while True:
        query, client = server.recvfrom(4096)
        try:
            labels, at = [], 12
            while query[at]:
                labels.append(query[at + 1:at + 1 + query[at]].decode('ascii', 'replace').lower())
                at += 1 + query[at]
            at += 5
            kind = int.from_bytes(query[at - 4:at - 2], 'big')
        except IndexError:
            continue
        name = '.'.join(labels)
        with (root / 'dns-queries').open('a') as log:
            print(place, name, kind, file=log)
        address = inside if name.endswith('corp.example') else outside if name.endswith('proof.example') else None
        if place == 'decoy' and not address and (root / 'upstream').exists():
            threading.Thread(target=ask_upstream, args=(query, client)).start()
            continue
        answers = 1 if address and kind == 1 else 0
        reply = query[:2] + (b'\x81\x80' if address else b'\x81\x82') + b'\0\1' + answers.to_bytes(2, 'big') + b'\0\0\0\0' + query[12:at]
        if answers:
            reply += b'\xc0\x0c\0\1\0\1' + (300).to_bytes(4, 'big') + b'\0\4' + socket.inet_aton(address)
        try:
            server.sendto(reply, client)
        except OSError:
            pass  # The tunnel is gone.

own = (root / 'own-address').read_text().strip()
ready = threading.Semaphore(0)
pages = ((b'tun0\0', '10.77.0.1'), (b'tun1\0', '10.79.0.1'), (b'tun2\0', '10.80.0.1'),
         (b'tun3\0', '10.99.0.1'), (b'tun4\0', '198.51.100.7'), (b'tun5\0', '10.99.0.1'), (b'tun7\0', '10.85.0.1'), (b'tun8\0', '10.99.0.1'), (b'tun9\0', '10.99.0.1'), (b'tun14\0', '10.93.0.1'),
         # Of AnyConnect: there is a device for each client, and only when it is there.
         (b'', '10.73.0.80'), (b'', '198.51.100.8'))
threads = [threading.Thread(target=target, args=where) for target in (serve, note_first_packets) for where in pages]
threads.append(threading.Thread(target=watch_link))
threads += [threading.Thread(target=resolve, args=where)
            for where in (('split', b'tun3\0', '10.81.0.1', '10.99.0.1', '192.0.2.98'), ('full', b'tun4\0', '10.82.0.1', '198.51.100.7', '198.51.100.7'),
                          ('hostile', b'tun5\0', '10.83.0.1', '10.99.0.1', '192.0.2.98'),
                          ('app', b'tun8\0', '10.86.0.1', '10.99.0.1', '192.0.2.98'),
                          ('greedy', b'tun12\0', '10.91.0.1', '10.99.0.1', '192.0.2.98'),
                          ('tcp', b'tun9\0', '10.87.0.1', '10.99.0.1', '192.0.2.98'),
                          ('ac-split', b'', '10.73.0.53', '10.73.0.80', '192.0.2.97'), ('ac-full', b'', '10.72.1.53', '198.51.100.8', '198.51.100.8'),
                          ('ac-names', b'', '10.74.0.53', '10.74.0.53', '192.0.2.96'),
                          # In the place of a DNS server that Windows had before.
                          ('decoy', b'eth0\0', own, '192.0.2.99', '192.0.2.99'))]
threads += [threading.Thread(target=serve_plain, args=where)
            for where in ((socket.AF_INET, '10.90.0.1', 18081), (socket.AF_INET6, '::', 18082))]
for thread in threads:
    thread.start()
for thread in threads:
    ready.acquire()
(root / 'ready').touch()
PY
tcpdump -i any -nn -tttt -l 'udp portrange 11940-11952 or tcp port 11949 or port 53 or portrange 18080-18082 or arp' > "$root/packets.log" 2>&1 &
capture=$!
trap 'kill "$capture" 2>/dev/null || true' EXIT
openvpn --config server.conf &
server=$!
openvpn --config sign-in-server.conf &
sign_in_server=$!
openvpn --config token-server.conf &
token_server=$!
servers=("$server" "$sign_in_server" "$token_server")
logs=(openvpn.log sign-in-server.log token-server.log)
for name in split full hostile loopback-dns narrow app tcp overlap second-full greedy much leans; do
    openvpn --config "$name-server.conf" &
    servers+=("$!")
    logs+=("$name-server.log")
done
for name in "${anyconnect[@]}"; do
    ocserv --foreground --config "$name.conf" > "$name-server.log" 2>&1 &
    servers+=("$!")
done
for ((i=0; i<30; i++)); do
    for pid in "${servers[@]}"; do kill -0 "$pid" || exit 1; done
    if [ "$(cat "${logs[@]}" 2>/dev/null | grep -c 'Initialization Sequence Completed')" = "${#logs[@]}" ] \
        && [ "$(ss -Hltn | grep -cE '0\.0\.0\.0:443[1-7] ')" = "${#anyconnect[@]}" ]; then
        python3 proof_server.py &
        # Keep WSL alive. Any child exiting invalidates the proof.
        wait -n
        exit 1
    fi
    sleep 1
done
echo 'OpenVPN server initialization timed out' >&2
exit 1
