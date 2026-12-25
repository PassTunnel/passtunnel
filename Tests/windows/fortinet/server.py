"""A stand-in for a FortiGate's SSL VPN, for the trial on Windows only. PPP is spoken by the system's pppd.

The requests and answers follow what openconnect 9.21 (fortinet.c, ppp.c) and openfortivpn 1.24.2 (http.c, io.c) expect of a
FortiGate. It is no FortiGate. openfortivpn, which is
known to work with real ones, connects to it with a password and with a code, but only a real one can show: its TLS and its ciphers, its own PPP,
host checks, FortiToken push, e-mail and SMS codes, RADIUS challenges, how long a session may be taken up again, and what a certain FortiOS changes.
"""
import http.client, pathlib, secrets, select, socket, ssl, struct, subprocess, sys, threading, time
import urllib.parse

from OpenSSL import SSL

root = pathlib.Path(sys.argv[1])
PORT = 10443
# openfortivpn insists on 169.254.2.1 as the far end, so a FortiGate must agree to it. NAMES is the server for names.
GATEWAY, NAMES = '169.254.2.1', '10.99.0.1'
password = (root / 'password').read_text().strip()
SWITCHES = 'dtls', 'full', 'no-reconnect', 'cut', 'cut-dtls'
sessions, challenges, used_codes, lock = {}, {}, set(), threading.Lock()


def log(text):
    with lock, open(root / 'server.log', 'a') as file:
        file.write(f'{time.time():.3f} {text}\n')


def setting(name):
    return (root / name).exists()


# --- PPP: FortiGate has a header of six bytes and no HDLC, pppd has HDLC.

def crc_table():
    for value in range(256):
        for _ in range(8):
            value = value >> 1 ^ 0x8408 if value & 1 else value >> 1
        yield value


CRC = list(crc_table())


def to_hdlc(payload):
    if payload[:2] != b'\xff\x03':
        payload = b'\xff\x03' + payload
    crc = 0xffff
    for byte in payload:
        crc = crc >> 8 ^ CRC[(crc ^ byte) & 0xff]
    out = bytearray(b'\x7e')
    for byte in payload + struct.pack('<H', crc ^ 0xffff):
        out += bytes([0x7d, byte ^ 0x20]) if byte < 0x20 or byte in (0x7d, 0x7e) else bytes([byte])
    return bytes(out + b'\x7e')


class Pppd:
    def __init__(self, name):
        self.socket, other = socket.socketpair()
        self.buffer = b''
        self.process = subprocess.Popen(
            ['pppd', 'notty', 'nodetach', 'noauth', 'local', 'nodefaultroute', 'noccp', 'novj', 'nopcomp', 'noaccomp', 'noipv6', 'noproxyarp',
             'mtu', '1354', 'mru', '1354', 'lcp-echo-interval', '0', 'ipcp-accept-local', 'debug', 'logfile', str(root / f'pppd-{name}.log'),
             f'{GATEWAY}:{client()}'], stdin=other, stdout=other)
        other.close()

    def write(self, payload):
        self.socket.sendall(to_hdlc(payload))

    def read(self):
        """The payloads that are complete, or None at the end."""
        data = self.socket.recv(65536)
        if not data:
            return None
        *frames, self.buffer = (self.buffer + data).split(b'\x7e')
        payloads = []
        for frame in frames:
            plain, escaped = bytearray(), False
            for byte in frame:
                if escaped:
                    plain.append(byte ^ 0x20)
                    escaped = False
                elif byte == 0x7d:
                    escaped = True
                else:
                    plain.append(byte)
            if len(plain) > 4:
                payloads.append(bytes(plain[:-2]).removeprefix(b'\xff\x03'))
        return payloads

    def close(self):
        self.socket.close()
        try:
            self.process.wait(5)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()


def frame(payload):
    return struct.pack('>HHH', len(payload) + 6, 0x5050, len(payload)) + payload


def unframe(buffer):
    """The payloads at the start of `buffer`, and the rest."""
    payloads = []
    while len(buffer) >= 6:
        total, magic, length = struct.unpack('>HHH', buffer[:6])
        if magic != 0x5050 or total != length + 6:
            raise ValueError(f'bad header {buffer[:6].hex()}')
        if len(buffer) < total:
            break
        payloads.append(buffer[6:total])
        buffer = buffer[total:]
    return payloads, buffer


# --- The sign-in and the settings, over HTTPS.

def client():
    return (root / 'address').read_text().strip()


