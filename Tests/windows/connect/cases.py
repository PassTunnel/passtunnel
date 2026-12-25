"""Runs passtunnel-connect.exe against server.py and checks every line it says: docs/WINDOWS_CONNECT_PROGRAM.md, "Tests".

    python3 cases.py signin|tunnel|ocserv|ocserv-unknown PROGRAM ADDRESS PORT PIN [ADAPTER [CASE...]]

vpn.example.com and other.example.com have to lead to ADDRESS. The two with ocserv are sign-ins at the servers of ocserv.sh, before and after its CA is known to
Windows. It ends with 1 if a case failed.
"""
import json, os, socket, ssl, subprocess, sys, threading, time

mode, program, address, port, pin = sys.argv[1:6]
adapter = sys.argv[6] if len(sys.argv) > 6 else "none"
only = sys.argv[7:]
PASSWORD, CODE, COOKIE = "example-password", "135790", "session-0123456789abcdef"
NEVER = object()  # a field that must not be there
failed = []


def server_log(what="log"):
    context = ssl._create_unverified_context()
    with context.wrap_socket(socket.create_connection((address, int(port)), 10)) as connection:
        connection.sendall(f"GET /{what} HTTP/1.1\r\n\r\n".encode())
        data = b""
        while (piece := connection.recv(65536)):
            data += piece
    return data.decode().split("\r\n\r\n", 1)[1].splitlines()


