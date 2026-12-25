"""A server for passtunnel-connect.exe that behaves as badly as it is told to: docs/WINDOWS_CONNECT_PROGRAM.md, "Tests".

    python3 server.py CERTIFICATE KEY PORT LOG

The case is in the request itself: for a sign-in it is the path (`user_group`), for a tunnel the start of the cookie. What arrives goes to the log.
"""
import base64, hashlib, hmac, os, re, socket, ssl, subprocess, sys, threading, time

PASSWORD, CODE = "example-password", "135790"
COOKIE = "session-0123456789abcdef"
log_file, log_lock = open(sys.argv[4], "w", buffering=1), threading.Lock()
steps, tunnels = {}, {}


def log(text):
    with log_lock:
        log_file.write(text + "\n")


def form(fields, message="Please sign in.", extra="", auth="main", before=""):
    return (f'<?xml version="1.0" encoding="UTF-8"?><config-auth client="vpn" type="auth-request">{before}<auth id="{auth}">'
            f"<message>{message}</message>{extra}<form>{fields}</form></auth></config-auth>")


USER = '<input type="text" name="username" label="Username:"/>'
PASS = '<input type="password" name="password" label="Password:"/>'
SECOND = '<input type="password" name="secondary_password" label="Second password:"/>'
ANSWER = '<input type="password" name="answer" label="Response:"/>'
GROUPS = '<select name="group_list" label="GROUP:"><option value="eng">Engineering</option><option value="ops">Operations</option><option value="opt">Optics</option></select>'
DONE = '<?xml version="1.0"?><config-auth client="vpn" type="complete"><auth id="success"><message>ok</message></auth></config-auth>'


def values(body):
    return dict(re.findall(r"<(username|password|secondary_password|answer|group-select)>([^<]*)</", body))


