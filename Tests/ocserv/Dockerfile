# A Cisco AnyConnect-compatible test server: Debian's ocserv with a password and a TOTP code (two forms),
# for the end-to-end tests of PassTunnel's Cisco AnyConnect support (Tests/ocserv/README.md). TEST ONLY:
# every secret in it (the CA and server keys made at build time, the password, the TOTP secret) is a
# throwaway that protects nothing. Never expose it beyond the machine that runs the tests.
#
#   docker build -t passtunnel-ocserv Tests/ocserv
#   docker run -d --name ocserv -p 127.0.0.1:8443:443 passtunnel-ocserv                 # sign-in only
#   docker run -d --name ocserv --cap-add NET_ADMIN --device /dev/net/tun \
#     --sysctl net.ipv6.conf.all.disable_ipv6=0 -p 8443:443 passtunnel-ocserv          # with tunnels
#   docker run -d --name ocserv-certificate -p 127.0.0.1:8444:443 passtunnel-ocserv certificate
#                                                          # sign-in only, with a client certificate as well

# debian:trixie-slim (Debian 13: ocserv 1.3.0 built with liboath, openconnect 9.12), pinned by the
# digest of its multi-arch index; Dependabot updates the digest (.github/dependabot.yml).
FROM debian:trixie-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0

# Three tries: the mirrors fail now and then. The last failure ends the build with apt's status.
RUN for try in 1 2 3; do \
        apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
            ocserv dnsmasq-base iproute2 openssl ca-certificates >/dev/null && break; \
        status=$?; [ "$try" -lt 3 ] || exit "$status"; sleep 10; \
    done; \
    rm -rf /var/lib/apt/lists/*

COPY ocserv.conf certificate.conf /etc/ocserv/
COPY users.oath /var/lib/ocserv/users.oath
COPY dnsmasq.conf /etc/ocserv/dnsmasq.conf
COPY entrypoint.sh /usr/local/sbin/ocserv-test
COPY cut.sh /usr/local/sbin/ocserv-test-cut

# A test CA and a server certificate for vpn.example.com, 127.0.0.1 and the address the tunnel job gives
# the container (Tests/ocserv/README.md), made fresh for each build: no key is ever committed. ca.pem and
# pin.txt (the server key's pin-sha256, as openconnect prints it) are read by the tests.
RUN set -eu; cd /etc/ocserv; \
    openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 30 \
        -subj "/CN=PassTunnel test CA (test only)" -keyout ca-key.pem -out ca.pem \
        -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign,cRLSign 2>/dev/null; \
    openssl req -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes \
        -subj "/CN=vpn.example.com" -keyout server-key.pem -out server.csr 2>/dev/null; \
    printf '%s\n' 'subjectAltName=DNS:vpn.example.com,IP:127.0.0.1,IP:172.31.211.10' \
        'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature' 'extendedKeyUsage=serverAuth' >server.ext; \
    openssl x509 -req -in server.csr -CA ca.pem -CAkey ca-key.pem -CAcreateserial -days 30 \
        -extfile server.ext -out server-cert.pem 2>/dev/null; \
    rm ca-key.pem server.csr server.ext ca.srl; \
    printf 'pin-sha256:%s\n' "$(openssl x509 -in server-cert.pem -pubkey -noout | openssl pkey -pubin -outform der \
        | openssl dgst -sha256 -binary | base64)" >pin.txt; \
    chmod 0600 server-key.pem; \
    # alice's and bob's password (test only); ocpasswd asks twice.
    for user in alice bob; do \
        printf '%s\n%s\n' 'example-password' 'example-password' | ocpasswd -c /etc/ocserv/ocpasswd "$user"; \
    done; \
    chmod 0755 /usr/local/sbin/ocserv-test /usr/local/sbin/ocserv-test-cut; chmod 0600 /var/lib/ocserv/users.oath

# The client certificates, also fresh for each build (Tests/ocserv/README.md): alice's, with an unencrypted
# key; bob's, with a key protected by the passphrase "example-passphrase"; and other.pem, alice's name signed
# by a CA of its own, which the server does not know. World-readable: the tests read copies as another user.
RUN set -eu; mkdir /etc/ocserv/client; cd /etc/ocserv/client; \
    for ca in ca other-ca; do \
        openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 30 \
            -subj "/CN=PassTunnel test client $ca (test only)" -keyout "$ca-key.pem" -out "$ca.pem" \
            -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign,cRLSign 2>/dev/null; \
    done; \
    printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature' \
        'extendedKeyUsage=clientAuth' >client.ext; \
    client() { \
        openssl req -newkey rsa:2048 -nodes -subj "/CN=$2" -keyout "$1-key.pem" -out client.csr 2>/dev/null; \
        openssl x509 -req -in client.csr -CA "$3.pem" -CAkey "$3-key.pem" -CAcreateserial -days 30 \
            -extfile client.ext -out "$1.pem" 2>/dev/null; \
    }; \
    client alice alice ca; client bob bob ca; client other alice other-ca; \
    openssl pkcs8 -topk8 -in bob-key.pem -passout pass:example-passphrase -out bob-encrypted.pem; \
    mv bob-encrypted.pem bob-key.pem; \
    rm ca-key.pem other-ca-key.pem other-ca.pem client.csr client.ext ./*.srl; chmod 0644 ./*.pem; \
    cat /etc/ocserv/ocserv.conf /etc/ocserv/certificate.conf >/etc/ocserv/ocserv-certificate.conf

EXPOSE 443/tcp 443/udp
ENTRYPOINT ["/usr/local/sbin/ocserv-test"]
