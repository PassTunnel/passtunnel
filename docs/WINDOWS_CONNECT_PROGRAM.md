# The program for Cisco AnyConnect on Windows

`passtunnel-connect.exe` signs in to a Cisco AnyConnect server and carries its tunnel (issue #458). It is a small C program around
libopenconnect 9.21, the library of the openconnect that the Mac app has. Nobody uses it by hand: the app starts it as the user to sign in, and the service
starts it as LOCAL SERVICE for the tunnel.

This page is the contract between the program and whoever starts it. The number of the contract is **1**. It is raised with every change that a reader could trip
over. New events and new fields are not such a change: **ignore what you do not know**.

| | Sign-in | Tunnel |
|---|---|---|
| Command line | `passtunnel-connect.exe signin` | `passtunnel-connect.exe tunnel` |
| Started by | the app, as the user, no elevation | the service, as LOCAL SERVICE with few rights (`ChildProcess`) |
| Gets | server, user name, password, a code when it asks | server, address, key and cookie of the sign-in, name of the adapter |
| Gives | the session cookie and what the tunnel is bound to | the settings of the server, and what becomes of the connection |
| Changes in Windows | nothing | opens the adapter and marks it as connected. **Address, routes, DNS and MTU are the service's to set** |

Not in this version, but recognised and said as such (`why` in [`ended`](#how-a-sign-in-ends)): single sign-on (SAML), a client certificate, a host scan. IPv6 inside the
tunnel is not asked for either; the server itself can have an IPv6 address.

## Starting and talking

- There is nothing on the command line but the word. Everything else goes through standard input, because every user can read a command line.
- The program must get pipes for standard input and output. Standard error is not used, except by the C library when it aborts; it can be the same pipe as the output.
- All its files (the program and the DLLs next to it) stay in one folder. It loads other DLLs from System32 only, reads no configuration file, no registry value of its own and
  no environment variable, and writes no file. It uses no proxy, as on the Mac. GnuTLS does look at variables (`SSLKEYLOGFILE` makes it write the keys of the connection to a
  file), and it does so before the program has a say: **start it with a small environment of your own** (`SystemRoot`, `windir`, `PATH`), not with that of your own process.
- **Read the output until its end.** If nobody reads, the pipe fills up and the tunnel stands still.

### Input

UTF-8 without a byte order mark. First one `name=value` for each line, then **one empty line**. Every line ends with a line feed alone (`\n`, not `\r\n`). The value is everything
after the first `=`, blanks included. The order does not matter.

Refused with exit code 64, before anything is sent: an unknown or repeated name, a missing one that is required, a value that breaks its rule, a carriage return, NUL or other control character, text that is not UTF-8,
a line over 8,192 bytes, more than 32 lines. The lines must be complete within 10 seconds.

After the empty line, standard input stays open. **Its end means: stop now**, at any time and in both modes. So a program whose starter is gone also ends.

### Output

One JSON object for each line, ended by `\n`, ASCII only (everything else is `\uXXXX`), at most 128 KiB. There are two kinds:

```json
{"event":"up", …}
{"log":"Connected to HTTPS on vpn.example.com with ciphersuite (TLS1.3)-(ECDHE-SECP256R1)-(ECDSA-SECP256R1-SHA256)-(AES-256-GCM)"}
```

- **`log`** is a line for the log that people read, at most 1,024 characters. It can hold words of the server. Never decide anything by it. After 1,000 lines in a minute the rest of that minute
  is left out, and one line says how many.
- **`event`** is what programs act on. Which event it is and every field with a fixed set of values comes from the program, never from the server. The first event is always `started`,
  the last always `signed_in` or `ended`, and there is exactly one of those. If the output ends without it, the program crashed or was killed.
- Text of the server is in the fields called `message`, `banner`, `field` and `groups`, and in nothing else but `log`. Control characters and marks that change the direction of text are taken out (a `message` or `banner` can have
  line breaks), and it is cut at the length given below. Show it as plain text and as the server's words.

`started` has `contract` (the number above), `program` (its version) and `library` (`v9.21`). If `contract` is not the number you were written for, end the program.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | `signed_in`, or `ended` with `requested` |
| 1 | `ended` with any other reason |
| 64 | wrong command line or input. `ended` with `why` `bad_input` and the name of the line in `field`, never its value |
| 70 | something failed inside the program: `ended` with `internal` |
| other | it crashed or was killed |

### Secrets

The password, the code and the cookie never appear in a `log` line, an error or any event, except `cookie` in `signed_in`. Where a server repeats one of them the
program writes `[removed]` instead. It cannot do that during the sign-in for a cookie it does not have yet, so **the app masks the cookie in what it keeps of the
log**. The user name is not masked. The program overwrites its own copies when they are used; the library, the C library and Windows may have others.

## Sign-in

```
protocol=anyconnect
host=vpn.example.com
port=443
username=alice
password=example-password

```

| Line | Required | Rule |
|---|---|---|
| `protocol` | yes | `anyconnect`. Others will come |
| `host` | yes | a host name, an IPv4 address or an IPv6 address without brackets and zone. At most 253 characters. The last part of a name cannot be a number, because Windows reads `127.1` as an address |
| `port` | yes | 1–65535 |
| `user_group` | | the path in the address, as in `https://vpn.example.com/engineering`: up to 255 of `A–Z a–z 0–9 - _ . ~ /`, no `/` at the start, no `..` |
| `group` | | the choice in the server's list of groups, up to 255 bytes: what the list shows (upper or lower case does not matter, and the start is enough if only one has it), or the group's own name |
| `username` | | 1–255 bytes |
| `password` | yes | 1–4,095 bytes. With a code in the same field this is the whole of it, put together by the app |
| `pin` | | `pin-sha256:` and 44 characters of Base64. Given, it alone decides about the server's key. Without it, Windows decides about the certificate |

Leave out a line that has no value. An empty value is refused.

### Which answer goes where

The program looks at what the server asks for, not at the order. So an answer is never spent on the wrong question, unlike on the Mac.

| The server asks for | It gets |
|---|---|
| a user name (a text field that begins with `user` or `uname`) | `username` |
| the list of groups | `group`. Without one: the only choice, if there is only one; otherwise the sign-in ends with `group_needed` |
| a password, for the first time | `password` |
| a second password in the same form, a field called `secondary_password`, a challenge, or another password after the first was accepted | the code, for which the program now asks with `question` |
| the same password again: an error in the form, a message that says it failed, the user name asked for once more, or the same form as before | nothing. The sign-in ends with `refused`, and a code that was not asked for yet is **not** spent |
| a new password, or anything else | nothing. It ends with `more_answers_needed` |

`question`: the server wants the code.

| Field | |
|---|---|
| `what` | `code` |
| `message` | what the server says about it, up to 2,048 characters, or null |
| `seconds` | how long the program waits, 300 |

Answer with one line, `code=123456` (1–4,095 bytes). Make the code now and not earlier: it is as fresh as it can be. If there is none, or the user gives up, close standard input. A code that comes before the
question is refused as `bad_input`. A server can ask for a second code after the first; then there is a second `question`. For one it refuses there never is.

`message`: something the server wants to have shown, with `kind` (`banner`, `notice` or `error`) and `text` (up to 2,048 characters). At most 20 of them.

### How a sign-in ends

**`signed_in`** has all that the tunnel needs. Nothing is left at the server but the session.

| Field | |
|---|---|
| `host`, `port` | those of the input |
| `address` | the address the program was connected to, IPv4 or IPv6 without brackets |
| `pin` | the key of the server, `pin-sha256:…`: the tunnel must meet the same |
| `cookie` | the session. As secret as a password, and worth as much until the session ends. Pass it on in memory only |

**`ended`** says why there is no session. `password_sent` and `code_sent` say what the server has, or may have, seen: with `code_sent` true, the code is spent, whatever `why` says. For a code inside the password look at
`password_sent`.

| `why` | Meaning | More fields |
|---|---|---|
| `requested` | standard input was closed | |
| `refused` | the server did not accept the sign-in | `what`: the last thing it was given, `password`, `code` or `none`. `message`: its words, or null |
| `certificate` | the server's key was not accepted. Nothing was sent | below |
| `redirected` | the server sent the program to another host or port. It did not go there. Nothing was sent to that one | `host`, `port` |
| `group_needed` | the server has a list of groups and the profile names none | `groups`: up to 64 names, 255 characters each |
| `group_unknown` | the profile's group is not in the list, or its start fits several | `groups` |
| `more_answers_needed` | the server asks for something the program does not have | `field`: how the server calls it, up to 255 characters |
| `single_sign_on` | the server wants a sign-in in a browser | |
| `client_certificate` | the server wants a certificate of the user or the computer | |
| `host_scan` | the server wants a look into this computer (Cisco Secure Desktop, HostScan). The program never runs it | |
| `host_not_found` | the name has no address | |
| `no_connection` | nobody answered at the address, or the encryption did not come about | `detail` |
| `timeout` | the server took too long, or the answer to a question did | |
| `unexpected_answer` | what came back is not a sign-in of an AnyConnect server, or never ends | `detail` |
| `bad_input`, `internal` | see the exit codes | `field`, `detail` |

`detail` is a text of the program, the library or Windows, never of the server, for the log and not for people. It can be null.

With `certificate`: `problem` is `changed` (another key than `pin`), `unknown_issuer`, `wrong_name`, `expired`, `revoked` or `other`; `pin` is the key that was seen, which is what "Trust this server" would store; `subject` and `issuer` are the
names in the certificate, up to 255 characters, or null, and anybody can have written them; `error` is the number of Windows, `0x800b0109`, or null.

If the certificate has several problems, Windows names one. Trusting a key covers all of them.

Nothing is fetched for the check: no revocation list, so `revoked` only comes if Windows knows it already, and no certificate that the server should have sent and did not, which then is `unknown_issuer`.

### Limits of a sign-in

| | |
|---|---|
| Waiting for the server, all steps together | 60 seconds. The time in which the program waits for an answer to `question` does not count |
| An answer to `question` | 300 seconds |
| Forms | 10 |
| One answer of the server | 16 MiB, and 256 MiB of memory for the program in all |
| Stopping | at once: a sign-in is not taken back at the server. A session that has just been made runs out there |

## Tunnel

```
protocol=anyconnect
host=vpn.example.com
port=443
address=192.0.2.10
pin=pin-sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
cookie=…
adapter=PassTunnel AnyConnect

```

| Line | Required | Rule |
|---|---|---|
| `protocol`, `host`, `port` | yes | as for the sign-in, and the same values |
| `address` | yes | from `signed_in`. The program asks no DNS |
| `pin` | yes | from `signed_in`. Nothing else decides about the key |
| `cookie` | yes | from `signed_in`: 8–4,096 bytes, printable ASCII without blank, `"`, `'`, `,`, `;` and `\` |
| `adapter` | yes | the present name of a tap-windows6 adapter (hardware ID `tap0901` or `root\tap0901`), up to 255 bytes. LOCAL SERVICE must be allowed to open it for reading and writing, and nobody else may have it open |
| `udp` | | `yes` (DTLS beside TLS, the default) or `no` |

### What it says

`up`: the session is there and the adapter is open. Now the service sets address, MTU, routes and DNS; until then nothing goes through. Exactly once.

| Field | |
|---|---|
| `address`, `prefix` | IPv4 address of this computer, and the length of its network (32 if the server gave none) |
| `mtu` | 576–9000 |
| `full` | true: all IPv4 traffic belongs in the tunnel. The server named no IPv4 network, or networks that cover everything |
| `include` | the networks that belong in the tunnel, as `10.212.0.0/16`, up to 1,024. IPv6 networks can be among them |
| `exclude` | the networks that do not, up to 1,024. Never `/0` |
| `dns` | up to 3 addresses, IPv4 or IPv6 |
| `search` | the default domains, up to 64 |
| `names` | split DNS: the only names, with everything below them, that belong to these DNS servers. Empty: the server named none. Up to 256 |
| `all_names` | true: the server wants every name asked in the tunnel, whatever `names` says (`X-CSTP-Tunnel-All-DNS`) |
| `left_out` | what the server sent and nobody can use, up to 20 entries of 64 characters, for the log |
| `banner` | up to 2,048 characters, or null |
| `udp` | true: DTLS is in use |
| `udp_port` | the port of the server for DTLS, usually that of the input, or null if there is none. DTLS is tried before `up` and again after every break. It does not change while the program runs |
| `tls`, `dtls` | how each is encrypted, or null |
| `expires` | seconds until the server ends the session, or null |
| `idle` | seconds without traffic after which it does, or null |

Networks are written with their host bits cleared, names in small letters without a dot at the end or a `*.` in front, addresses in their shortest form. Nothing is there twice. The program sends no route that is not a valid
network; it does not judge whether a network is a sensible one: that is the service's part. More than the limits ends the connection with `bad_settings`.

`transport`, with `udp`: the tunnel went over to TLS alone (`false`), or back to DTLS (`true`). Nothing to do.

`reconnecting`: the connection to the server broke, and the program tries again with the same session. Routes and DNS stay, so nothing goes past a full tunnel. `reconnected`: it is back, with the same settings;
`mtu` is the one to use now. If the server gives other settings, or
another address, the program ends with `settings_changed`, because what the service has set would no longer be right.

**`ended`** says why it is over, always with `logged_out`: true if the server was told, so that the cookie is worth nothing any more. If it is false, the session stays at the server until its own limit.

| `why` | Meaning | More fields |
|---|---|---|
| `requested` | standard input was closed | |
| `session_refused` | the server does not know the session any more. A new sign-in is needed | |
| `server_ended` | the server ended it: an administrator, a limit of time or of idleness | `message`: its words, up to 255 characters, or null. `limit`: `session` or `idle` if the time that the server named is up, else null |
| `connection_lost` | the server did not come back within the time below, or sent what cannot be understood | |
| `no_connection` | nobody answered at the address, or the encryption did not come about. The cookie was not sent | `detail` |
| `server_refused` | it answered, but gives no tunnel | `message`: its words, or null |
| `certificate` | another key than `pin`. The cookie was not sent | `problem` is `changed`; `pin`: what was seen |
| `no_adapter` | the adapter is missing, in use, or may not be opened | `detail` |
| `bad_settings` | the settings are not usable: no IPv4 address, or more than the limits | `detail` |
| `settings_changed` | see above | |
| `timeout` | not `up` within the time below | |
| `bad_input`, `internal` | see the exit codes | `field`, `detail` |

After `server_ended`, `session_refused`, `settings_changed` and `connection_lost` a new sign-in is the way back, and it needs a new code.

### Limits of a tunnel

| | |
|---|---|
| From the start to `up` | 60 seconds |
| `reconnecting` to `reconnected` | 90 seconds |
| A silent server is noticed after | about 60 seconds, by questions every 30 |
| Stopping | at once, also while it connects. The program tells the server and is gone; if that hangs, it ends after 3 seconds with `logged_out` false. Give it 5, then kill it |

Killed, it cannot tell the server anything: the session and the address in it stay taken until the server's limit.

## The program itself

The source is in `windows/PassTunnel.Connect`, and only `system-windows.c` has Windows in it:

| File | |
|---|---|
| `connect.c` | the two uses, on the library's interface: forms, the server's key, the tunnel, deadlines, the end |
| `input.c`, `settings.c`, `text.c` | what is read from standard input, what the server wants of the network, and what is written. They know nothing of the library's work, so that they can be tried with anything at all |
| `system.h`, `system-windows.c` | what is needed of Windows: pipes, threads, the certificate check, the limit for memory |

The library reports what happens in words. The program goes by the format of such a line, which is the library's own, never by what a server has put into it. **With a new
version of openconnect, look at every string in `notice()` again.**

`scripts/build-windows-connect.sh OUT` builds it with Docker on any computer, from pinned source and with the compiler of one day, so that a second build gives the same files. `OUT/connect` is
what gets installed, all of it in one folder: `passtunnel-connect.exe`, `libopenconnect-5.dll`, `libgnutls-30.dll`, `libnettle-9.dll`, `libhogweed-7.dll`, `libgmp-10.dll` and `libtasn1-6.dll`. `OUT/licenses` and
`OUT/source` go with it.

### Tests

`.github/workflows/windows-connect.yml` runs all of them.

- `Tests/windows/connect/run-linux-tests.sh`: the program for Linux with the sanitizers of the compiler, against a server that behaves as badly as it is told to (`server.py`, `cases.py`), and a
  fuzzer for `input.c`, `settings.c` and `text.c` (`fuzz.c`). It needs Docker only.
- `Tests/windows/run-connect-tests.ps1`, on a runner: the real program against ocserv (`ocserv.sh`) and against the same bad server, both in WSL. The sign-ins run as a standard user, the tunnels as LOCAL SERVICE.