def sign_in(name, step, body):
    """The answer for a step: XML, or bytes that go out as they are, or a function that gets the connection."""
    given = values(body)
    right = given.get("password") == PASSWORD
    first = form(USER + PASS)
    again = form(PASS, "Login failed.\nPlease enter your password.")
    simple = {
        "error": form(USER + PASS, extra='<error id="1" param1="" param2="">Login denied. Go to %s</error>'),
        "username-again": form(USER + PASS, "Hello again."),
        "same-again": form(PASS, "Password for the second time"),
        "new-password": form('<input type="password" name="new_password" label="New password:"/>', "Your password is too old."),
        "other-question": form('<input type="text" name="colour" label="Your colour?"/>', "One more thing."),
        "empty": form("", "Nothing to do."),
    }
    if name == "simple":
        return first if step == 0 else DONE if right and given.get("username") == "alice" else again
    if name in ("separate", "wrong-code", "two-codes"):
        if step == 0:
            return form(USER, "Who are you?")
        if step == 1:
            return form(PASS, "Please enter your password.")
        if step == 2:
            return form(PASS, "Please enter your one-time code.") if right else again
        if step == 3 and name == "two-codes":
            return form(ANSWER, "And the next one.", auth="challenge")
        return again if name == "wrong-code" else DONE if CODE in given.values() else again
    if name == "same-form":
        return form(USER + PASS + SECOND) if step == 0 else DONE if right and given.get("secondary_password") == CODE else again
    if name == "echo":
        return first if step == 0 else form(ANSWER, f"You said {PASSWORD}.\u202e\u0007 \U0001f600 \"\\ &lt;b&gt;", auth="challenge") if step == 1 else \
            form(ANSWER, f"Not {CODE}", extra=f'<error id="1">Wrong: {CODE} {PASSWORD}</error>', auth="challenge")
    if name in ("same-again", "wrong-password"):
        return first if step == 0 else again if name == "wrong-password" else form(PASS, "Please sign in.")
    if name in simple:
        return first if step == 0 and name != "empty" else simple[name]
    if name == "endless":
        return form(ANSWER if step else USER + PASS, f"Step {step}", auth="challenge" if step else "main")
    if name == "groups":
        return form(GROUPS + USER + PASS) if step < 2 else DONE if right and given.get("group-select") == "ops" else again
    if name == "many-groups":
        return form('<select name="group_list" label="GROUP:">' + "".join(f'<option value="g{i}">{"x" * 300}{i}</option>' for i in range(5000)) + "</select>" + PASS)
    if name == "single-sign-on":
        return form('<input type="sso" name="sso-token" label="SSO"/>', extra="<sso-v2-login>https://sso.example.com/</sso-v2-login><sso-v2-login-final>https://vpn.example.com/done</sso-v2-login-final>"
                    "<sso-v2-token-cookie-name>acSamlv2Token</sso-v2-token-cookie-name><sso-v2-error-cookie-name>acSamlv2Error</sso-v2-error-cookie-name>")
    if name == "client-certificate":
        return '<?xml version="1.0"?><config-auth client="vpn" type="auth-request"><client-cert-request/></config-auth>'
    if name == "certificate-failure":
        return '<?xml version="1.0"?><config-auth client="vpn" type="auth-request"><auth id="main"><error id="1">Certificate Validation Failure</error></auth></config-auth>'
    if name == "no-access":
        return '<?xml version="1.0"?><config-auth client="vpn" type="auth-request"><auth id="main"><error id="1">No access for you.</error></auth></config-auth>'
    if name == "host-scan":
        return form(USER + PASS, before="<host-scan><host-scan-ticket>1</host-scan-ticket><host-scan-token>2</host-scan-token><host-scan-base-uri>/CACHE/base</host-scan-base-uri>"
                    "<host-scan-wait-uri>/+CSCOE+/wait.html</host-scan-wait-uri></host-scan>")
    if name == "not-xml":
        return "<html><body><h1>It works!"
    if name == "nested":
        return "<a>" * 200000
    if name == "bomb":
        lines = "".join(f'<!ENTITY a{i} "{f"&a{i - 1};" * 10}">' for i in range(1, 10))
        return f'<?xml version="1.0"?><!DOCTYPE x [<!ENTITY a0 "aaaaaaaaaa">{lines}]><config-auth client="vpn" type="auth-request"><auth id="main"><message>&a9;</message><form>{PASS}</form></auth></config-auth>'
    if name == "external":
        return f'<?xml version="1.0"?><!DOCTYPE x [<!ENTITY a SYSTEM "file:///etc/passwd">]>' + form(USER + PASS, "&a;")[38:]
    if name == "not-utf8":
        return b"HTTP/1.1 200 OK\r\nContent-Length: 60\r\n\r\n" + b"<config-auth><auth id=\"\xff\xfe\"><message>\xc3\x28</message>".ljust(60)
    if name == "long-message":
        return form(ANSWER, "a\u00e4" * 100000, auth="challenge")
    if name == "status-500":
        return b"HTTP/1.1 500 Internal Error\r\nContent-Length: 0\r\n\r\n"
    if name == "negotiate":
        return b"HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Negotiate\r\nWWW-Authenticate: NTLM\r\nWWW-Authenticate: Basic realm=\"x\"\r\nContent-Length: 0\r\n\r\n"
    if name == "other-host":
        return b"HTTP/1.1 302 Found\r\nLocation: https://elsewhere.example.com/\r\nContent-Length: 0\r\n\r\n"
    if name == "other-port":
        return f"HTTP/1.1 302 Found\r\nLocation: https://{HOST}:1/\r\nContent-Length: 0\r\n\r\n".encode()
    if name == "not-encrypted":
        return f"HTTP/1.1 302 Found\r\nLocation: http://{HOST}/\r\nContent-Length: 0\r\n\r\n".encode()
    if name == "circle":
        return b"HTTP/1.1 302 Found\r\nLocation: /circle\r\nContent-Length: 0\r\n\r\n"
    if name == "garbage":
        return b"\x00\x01\x02\xff" * 5000
    if name == "negative-length":
        return b"HTTP/1.1 200 OK\r\nContent-Length: -5\r\n\r\nabc"
    if name == "large":
        return lambda c: (c.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2000000000\r\n\r\n"), send_forever(c, b"<a>" * 5000))
    if name == "endless-chunks":
        return lambda c: (c.sendall(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"), send_forever(c, b"4000\r\n" + b" " * 0x4000 + b"\r\n"))
    if name == "endless-headers":
        return lambda c: (c.sendall(b"HTTP/1.1 200 OK\r\n"), send_forever(c, b"X-A: " + b"b" * 1000 + b"\r\n"))
    if name == "endless-line":
        return lambda c: send_forever(c, b"HTTP/1.1 200 " + b"b" * 10000)
    if name == "drip":
        return lambda c: send_forever(c, b"X", 0.5)
    if name == "silent":
        return lambda c: time.sleep(120)
    if name.startswith("cookie-"):
        return first if step == 0 else DONE
    return b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"


COOKIES = {"cookie-none": None, "cookie-short": "abc", "cookie-long": "a" * 5000, "cookie-quote": 'abcdefgh"ij', "cookie-blank": "abcdef gh ij"}


def send_forever(connection, data, pause=0):
    while True:
        connection.sendall(data)
        if pause:
            time.sleep(pause)


BASE = [("X-CSTP-Version", "1"), ("X-CSTP-MTU", "1400"), ("X-CSTP-DPD", "30"), ("X-CSTP-Keepalive", "0")]
IPV4 = [("X-CSTP-Address", "10.211.0.9"), ("X-CSTP-Netmask", "255.255.255.0")]


def settings(name, count):
    """The headers of a tunnel, for the first and for every later connection."""
    if name == "no-address":
        return BASE
    if name == "address-6":
        return BASE + [("X-CSTP-Address-IP6", "fd00::1/64")]
    if name == "address-loop":
        return BASE + [("X-CSTP-Address", "127.0.0.1")]
    if name == "address-odd":
        return BASE + [("X-CSTP-Address", "10.1")]
    if name == "many-routes":
        return BASE + IPV4 + [("X-CSTP-Split-Include", f"10.{i >> 8}.{i & 255}.0/255.255.255.0") for i in range(1025)]
    if name == "most-routes":
        return BASE + IPV4 + [("X-CSTP-Split-Include", f"10.{i >> 8}.{i & 255}.0/255.255.255.0") for i in range(1024)]
    if name == "many-names":
        return BASE + IPV4 + [("X-CSTP-Split-DNS", f"n{i}.example.com") for i in range(257)]
    if name == "small-mtu":
        return IPV4 + [("X-CSTP-MTU", "100")]
    if name == "large-mtu":
        return IPV4 + [("X-CSTP-MTU", "60000")]
    if name == "strange":
        return BASE + IPV4 + [
            ("X-CSTP-Split-Include", "10.212.0.0/255.255.0.0"), ("X-CSTP-Split-Include", "10.212.7.7/255.255.0.0"), ("X-CSTP-Split-Include", "10.1.2.3"),
            ("X-CSTP-Split-Include", "10.0.0.0/255.0.255.0"), ("X-CSTP-Split-Include", "'; reboot"), ("X-CSTP-Split-Include-IP6", "fd42:212::/48"),
            ("X-CSTP-Split-Exclude", "0.0.0.0/0.0.0.0"), ("X-CSTP-Split-Exclude", "10.212.99.0/255.255.255.0"),
            ("X-CSTP-DNS", "10.212.0.53"), ("X-CSTP-DNS", "10.212.0.53"), ("X-CSTP-DNS", "0.0.0.0"), ("X-CSTP-Default-Domain", "Corp.Example.com other.example.com. -bad"),
            ("X-CSTP-Split-DNS", "corp.example.com"), ("X-CSTP-Split-DNS", "*.Corp.Example.com,.lab.example.com"), ("X-CSTP-Split-DNS", "a..b"),
            ("X-CSTP-Banner", "Welcome%0a%E2%80%AEto 100% %00 Acme"), ("X-CSTP-Session-Timeout-Remaining", "3600"), ("X-CSTP-Idle-Timeout", "1800"),
            ("X-CSTP-Tunnel-All-DNS", "false")]
    if name == "other-settings" and count:
        return BASE + IPV4 + [("X-CSTP-Split-Include", "10.213.0.0/255.255.0.0")]
    if name == "other-address" and count:
        return BASE + [("X-CSTP-Address", "10.211.0.10"), ("X-CSTP-Netmask", "255.255.255.0")]
    if name == "idle-limit":
        return BASE + IPV4 + [("X-CSTP-Idle-Timeout", "8")]
    if name == "session-limit":
        return BASE + IPV4 + [("X-CSTP-Session-Timeout-Remaining", "5")]
    if name == "endless-banner":
        return BASE + IPV4 + [("X-CSTP-Banner", "%41" * 20000)]
    return BASE + IPV4 + [("X-CSTP-Split-Include", "10.212.0.0/255.255.0.0")]


def packet(kind, data=b""):
    return b"STF\x01" + len(data).to_bytes(2, "big") + bytes([kind, 0]) + data


def tunnel(connection, cookie):
    name = cookie.split(".")[0]
    count = tunnels.get(cookie, 0)
    tunnels[cookie] = count + 1
    log(f"tunnel {name} {count}")
    if name == "refused" or (name == "refused-later" and count):
        return connection.sendall(b"HTTP/1.1 401 Unauthorized\r\n\r\n")
    if name == "unavailable":
        return connection.sendall(b"HTTP/1.1 503 Service Unavailable\r\nX-Reason: No free address\r\n\r\n")
    if name == "no-reason":
        return connection.sendall(b"HTTP/1.1 503 Service Unavailable\r\n\r\n")
    if name == "silent":
        return time.sleep(120)
    if name == "endless-headers":
        connection.sendall(b"HTTP/1.1 200 CONNECTED\r\n")
        return send_forever(connection, b"X-CSTP-Split-Include: 10.1.2.3/255.255.255.255\r\n" * 200)
    if name == "never-back" and count:
        return
    lines = "".join(f"{key}: {value}\r\n" for key, value in settings(name, count))
    connection.sendall(f"HTTP/1.1 200 CONNECTED\r\n{lines}\r\n".encode("utf-8", "surrogateescape"))
    connection.settimeout(1)
    start, buffer = time.monotonic(), b""
    while True:
        age = time.monotonic() - start
        if not count and age > 2 and name in ("resume", "other-settings", "other-address", "refused-later", "never-back"):
            log(f"cut {name}")
            return
        if age > 2 and name == "ends":
            return connection.sendall(packet(5, b"\xb0Your\x07 session \"is\" over"))
        if age > 2 and name == "terminates":
            return connection.sendall(packet(9))
        if age > 6 and name == "session-limit" or age > 10 and name == "idle-limit":
            return connection.sendall(packet(5, b"\xb0"))
        if age > 2 and name == "wrong-length":
            return connection.sendall(b"STF\x01\xff\xff\x00\x00" + b"a" * 20000)
        if age > 2 and name == "no-packets":
            return connection.sendall(b"\x00" * 5000)
        if age > 2 and name == "odd-packets":
            for kind in (0, 3, 4, 7, 8) * 200:
                connection.sendall(packet(kind, bytes([kind]) * 40) + packet(kind))
            name = "odd-packets-done"
        try:
            data = connection.recv(65536)
        except TimeoutError:
            continue
        if not data:
            return log(f"closed {name}")
        buffer += data
        while len(buffer) >= 8 and len(buffer) >= 8 + int.from_bytes(buffer[4:6], "big"):
            length = int.from_bytes(buffer[4:6], "big")
            kind, data, buffer = buffer[6], buffer[8:8 + length], buffer[8 + length:]
            if kind == 3 and name != "gone-silent":
                connection.sendall(packet(4, data))
            if kind == 5:
                log(f"goodbye {name}")


def control(name):
    """What the tests ask for: the log, the present one-time code, and what happens to the servers of ocserv.sh."""
    work = os.environ.get("CONNECT_TEST")
    if name == "log":
        return open(sys.argv[4], "rb").read()
    if name == "code":
        digest = hmac.new(b"12345678901234567890", int(time.time() / 30).to_bytes(8, "big"), hashlib.sha1).digest()
        start = digest[-1] & 15
        return f"{(int.from_bytes(digest[start:start + 4], 'big') & 0x7fffffff) % 1000000:06d}".encode()
    what = name.split("/")
    if not work or what[0] != "do" or not re.fullmatch("[a-z]+", what[-1]):
        return None
    drop = ["INPUT", "-p", "udp", "--dport", "4431", "-j", "DROP"]
    # Each connection has a worker of its own. Killed, it closes the connection without a word, and the main process still knows the cookie.
    cut = f"for p in $(pgrep -P $(cat {work}/{what[-1]}.pid)); do grep -q ocserv-worker /proc/$p/cmdline && kill -9 $p; done; true"
    commands = {"cut": ["sh", "-c", cut], "stop": ["sh", "-c", f"kill -9 $(cat {work}/{what[-1]}.pid); pkill -9 -f {work}/{what[-1]}.conf; true"],
                "kick": ["occtl", "-s", f"{work}/{what[-1]}.occtl", "disconnect", "user", "alice"], "users": ["occtl", "-j", "-s", f"{work}/{what[-1]}.occtl", "show", "users"],
                "silence": ["iptables", "-I"] + drop, "sound": ["iptables", "-D"] + drop}
    result = subprocess.run(commands[what[1]], capture_output=True)
    return result.stdout + result.stderr


def page(listener):
    """What the tunnel leads to: it says who asks, or gives 20 MB."""
    while True:
        connection, peer = listener.accept()
        with connection:
            try:
                connection.settimeout(20)
                request = connection.recv(4096)
                body = b"x" * 20_000_000 if b"/large" in request else f"source={peer[0]}".encode()
                connection.sendall(b"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: " + str(len(body)).encode() + b"\r\n\r\n" + body)
            except OSError:
                pass


def serve(raw, context):
    try:
        raw.settimeout(130)
        connection = context.wrap_socket(raw, server_side=True)
        file = connection.makefile("rb")
        while True:
            request = file.readline(65536).decode("latin-1").split()
            if len(request) < 2:
                return
            headers = {}
            while (line := file.readline(65536).decode("latin-1").strip()):
                key, _, value = line.partition(":")
                headers[key.lower()] = value.strip()
            body = file.read(int(headers.get("content-length", 0))).decode("utf-8", "replace")
            if request[0] == "CONNECT":
                return tunnel(connection, dict(part.strip().partition("=")[::2] for part in headers.get("cookie", "").split(";")).get("webvpn", ""))
            name = request[1].strip("/")
            # Without the XML of our program this is openconnect's second try, in the old form.
            step = 0 if 'type="init"' in body or request[0] == "GET" else steps.get(name, 0)
            if 'type="init"' in body and "<group-select>" in body:
                step = 1
            if request[0] == "GET" and (known := control(name)) is not None:
                connection.sendall(b"HTTP/1.1 200 OK\r\n\r\n" + known)
                return
            steps[name] = step + 1
            log(f"{request[0]} {name} {step}{' password' if PASSWORD in body else ''}{' code' if CODE in body else ''}{' authorization' if 'authorization' in headers else ''}")
            answer = sign_in(name, step, body)
            if callable(answer):
                return answer(connection)
            if isinstance(answer, str):
                data, cookie = answer.encode("utf-8", "surrogateescape"), COOKIES.get(name, COOKIE)
                extra = f"Set-Cookie: webvpn={cookie}; path=/; Secure\r\n" if answer is DONE and cookie else ""
                answer = f"HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: {len(data)}\r\n{extra}\r\n".encode() + data
            connection.sendall(answer)
    except (OSError, ValueError):
        pass
    finally:
        raw.close()


HOST = "vpn.example.com"
if __name__ == "__main__":
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(sys.argv[1], sys.argv[2])
    listener = socket.create_server(("", int(sys.argv[3])), backlog=50)
    if os.environ.get("CONNECT_TEST"):
        threading.Thread(target=page, args=(socket.create_server(("10.212.0.80", 80)),), daemon=True).start()
    log("ready")
    while True:
        threading.Thread(target=serve, args=(listener.accept()[0], context), daemon=True).start()