def config():
    routes = '' if setting('full') else (
        '<split-tunnel-info><addr ip="10.99.0.0" mask="255.255.255.0"/><addr ip="198.51.100.7" mask="255.255.255.255"/></split-tunnel-info>')
    return f'''<?xml version='1.0' encoding='utf-8'?>
<sslvpn-tunnel ver='2' dtls='{int(setting('dtls'))}' patch='1'>
<dtls-config heartbeat-interval='10' heartbeat-fail-count='10' heartbeat-idle-timeout='10' client-hello-timeout='10'/>
<tunnel-method value='ppp'/><tunnel-method value='tun'/>
<fos platform='TEST' major='7' minor='04' patch='8' build='0000' branch='0000'/>
<auth-ses check-src-ip='1' tun-connect-without-reauth='{int(not setting('no-reconnect'))}' tun-user-ses-timeout='30'/>
<client-config save-password='off' keep-alive='off' auto-connect='off'/>
<ipv4><dns ip='{NAMES}'/><dns domain='corp.example'/>
<split-dns domains='corp.example' dnsserver1='{NAMES}'/>
<assigned-addr ipv4='{client()}'/>{routes}</ipv4>
<idle-timeout val='300'/><auth-timeout val='28800'/></sslvpn-tunnel>'''.encode()


def sign_in(form):
    """The status, the body and whether a session begins."""
    if 'reqid' in form:
        challenge = challenges.pop(form['reqid'], None)
        code = form.get('code', '')
        good = (challenge is not None and all(form.get(key) == value for key, value in challenge.items())
                and (root / 'code').read_text().strip() == code and code not in used_codes)
        used_codes.add(code)
        log(f'sign-in {form.get("username")} code {"accepted" if good else "refused"}')
        return (200, b'ret=1,redir=/remote/hostcheck_install?auth_type=1', True) if good else (405, b'', False)
    good = form.get('credential') == password and form.get('username') in ('alice', 'bob') and form.get('realm') == ''
    log(f'sign-in {form.get("username")} password {"accepted" if good else "refused"}')
    if not good:
        return 405, b'', False
    if form['username'] == 'alice':
        return 200, b'ret=1,redir=/remote/hostcheck_install?auth_type=1', True
    # bob has a token.
    values = dict(username='bob', polid='1-1-11111111', grp='vpn', portal='full-access', magic='1-22222222')
    request = str(secrets.randbelow(10 ** 8))
    challenges[request] = values
    fields = ','.join(f'{key}={value}' for key, value in values.items() if key != 'username')
    return 200, f'ret=2,reqid={request},{fields},tokeninfo=,chal_msg=Please enter your token code'.encode(), False


def session_of(cookie, peer):
    session = sessions.get(cookie)
    return session if session and session['peer'] == peer else None


def answer(stream, status, body=b'', headers=()):
    lines = [f'HTTP/1.1 {status} {http.client.responses[status]}', f'Content-Length: {len(body)}', 'Content-Type: text/html', *headers]
    stream.sendall('\r\n'.join(lines).encode() + b'\r\n\r\n' + body)


def serve(plain, peer):
    try:
        stream = tls.wrap_socket(plain, server_side=True)
    except (OSError, ssl.SSLError) as error:
        log(f'TLS with {peer} failed: {error}')
        return
    buffer = b''
    try:
        while True:
            while b'\r\n\r\n' not in buffer:
                data = stream.recv(65536)
                if not data:
                    return
                buffer += data
            head, buffer = buffer.split(b'\r\n\r\n', 1)
            request, *lines = head.decode('latin-1').split('\r\n')
            method, target, _ = request.split(' ')
            headers = {key.strip().lower(): value.strip() for key, value in (line.split(':', 1) for line in lines)}
            while len(buffer) < int(headers.get('content-length', 0)):
                buffer += stream.recv(65536)
            length = int(headers.get('content-length', 0))
            body, buffer = buffer[:length], buffer[length:]
            cookies = dict(part.strip().split('=', 1) for part in headers.get('cookie', '').split(';') if '=' in part)
            cookie = cookies.get('SVPNCOOKIE', '')
            session = session_of(cookie, peer)
            path = target.split('?')[0]
            log(f'{peer} {method} {path} session {"yes" if session else "no"}')
            if path == '/':
                # What FortiOS 7.4 answers, after openconnect's own comment.
                answer(stream, 200, b'<html><script type="text/javascript">\nif (window!=top) top.location=window.location;top.location="/remote/login";\n</script></html>')
            elif path == '/remote/login':
                answer(stream, 200, b'<html>sign in</html>')
            elif path == '/remote/logincheck' and method == 'POST':
                status, text, begins = sign_in({key: value[0] for key, value in urllib.parse.parse_qs(body.decode(), keep_blank_values=True).items()
                                                if value[0] or key in ('realm',)})
                extra = []
                if begins:
                    cookie = secrets.token_urlsafe(48)
                    sessions[cookie] = dict(peer=peer)
                    extra = [f'Set-Cookie: SVPNCOOKIE={cookie}; path=/; secure; httponly']
                answer(stream, status, text, extra)
            elif session is None:
                answer(stream, 403)
            elif path in ('/remote/index', '/remote/fortisslvpn'):
                answer(stream, 200, b'<html></html>')
            elif path == '/remote/fortisslvpn_xml':
                answer(stream, 200, config())
            elif path == '/remote/logout':
                sessions.pop(cookie, None)
                answer(stream, 200, b'', ['Set-Cookie: SVPNCOOKIE=; path=/; expires=Sat, 1 Jan 2000 00:00:00 GMT'])
            elif path == '/remote/sslvpn-tunnel':
                if session.get('used') and setting('no-reconnect'):
                    answer(stream, 403)
                    continue
                session['used'] = True
                tunnel_tls(stream, buffer)
                return
            else:
                answer(stream, 404)
    except (OSError, ssl.SSLError, ValueError) as error:
        log(f'{peer} ended: {error!r}')
    finally:
        stream.close()