class Run:
    def __init__(self, text, arguments=None):
        self.start, self.events, self.logs, self.problems, self.times = time.monotonic(), [], [], [], {}
        self.process = subprocess.Popen([program] + (["tunnel" if mode == "tunnel" else "signin"] if arguments is None else arguments), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.changed = threading.Condition()
        self.reader.start()
        self.write(text)

    def write(self, text):
        try:
            self.process.stdin.write(text if isinstance(text, bytes) else text.encode())
            self.process.stdin.flush()
        except OSError:
            pass

    def close(self):
        try:
            self.process.stdin.close()
        except OSError:
            pass

    def read(self):
        for line in self.process.stdout:
            try:
                if len(line) > 128 * 1024 or not line.endswith(b"\n") or b"\r" in line:
                    raise ValueError("not a line")
                value = json.loads(line.decode("ascii"))
                assert isinstance(value, dict) and ("log" in value) != ("event" in value)
            except (ValueError, AssertionError) as error:
                self.problems.append(f"{error}: {line[:200]}")
                continue
            text = json.dumps({key: item for key, item in value.items() if key != "cookie"}, ensure_ascii=False)
            # Before the sign-in is over, the program cannot know the cookie, and the log says what the server sends.
            for secret in (PASSWORD, CODE) + ((COOKIE,) if mode == "tunnel" else ()):
                if secret in text:
                    self.problems.append(f"a secret in {text[:200]}")
            if any(ord(c) < 0x20 and c != "\n" or c in "\u202e\u200f\ufeff" for item in value.values() if isinstance(item, str) for c in item):
                self.problems.append(f"control characters in {text[:200]}")
            with self.changed:
                (self.events if "event" in value else self.logs).append(value)
                if "event" in value:
                    self.times.setdefault(value["event"], time.monotonic())
                self.changed.notify_all()

    def wait(self, name, seconds, count=1):
        with self.changed:
            return self.changed.wait_for(lambda: sum(e["event"] == name for e in self.events) >= count or self.over(), seconds) and not self.over()

    def over(self):
        return bool(self.events) and self.events[-1]["event"] in ("ended", "signed_in")

    def finish(self, seconds):
        try:
            code = self.process.wait(seconds)
        except subprocess.TimeoutExpired:
            self.problems.append(f"still there after {seconds} s")
            self.process.kill()
            code = self.process.wait()
        self.reader.join(5)
        self.took = time.monotonic() - self.start
        errors = self.process.stderr.read()
        if errors:
            self.problems.append(f"standard error: {errors[-3000:].decode(errors='replace')}")
        ends = [e for e in self.events if e["event"] in ("ended", "signed_in")]
        if not self.events or self.events[0]["event"] != "started" or len(ends) != 1 or self.events[-1] is not ends[0]:
            self.problems.append("not one start and one end")
            return {}
        last = ends[0]
        why = last.get("why", "requested")
        if code != {"requested": 0, "bad_input": 64, "internal": 70}.get(why, 1):
            self.problems.append(f"exit code {code}")
        if last["event"] == "ended":
            expected = ("password_sent", "code_sent") if mode != "tunnel" else ("logged_out",)
            if any(type(last.get(key)) is not bool for key in expected):
                self.problems.append("a field is missing")
        return last


def compare(run, found, expected):
    for key, value in expected.items():
        if value is NEVER:
            if key in found:
                run.problems.append(f"{key} is there")
        elif callable(value):
            if not value(found.get(key)):
                run.problems.append(f"{key} is {str(found.get(key))[:200]!r}")
        elif found.get(key) != value:
            run.problems.append(f"{key} is {str(found.get(key))[:200]!r}, not {str(value)[:200]!r}")


def report(name, run, last):
    short = {key: (value if len(str(value)) < 160 else str(value)[:160] + "...") for key, value in last.items() if key not in ("event", "cookie")}
    print(f"{'FAIL' if run.problems else 'PASS'} {name}: {last.get('event')} {json.dumps(short)} ({run.took:.1f} s)", flush=True)
    if run.problems:
        failed.append(name)
        for problem in run.problems:
            print(f"     {problem}")
        for line in run.logs[-15:]:
            print(f"     log: {line['log'][:200]}")


# Sign-in

def lines(name, **more):
    values = {"protocol": "anyconnect", "host": "vpn.example.com", "port": port, "user_group": name, "username": "alice", "password": PASSWORD, "pin": pin}
    values.update(more)
    return "".join(f"{key}={value}\n" for key, value in values.items() if value is not None) + "\n"


def sign_in(name, expected, title=None, answers=(CODE,), sent=None, limit=20, close_after=None, input=None, arguments=None, check=None, **more):
    """`sent` is how often the server has seen the password and the code."""
    title = title or name
    if only and title not in only:
        return
    before = len(server_log())
    run = Run(input if input is not None else lines(name, **more), arguments)
    if close_after is not None:
        time.sleep(close_after)
        closed = time.monotonic()
        run.close()
        last = run.finish(5)
        if time.monotonic() - closed > 1:
            run.problems.append(f"stopped after {time.monotonic() - closed:.1f} s")
    else:
        for i, answer in enumerate(answers):
            if not run.wait("question", limit, i + 1):
                break
            if answer is None:
                run.close()
            else:
                run.write(f"code={answer() if callable(answer) else answer}\n")
        last = run.finish(limit)
    compare(run, last, expected)
    if check:
        check(run)
    seen = server_log()[before:]
    if sent is not None:
        counts = (sum(" password" in line for line in seen), sum(" code" in line for line in seen))
        if counts != sent:
            run.problems.append(f"the server saw the password and the code {counts} times")
    if any("authorization" in line for line in seen):
        run.problems.append("HTTP's own sign-in was used")
    report(title, run, last)


def text_of(run, kind):
    return [e["text"] for e in run.events if e["event"] == "message" and e["kind"] == kind]


def questions(run):
    return [e["message"] for e in run.events if e["event"] == "question"]


def need(run, right, text):
    if not right:
        run.problems.append(text)


def sign_ins():
    done = {"event": "signed_in", "host": "vpn.example.com", "port": int(port), "address": address, "pin": pin, "cookie": COOKIE}
    ended = lambda why, **more: {"event": "ended", "why": why, **more}
    refused = lambda what, **more: ended("refused", what=what, **more)
    sign_in("simple", done, sent=(1, 0), check=lambda r: need(r, not questions(r), "a question"))
    sign_in("simple", refused("password", code_sent=False, message="Login failed.\nPlease enter your password."), "wrong password", password="wrong-password", sent=(0, 0))
    sign_in("simple", ended("more_answers_needed", field="Username:", password_sent=False), "no user name", username=None)
    sign_in("separate", done, sent=(1, 1), check=lambda r: need(r, questions(r) == ["Please enter your one-time code."], "another question"))
    sign_in("separate", refused("password", code_sent=False), "separate, wrong password", password="wrong-password", sent=(0, 0), check=lambda r: need(r, not questions(r), "a question"))
    sign_in("wrong-code", refused("code", password_sent=True, code_sent=True), sent=(1, 1))
    sign_in("two-codes", done, answers=(CODE, CODE), sent=(1, 2), check=lambda r: need(r, len(questions(r)) == 2, "not two questions"))
    sign_in("same-form", done, sent=(1, 1))
    sign_in("separate", ended("requested", password_sent=True, code_sent=False), "closed at the question", answers=(None,), sent=(1, 0))
    sign_in("same-again", refused("password", code_sent=False), sent=(1, 0))
    sign_in("wrong-password", refused("password", code_sent=False), "same field, a message", sent=(1, 0))
    sign_in("username-again", refused("password", message="Hello again."), sent=(1, 0))
    sign_in("error", refused("password", message=lambda m: m and m.startswith("Login denied.")), sent=(1, 0))
    sign_in("echo", refused("code", message="Wrong: [removed] [removed]"), check=lambda r: need(r, questions(r) == ["You said [removed]. \U0001f600 \"\\ b"], f"another question: {questions(r)}"))
    sign_in("new-password", ended("more_answers_needed", field="New password:"), sent=(1, 0))
    sign_in("other-question", ended("more_answers_needed", field="Your colour?"), sent=(1, 0))
    sign_in("empty", refused("none", message="Nothing to do."))
    sign_in("endless", ended("unexpected_answer", code_sent=True), answers=(CODE,) * 20)
    sign_in("groups", ended("group_needed", groups=["Engineering", "Operations", "Optics"], password_sent=False), "no group", sent=(0, 0))
    sign_in("groups", ended("group_unknown", groups=["Engineering", "Operations", "Optics"], password_sent=False), "unknown group", group="Sales", sent=(0, 0))
    sign_in("groups", ended("group_unknown"), "start that two groups have", group="op")
    sign_in("groups", done, "group by its name", group="operations", sent=(1, 0))
    sign_in("groups", done, "group by its start", group="Oper")
    sign_in("groups", done, "group by its value", group="ops")
    sign_in("many-groups", ended("group_needed", groups=lambda g: len(g) == 64 and all(len(name) == 255 for name in g)))
    sign_in("single-sign-on", ended("single_sign_on", password_sent=False))
    sign_in("client-certificate", ended("client_certificate", password_sent=False))
    sign_in("certificate-failure", ended("client_certificate", password_sent=False))
    sign_in("no-access", refused("none", message="No access for you."))
    sign_in("host-scan", ended("host_scan", password_sent=False), sent=(0, 0))
    sign_in("other-host", ended("redirected", host="elsewhere.example.com", port=443))
    sign_in("other-port", ended("redirected", host="vpn.example.com", port=1))
    sign_in("circle", {"event": "ended", "password_sent": False})
    for name in ("not-encrypted", "not-xml", "nested", "bomb", "not-utf8", "status-500", "negotiate", "negative-length", "missing",
                 "cookie-none", "cookie-short", "cookie-long", "cookie-quote", "cookie-blank"):
        sign_in(name, {"event": "ended", "why": lambda why: why in ("unexpected_answer", "refused", "no_connection", "client_certificate"), "cookie": NEVER})
    sign_in("external", {"event": lambda e: e == "ended"}, check=lambda r: need(r, "root:" not in str(r.events) + str(r.logs), "the file was read"))
    sign_in("long-message", {"event": "ended"}, check=lambda r: need(r, all(len(q) == 2048 for q in questions(r)), "too long"), answers=(None,))
    for name in ("large", "endless-chunks", "endless-headers", "endless-line"):
        sign_in(name, {"event": "ended", "password_sent": False}, limit=65)
    for name in ("silent", "drip", "garbage"):
        sign_in(name, ended("timeout", password_sent=False), limit=63)
    for name in ("silent", "endless-headers", "drip"):
        sign_in(name, ended("requested"), f"stopped at {name}", close_after=1.5)
    sign_in("simple", ended("certificate", problem="changed", pin=pin, password_sent=False), "another key", pin="pin-sha256:" + "A" * 43 + "=", sent=(0, 0))
    sign_in("simple", ended("no_connection"), "nobody there", port="9", limit=30)
    sign_in("simple", ended("host_not_found"), "no such host", host="nowhere.invalid", limit=30)
    bad = lambda field: {"event": "ended", "why": "bad_input", "field": field, "password_sent": False}
    text = lines("simple")
    sign_in("simple", bad(None), "wrong word", arguments=["sign-in"])
    sign_in("simple", bad(None), "no word", arguments=[])
    sign_in("simple", bad("host"), "host with an address in it", host="vpn.example.com/x")
    sign_in("simple", bad("host"), "host of numbers", host="0x7f.1")
    sign_in("simple", bad("user_group"), "path upwards", user_group="a/../b")
    sign_in("simple", bad("port"), "port", port="65536")
    sign_in("simple", bad("password"), "no password", password=None)
    sign_in("simple", bad("password"), "empty password", password="")
    sign_in("simple", bad("pin"), "start of a pin", pin="pin-sha256:AAAA")
    sign_in("simple", bad(None), "unknown line", colour="blue")
    sign_in("simple", bad(None), "line of the tunnel", adapter="x")
    sign_in("simple", bad("port"), "carriage returns", input=text.replace("\n", "\r\n").replace("anyconnect\r", "anyconnect").replace("com\r", "com"))
    sign_in("simple", bad("username"), "a line twice", input=text[:-1] + "username=bob\n\n")
    sign_in("simple", bad("username"), "not UTF-8", input=text.replace("alice", "al\udcffice").encode("utf-8", "surrogateescape"))
    sign_in("simple", bad("username"), "NUL", input=text.replace("alice", "al\0ice"))
    sign_in("simple", bad(None), "line without an end", input="password=" + "a" * 20000)
    sign_in("simple", bad("code"), "a code too early", input=text + f"code={CODE}\n", sent=(0, 0))
    sign_in("simple", {"event": "ended", "why": "requested", "password_sent": False}, "closed at once", input="", close_after=0)
    sign_in("simple", bad(None), "input that never ends", input="protocol=anyconnect\n", limit=12)
    sign_in("simple", done, "names of the user in UTF-8", input=text.replace("username=alice", "username=alice"))


def ocserv(name, expected, server, **more):
    sign_in(None, expected, name, port=str(server), **more)


def unknown_to_windows():
    problem = lambda what: {"event": "ended", "why": "certificate", "problem": what, "password_sent": False, "subject": "vpn.example.com", "issuer": "PassTunnel test CA (test only)"}
    ocserv("a CA that Windows does not know", {**problem("unknown_issuer"), "pin": pin, "error": "0x800b0109"}, 4431, pin=None)
    ocserv("the same with its key", {"event": "signed_in"}, 4431, pin=pin)


def known_to_windows():
    done = {"event": "signed_in", "address": address, "pin": pin, "cookie": lambda c: c and len(c) > 20}
    problem = lambda what: {"event": "ended", "why": "certificate", "problem": what, "password_sent": False, "pin": pin}
    refused = lambda what: {"event": "ended", "why": "refused", "what": what}
    code = lambda: server_log("code")[0]
    ocserv("password", {**done, "port": 4431}, 4431, pin=None)
    ocserv("host in capitals", done, 4431, pin=None, host="VPN.example.com")
    ocserv("a certificate for another name", {**problem("wrong_name"), "error": "0x800b010f"}, 4431, pin=None, host="other.example.com")
    ocserv("an address instead of the name", problem("wrong_name"), 4431, pin=None, host=address)
    ocserv("an expired certificate", {**problem("expired"), "error": "0x800b0101"}, 10444, pin=None)
    ocserv("another key than before", problem("changed"), 4431, pin="pin-sha256:" + "A" * 43 + "=")
    ocserv("wrong password", refused("password"), 4431, password="wrong")
    ocserv("unknown user", refused("password"), 4431, username="mallory")
    ocserv("password and code", done, 4432, username="bob1", answers=(code,))
    ocserv("wrong password before the code", {**refused("password"), "code_sent": False}, 4432, username="bob2", password="wrong", answers=(code,), check=lambda r: need(r, not questions(r), "a question"))
    ocserv("wrong code", {**refused("code"), "code_sent": True}, 4432, username="bob3", answers=("000000",))
    ocserv("closed at the question", {"event": "ended", "why": "requested", "code_sent": False}, 4432, username="bob4", answers=(None,))
    ocserv("no group", {"event": "ended", "why": "group_needed", "groups": lambda g: {"Engineering", "Operations"} <= set(g), "password_sent": False}, 4434)
    ocserv("unknown group", {"event": "ended", "why": "group_unknown", "password_sent": False}, 4434, group="Sales")
    ocserv("group by its name", done, 4434, group="engineering")


# Tunnel

runs = 0


def tunnel(name, expected, title=None, up=None, others=(), stop_after=None, close_after=None, seconds=30, goodbye=None, check=None, within=1.5, input=None, **more):
    """`stop_after` counts from `up`, `close_after` from the start. `others` are the events between `up` and the end; None if they do not matter."""
    global runs
    title = title or name
    if only and title not in only:
        return
    runs += 1
    before = len(server_log())
    values = {"protocol": "anyconnect", "host": "vpn.example.com", "port": port, "address": address, "pin": pin, "adapter": adapter, "udp": "no", "cookie": f"{name}.{runs}.{COOKIE}"}
    values.update(more)
    run = Run(input or "".join(f"{key}={value}\n" for key, value in values.items() if value is not None) + "\n")
    closed = None
    if stop_after is not None and not run.wait("up", 60):
        run.problems.append("not up")
    if stop_after is not None or close_after is not None:
        time.sleep(stop_after if stop_after is not None else close_after)
        closed = time.monotonic()
        run.close()
    last = run.finish(seconds if closed is None else 6)
    if closed and time.monotonic() - closed > within:
        run.problems.append(f"stopped after {time.monotonic() - closed:.1f} s")
    compare(run, last, {"event": "ended", **expected})
    ups = [e for e in run.events if e["event"] == "up"]
    if up is None:
        need(run, not ups, "it was up")
    else:
        need(run, len(ups) == 1, "not up once")
        compare(run, ups[0] if ups else {}, up)
    between = [e["event"] for e in run.events if e["event"] not in ("started", "up", "ended")]
    need(run, others is None or between == list(others), f"in between: {between}")
    if check:
        check(run)
    if goodbye is not None:
        time.sleep(0.3)
        need(run, any(line.startswith("goodbye") for line in server_log()[before:]) == goodbye, "the server heard something else")
        need(run, last.get("logged_out") == goodbye, "logged_out is wrong")
    report(title, run, last)


def tunnels():
    normal = {"address": "10.211.0.9", "prefix": 24, "full": False, "include": ["10.212.0.0/16"], "exclude": [], "dns": [], "udp": False, "udp_port": None, "banner": None}
    tunnel("normal", {"why": "requested"}, up=normal, stop_after=2, goodbye=True)
    tunnel("strange", {"why": "requested"}, stop_after=1, goodbye=True, up={
        "include": ["10.1.2.3/32", "10.212.0.0/16", "fd42:212::/48"], "exclude": ["10.212.99.0/24"], "dns": ["10.212.0.53"], "search": ["corp.example.com", "other.example.com"],
        "names": ["corp.example.com", "lab.example.com"], "all_names": False, "full": False, "banner": "Welcome\nto 100%   Acme", "expires": lambda s: 3590 < s <= 3600, "idle": 1800,
        "left_out": lambda items: {"10.0.0.0/255.0.255.0", "'; reboot", "0.0.0.0/0.0.0.0", "0.0.0.0", "-bad", "a..b"} == set(items)})
    tunnel("most-routes", {"why": "requested"}, up={"include": lambda items: len(items) == 1024}, stop_after=0)
    tunnel("endless-banner", {"why": "requested"}, up={"banner": "A" * 2048}, stop_after=0)
    tunnel("large-mtu", {"why": "requested"}, up={"mtu": lambda mtu: 576 <= mtu <= 9000, "full": True, "include": []}, stop_after=0)
    for name in ("no-address", "address-6", "address-loop", "address-odd", "many-routes", "many-names", "small-mtu"):
        tunnel(name, {"why": "bad_settings", "detail": lambda detail: bool(detail)})
    tunnel("refused", {"why": "session_refused", "logged_out": False})
    tunnel("unavailable", {"why": "server_refused", "message": "No free address"})
    tunnel("no-reason", {"why": "server_refused", "message": None})
    tunnel("ends", {"why": "server_ended", "message": "Your. session \"is\" over", "limit": None}, up=normal)
    tunnel("terminates", {"why": "server_ended", "message": None, "limit": None}, up=normal)
    tunnel("session-limit", {"why": "server_ended", "limit": "session"}, up={"expires": lambda s: s <= 5})
    tunnel("idle-limit", {"why": "server_ended", "limit": "idle"}, up={"idle": 8})
    tunnel("resume", {"why": "requested"}, up=normal, stop_after=20, others=("reconnecting", "reconnected"), goodbye=True)
    tunnel("other-settings", {"why": "settings_changed"}, up=normal, others=("reconnecting",))
    tunnel("other-address", {"why": "settings_changed"}, up=normal, others=("reconnecting",))
    tunnel("refused-later", {"why": "session_refused"}, up=normal, others=("reconnecting",))
    tunnel("never-back", {"why": "connection_lost", "logged_out": False}, up=normal, others=("reconnecting",), seconds=110)
    tunnel("never-back", {"why": "requested", "logged_out": False}, "stopped while it reconnects", up=normal, stop_after=9, others=("reconnecting",))
    tunnel("gone-silent", {"why": "requested"}, up=normal, stop_after=85, others=("reconnecting", "reconnected"), goodbye=True)
    tunnel("odd-packets", {"why": "requested"}, up=normal, stop_after=5)
    for name in ("wrong-length", "no-packets"):
        # The end of the connection can overtake the packet; then there is a second try.
        tunnel(name, {"why": "connection_lost"}, up=normal, others=None)
    tunnel("silent", {"why": "requested", "logged_out": False}, "stopped while it connects", close_after=2)
    tunnel("silent", {"why": "timeout", "logged_out": False}, seconds=66)
    tunnel("endless-headers", {"why": lambda why: why in ("timeout", "server_refused", "bad_settings")}, seconds=66)
    tunnel("normal", {"why": "certificate", "problem": "changed", "pin": pin}, "another key", pin="pin-sha256:" + "A" * 43 + "=")
    tunnel("normal", {"why": "no_connection"}, "nobody there", port="9", seconds=66)
    tunnel("normal", {"why": "no_adapter", "detail": lambda d: bool(d)}, "no adapter", adapter="No/Such")
    tunnel("normal", {"why": "bad_input", "field": "cookie"}, "cookie", cookie="a b c d e f g")
    tunnel("normal", {"why": "bad_input", "field": "address"}, "address with a name", address="vpn.example.com")
    tunnel("normal", {"why": "bad_input", "field": "pin"}, "no pin", pin=None)


{"signin": sign_ins, "tunnel": tunnels, "ocserv": known_to_windows, "ocserv-unknown": unknown_to_windows}[mode]()
print(f"{len(failed)} failed{': ' if failed else ''}{', '.join(failed)}")
sys.exit(1 if failed else 0)
