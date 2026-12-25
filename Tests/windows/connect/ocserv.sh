#!/bin/bash
# The servers for the tests on Windows, in a Linux of their own (WSL, or a container with NET_ADMIN and /dev/net/tun): docs/WINDOWS_CONNECT_PROGRAM.md, "Tests".
# For tests only: every secret here protects nothing.
#
#   4431  ocserv: password; split tunnel
#   4432  ocserv: password, then a one-time code
#   4433  ocserv: password; everything into the tunnel
#   4434  ocserv: password; a list of groups
#   4435  ocserv: password; ends a session after 40 seconds, 4436 an idle one after 15
#   10443 server.py; 10444 the same with an expired certificate
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=/tmp/connect
rm -rf $work; mkdir -p $work; cd $work
modprobe tun 2>/dev/null || true
[ -e /dev/net/tun ] || { mkdir -p /dev/net; mknod /dev/net/tun c 10 200; }

subject='/CN=PassTunnel test CA (test only)'
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 30 -subj "$subject" -keyout ca-key.pem -out ca.pem \
    -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign,cRLSign 2>/dev/null
openssl req -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -subj /CN=vpn.example.com -keyout key.pem -out server.csr 2>/dev/null
printf '%s\n' subjectAltName=DNS:vpn.example.com basicConstraints=critical,CA:FALSE keyUsage=critical,digitalSignature extendedKeyUsage=serverAuth >server.ext
openssl x509 -req -in server.csr -CA ca.pem -CAkey ca-key.pem -CAcreateserial -days 30 -extfile server.ext -out cert.pem 2>/dev/null
printf '%s\n' '[ca]' 'default_ca=c' '[c]' 'new_certs_dir=.' 'database=index' 'serial=serial' 'default_md=sha256' 'policy=p' '[p]' 'commonName=supplied' >ca.cnf
touch index; echo 77 >serial
openssl ca -batch -config ca.cnf -cert ca.pem -keyfile ca-key.pem -in server.csr -extfile server.ext -startdate 20250101000000Z -enddate 20250201000000Z -notext -out expired.pem 2>/dev/null
printf 'pin-sha256:%s\n' "$(openssl x509 -in cert.pem -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | base64)" >pin

printf 'example-password\nexample-password\n' | ocpasswd -c passwd -g eng,ops alice
for i in $(seq 1 9); do
    printf 'example-password\nexample-password\n' | ocpasswd -c passwd "bob$i"
    echo "HOTP/T30/6 bob$i - 3132333435363738393031323334353637383930" >>oath
done
chmod 600 oath passwd

ip addr add 10.212.0.53/32 dev lo; ip addr add 10.212.0.80/32 dev lo
serve() { # port, name, number of the network, and more lines for the configuration
    local port=$1 name=$2 number=$3 code=; shift 3
    [ "$name" != code ] || code=",otp=$work/oath"
    { cat <<END
auth = "plain[passwd=$work/passwd$code]"
tcp-port = $port
udp-port = $port
run-as-user = nobody
run-as-group = nogroup
socket-file = $work/$name.socket
occtl-socket-file = $work/$name.occtl
pid-file = $work/$name.pid
server-cert = $work/cert.pem
server-key = $work/key.pem
isolate-workers = false
use-occtl = true
max-clients = 50
max-same-clients = 0
max-ban-score = 0
min-reauth-time = 0
auth-timeout = 60
cookie-timeout = 60
persistent-cookies = false
deny-roaming = false
keepalive = 30
dpd = 30
try-mtu-discovery = false
tls-priorities = "NORMAL:%SERVER_PRECEDENCE"
cisco-client-compat = true
dtls-legacy = true
device = $name
predictable-ips = true
ipv4-network = 10.211.$number.0/24
dns = 10.212.0.53
banner = "Welcome to Acme"
END
    printf '%s\n' "$@"; } >"$name.conf"
    ocserv --foreground --config "$name.conf" --debug 1 >"$name.log" 2>&1 &
}
split=('route = 10.212.0.0/16' 'no-route = 10.212.99.0/24' 'split-dns = corp.example.com' 'default-domain = corp.example.com')
serve 4431 plain 1 "${split[@]}"
serve 4432 code 2 "${split[@]}"
serve 4433 full 3 'route = default' 'tunnel-all-dns = true'
serve 4434 groups 4 "${split[@]}" 'select-group = eng[Engineering]' 'select-group = ops[Operations]' 'auto-select-group = false'
serve 4435 session 5 "${split[@]}" 'session-timeout = 40'
serve 4436 idle 6 "${split[@]}" 'idle-timeout = 15'
dnsmasq --no-daemon --no-resolv --no-hosts --bind-interfaces --listen-address=10.212.0.53 --address=/intranet.corp.example.com/10.212.0.80 --address=/www.example.net/10.212.0.80 >dnsmasq.log 2>&1 &
CONNECT_TEST=$work python3 "$here/server.py" cert.pem key.pem 10443 server.log >server.err 2>&1 &
python3 "$here/server.py" expired.pem key.pem 10444 expired.log >expired.err 2>&1 &
for port in 4431 4432 4433 4434 4435 4436 10443 10444; do
    for _ in $(seq 50); do (exec 3<>/dev/tcp/127.0.0.1/$port) 2>/dev/null && continue 2; sleep 0.2; done
    echo "nobody listens on $port" >&2; tail -n 20 ./*.log >&2; exit 1
done
touch ready
wait