def tunnel_tls(stream, buffer):
    log('tunnel over TLS begins')
    (root / 'tunnels').open('a').write('tls\n')
    pppd = Pppd(f'{time.time():.0f}-tls')
    (root / 'cut').unlink(missing_ok=True)
    stream.setblocking(False)
    pending = b''
    why = 'the client closed'
    try:
        while True:
            if setting('cut'):
                (root / 'cut').unlink()
                why = 'cut'
                break
            readable, _, _ = select.select([stream, pppd.socket], [stream] if pending else [], [], 0 if stream.pending() else 0.2)
            if stream in readable or stream.pending():
                try:
                    data = stream.recv(65536)
                    if not data:
                        break
                    payloads, buffer = unframe(buffer + data)
                    for payload in payloads:
                        pppd.write(payload)
                except (ssl.SSLWantReadError, ssl.SSLWantWriteError):
                    pass
            if pppd.socket in readable:
                payloads = pppd.read()
                if payloads is None:
                    why = 'pppd ended'
                    break
                pending += b''.join(frame(payload) for payload in payloads)
            while pending:
                try:
                    pending = pending[stream.send(pending[:16384]):]
                except (ssl.SSLWantReadError, ssl.SSLWantWriteError):
                    break
    finally:
        log(f'tunnel over TLS ends: {why}')
        pppd.close()


# --- The same tunnel over DTLS. The first record has the cookie.

HELLO, REPLY = b'GFtype\0clthello\0SVPNCOOKIE\0', b'GFtype\0svrhello\0handshake\0'


def serve_dtls():
    context = SSL.Context(SSL.DTLS_SERVER_METHOD)
    context.use_certificate_chain_file(str(root / 'server.crt'))
    context.use_privatekey_file(str(root / 'server.key'))
    listener = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    listener.bind(('0.0.0.0', PORT))
    peers = {}
    while True:
        data, peer = listener.recvfrom(65536)
        if not setting('dtls'):
            continue
        # A new hello of the same peer is a new connection.
        if peer not in peers or not peers[peer].is_alive():
            peers[peer] = DtlsPeer(context, listener, peer)
            peers[peer].start()
        peers[peer].inbox.send(data)


class DtlsPeer(threading.Thread):
    def __init__(self, context, listener, peer):
        super().__init__(daemon=True)
        self.listener, self.peer = listener, peer
        self.inbox, self.packets = socket.socketpair(socket.AF_UNIX, socket.SOCK_DGRAM)
        self.connection = SSL.Connection(context, None)
        self.connection.set_accept_state()
        self.connection.set_ciphertext_mtu(1400)

    def flush(self):
        while True:
            try:
                data = self.connection.bio_read(65536)
            except SSL.WantReadError:
                return
            # Several records can come at once, each with 13 bytes of header, the last two its length.
            while data:
                size = 13 + int.from_bytes(data[11:13], 'big')
                self.listener.sendto(data[:size], self.peer)
                data = data[size:]

    def run(self):
        pppd, is_up, why = None, False, 'idle'
        try:
            last = time.time()
            while time.time() - last < 60:
                if setting('cut-dtls'):
                    why = 'cut'
                    # Silence, as when a firewall drops it.
                    return
                readable, _, _ = select.select([self.packets] + ([pppd.socket] if pppd else []), [], [], 0.2)
                if self.packets in readable:
                    last = time.time()
                    self.connection.bio_write(self.packets.recv(65536))
                    try:
                        if not is_up:
                            self.connection.do_handshake()
                            is_up = True
                            log(f'DTLS with {self.peer}: {self.connection.get_protocol_version_name()} {self.connection.get_cipher_name()}')
                        while True:
                            data = self.connection.recv(65536)
                            if data[2:].startswith(HELLO):
                                cookie = data[2 + len(HELLO):].rstrip(b'\0').decode()
                                good = len(data) == int.from_bytes(data[:2], 'big') and session_of(cookie, self.peer[0]) is not None
                                body = REPLY + (b'ok\0' if good else b'fail\0')
                                self.connection.send(struct.pack('>H', len(body) + 2) + body)
                                if not good:
                                    why = 'no session'
                                    self.flush()
                                    return
                                if not pppd:
                                    log('tunnel over DTLS begins')
                                    (root / 'tunnels').open('a').write('dtls\n')
                                    pppd = Pppd(f'{time.time():.0f}-dtls')
                            elif pppd:
                                for payload in unframe(data)[0]:
                                    pppd.write(payload)
                    except SSL.WantReadError:
                        pass
                    except SSL.ZeroReturnError:
                        why = 'the client closed'
                        return
                if pppd and pppd.socket in readable:
                    payloads = pppd.read()
                    if payloads is None:
                        why = 'pppd ended'
                        return
                    for payload in payloads:
                        self.connection.send(frame(payload))
                self.flush()
        except Exception as error:
            why = repr(error)
        finally:
            log(f'DTLS with {self.peer} ends: {why}')
            if pppd:
                pppd.close()


# --- Switches for the proof, outside the tunnel: /on/NAME, /off/NAME, /address/ADDRESS, /code/CODE, and /log.

def serve_switches():
    listener = socket.create_server(('0.0.0.0', PORT + 1))
    while True:
        connection, _ = listener.accept()
        try:
            connection.settimeout(5)
            _, action, *value = connection.recv(4096).split(b' ')[1].decode().split('/')
            body = b''
            if action == 'log':
                body = (root / 'server.log').read_bytes()
            elif action == 'on' and value[0] in SWITCHES:
                (root / value[0]).touch()
            elif action == 'off' and value[0] in SWITCHES:
                (root / value[0]).unlink(missing_ok=True)
            elif action in ('address', 'code'):
                (root / action).write_text(value[0])
            connection.sendall(b'HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: %d\r\n\r\n' % len(body) + body)
        except (OSError, IndexError, ValueError) as error:
            log(f'switches: {error!r}')
        finally:
            connection.close()


# --- What is behind the tunnel: a page that says who asked, and one name.

def serve_page():
    token = (root / 'token').read_text().strip()
    listener = socket.create_server((NAMES, 18080))
    while True:
        connection, peer = listener.accept()
        try:
            connection.settimeout(5)
            request = connection.recv(4096)
            size = 8 * 1024 * 1024 if b'GET /large' in request else 0
            body = f'token={token};source={peer[0]}'.encode() + b'x' * size
            connection.sendall(b'HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: %d\r\n\r\n' % len(body) + body)
            (root / 'requests').open('a').write(f'{peer[0]}\n')
        except OSError as error:
            log(f'page: {error}')
        finally:
            connection.close()


def serve_names():
    listener = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    listener.bind((NAMES, 53))
    while True:
        try:
            query, peer = listener.recvfrom(512)
            labels, at = [], 12
            while query[at]:
                labels.append(query[at + 1:at + 1 + query[at]].decode())
                at += 1 + query[at]
            name, kind = '.'.join(labels).lower(), query[at + 1:at + 5]
            (root / 'names').open('a').write(f'{name}\n')
            found = name == 'intranet.corp.example' and kind == b'\0\1\0\1'
            head = query[:2] + (b'\x85\x80' if name.endswith('corp.example') else b'\x85\x83') + b'\0\1' + (b'\0\1' if found else b'\0\0') + b'\0\0\0\0'
            listener.sendto(head + query[12:at + 5] + (b'\xc0\x0c' + kind + b'\0\0\0\x3c\0\4' + socket.inet_aton('10.99.0.1') if found else b''), peer)
        except (OSError, IndexError, UnicodeDecodeError) as error:
            log(f'names: {error!r}')


tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
tls.load_cert_chain(root / 'server.crt', root / 'server.key')
for work in serve_dtls, serve_switches, serve_page, serve_names:
    threading.Thread(target=work, daemon=True).start()
listener = socket.create_server(('0.0.0.0', PORT))
log('ready')
(root / 'ready').touch()
while True:
    connection, address = listener.accept()
    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    threading.Thread(target=serve, args=(connection, address[0]), daemon=True).start()
