# Windows privileged service

The app for Windows runs without administrator rights. A small service connects and disconnects OpenVPN for it, and must not
give a hostile standard user a way to SYSTEM or to another VPN on the machine (issue #392). There is no app and no
installer yet, and nothing here is shipped.

| Folder | |
|---|---|
| `windows/PassTunnel.Service` | the service, C#/.NET without third-party packages |
| `windows/PassTunnel.ServiceClient` | the messages and the client's side of the pipe, for the app |
| `Tests/windows/privileged-service` | the checks and the hostile clients |

It is in this repository so that the C# code and `PassTunnelServiceCore.dll`, built from Swift
([WINDOWS_C_INTERFACE.md](WINDOWS_C_INTERFACE.md)), always come from the same commit.

**Status:** the service has run three times on GitHub's `windows-2025` runner (amd64) on 2026-12-21, with OpenVPN 2.7.10
and its ovpn-dco driver. In the second run about every second connect ended with a timeout, because
[a message got lost](#one-side-at-a-time). In the third every step of the proof passed, with 251 of 251 policy checks, and
the hang did not come back. Not tried on Windows: a secret longer than about 150 bytes (only the check that imitates
OpenVPN on Windows covers it), a session of an hour, ARM64, and a computer other than the runner.

**Not done:** pushed routes and DNS. Until then only the tunnel's own network is reachable, also for a profile that wants all
traffic in the tunnel, so the service must not be shipped like this. See [Next](#next-routes-and-dns).

## Design

- **Service.** LocalSystem, one tunnel at a time, OpenVPN profiles only. It starts
  `%ProgramFiles%\OpenVPN\bin\openvpn.exe` in a job that ends the process when the service ends, however that happens.
  Processes are never found or stopped by their id.
- **Who may use it.** Members of the local group `PassTunnel Users`, enforced by the pipe's access list, as the Linux
  daemon does with its group. A session belongs to the user who started it; another member can neither see nor stop it.
- **Pipe.** The name is below `ProtectedPrefix\Administrators`, where only administrators can create pipes. Remote and
  anonymous clients are refused by the pipe itself. The client checks that SYSTEM owns the pipe before it sends
  anything, and lets the service learn who it is but not act as it.
- **Adapter.** One the installer creates for this service, named `PassTunnel`. If something else is using it, it is left
  alone and the connect is refused.
- **Address.** OpenVPN sets none (`ifconfig-noexec`, `route-noexec`, `script-security 0`). It reports the server's address
  and MTU, and the service sets them. The address must be private, its network between /16 and /30, and it may overlap
  no route of another adapter except a default route.
- **"Connected"** means that OpenVPN has finished, the address is Preferred, and Windows chooses the tunnel adapter and
  that address for the tunnel's network. If that stops being true for 3 seconds, the session ends.
- **Cleanup.** The address and its adapter are written to a journal before the address is added. The service removes the
  address when OpenVPN exits for any reason, when the service stops, and when it starts again after a crash. While the
  address cannot be removed, connects are refused.
- **Files.** Logs and the journal are in `state` below the install directory, where standard users can create nothing.
  Access is for SYSTEM and administrators only. The service does not start if the folder is a link or has another owner or
  access list, nor if its own directory or library can be changed by others.

### Config

The service checks every config with `PassTunnelServiceCore`, whatever the app checked before, and runs the sanitizer's output
as it is. The prototype accepted a short list of directives and wrote the config anew. That is gone: it would be a second
set of rules, and would refuse profiles that the app accepted on import. What remains on top of the sanitizer:

- **Options that act on Windows only.** `block-outside-dns`, `register-dns`, `ip-win32`, `disable-dco` and others like them would
  change something outside the tunnel or replace what the service does. Many profiles have them, so the service turns
  such lines into comments instead of refusing the profile. The Swift library names the lines (`WindowsOptions`), because it
  splits a line as OpenVPN does; a second tokenizer in C# had missed some spaces. On the Mac these options have no effect either, or
  OpenVPN does not know them. `cryptoapicert` is refused, because OpenVPN would look in the machine's
  certificate store, and so is `block-local`, which cannot be left out without exposing what it is meant to protect.
- **The command line.** After `--config`, so that it wins: no scripts, no network settings, the adapter, one try for each server, a
  log level of at most 3 (from 4 on, the log has the session token), and the sanitizer's `--tls-version-min`.
- **Pushed options.** Only those in `OpenVpnArguments.AcceptedPushes` are used, where the Mac accepts all but `verb`: what is not
  handled yet must not have an effect.

The config goes to OpenVPN through a pipe (`--config stdin`), so the private key is never on disk. The Mac's helper writes it to a
folder only root can read.

### Limits

- A config has at most 128 KiB; the Mac allows 1 MiB. The slowest one took 0.35 s on a Mac.
- Each user has one config check at a time and 8 connections to the pipe, of 64 in all. A client has 5 seconds to send its
  request. While a tunnel is up, a connect is refused before its config is looked at.
- Of what OpenVPN says, the service keeps three variables and at most 1 MiB that it has not handled yet. More ends the session.

### Sign-in

The app puts the one-time code into the secret, as on the Mac: after the password, before it, or as `SCRV1:` for a static
challenge. It sends the user name, the secret, and whether a code is in it.

OpenVPN asks for them on its management interface, a TCP connection on 127.0.0.1, because OpenVPN has nothing better on
Windows. OpenVPN connects to the service, not the other way round, and the service only talks to the process
it has started: Windows tells which process a connection belongs to.

- **Not on a command line, in a log or on disk.** The secret is sent as Base64 (management version 6, OpenVPN 2.7), which OpenVPN
  does not log. It does log the user name, and the service leaves that line out of the log it keeps. Lines stay below 768
  bytes: OpenVPN loses the start of a longer one and takes the rest for a command.
- **Never twice.** A secret with a code is given to OpenVPN once and wiped, and OpenVPN forgets it when it has sent it
  (`auth-nocache`). A password without a code is kept and given again.
- **Several servers.** OpenVPN tries each `remote` of the profile once, for up to 60 seconds in all, and waits for the service before
  each next one (`management-hold`). Once a server has answered, it may have the code, so no other server is tried
  with it, even if that one failed for another reason, such as its certificate.
- **Wiped.** In the service, requests, secrets and configs are kept in arrays that the garbage collector does not move, and are
  overwritten as soon as they are not needed, also when a connect is refused. .NET, the Swift library and Windows may still have
  copies in their own buffers, and OpenVPN has its own.
- **Not in the log.** Session tokens, the user name that comes with one and the state of a challenge are replaced with `[removed]`.

| Reply | |
|---|---|
| `sign_in_refused` | the server refused, with its reason if it gave one |
| `sign_in_expired` | the server asked for a new code, or no longer accepts its session token |
| `sign_in_unavailable` | the server could not check the sign-in now (`AUTH_FAILED,TEMP`) |
| `credentials_missing` | the profile wants a sign-in and none was given |
| `credentials_not_supported` | OpenVPN wants something else: the password of a key or of a proxy |
| `connect_failed`, `disconnected` | anything else, with OpenVPN's reason |

`signInSent` is in every reply that ends a session, whatever ended it. If it is false, the app can use the code again. OpenVPN does not
tell when it sends the sign-in, and logs its first line about the encryption only after the server's answer to it. So the service
goes by the state `AUTH`, which comes with the server's very first packet: from there on it says "sent", also if the server was too
slow or its certificate was refused. It says "not sent" only if OpenVPN has ended by itself without that state.

### One side at a time

The service sends OpenVPN a command only when OpenVPN has said that it waits for it. OpenVPN 2.7.10 on Windows reads before it
writes (`management_io` in manage.c), and reading drops every message it has not written yet (`man_read`). It sends none twice. On
macOS and Linux it only writes at that point, so nothing is lost there.

- **At the start** the service answers `>HOLD:`, not the greeting. A command after the greeting could make OpenVPN drop `>HOLD:`, and
  then both sides waited for ever.
- **The sign-in** goes in two parts, the secret only once OpenVPN has confirmed the user name. OpenVPN reads 256 bytes at a time, and
  while it confirms the user name it would read on and mix the next bytes into that line.

`Tests/windows/privileged-service/WindowsOpenVpn.cs` does the same as manage.c, so the checks find this without Windows.

### When the server asks again

Most servers renew the encryption after an hour (`reneg-sec`, 3600 by default at both ends), and with it ask for the sign-in again.

| Signed in with | Then |
|---|---|
| a code, and the server gave OpenVPN a session token (`auth-gen-token`) | the session goes on until the server refuses the token, then `sign_in_expired` |
| a code, without a token | the session **ends** with `sign_in_expired`; the app has to ask for a new code |
| a password only | the service gives it again, and the session goes on |

It does not hang. The ovpn-dco driver changes nothing here: OpenVPN itself handles the renewal and gives the driver the new
keys. In the first run of 2026-12-21 the server asked after 20 seconds, and OpenVPN logged each time
`TLS: refusing premature incoming renegotiation request`. OpenVPN 2.7.10 has a new rule in `ssl.c` that 2.7.9 does not have: a server may
not ask again in the first `hand-window` seconds of a key (60 by default, or half of the client's `reneg-sec` if that is less). After
an hour that time is long over. The test profile now has `hand-window 10`. A server that asks earlier than that repeats its request for
its own `hand-window`; what becomes of a session when that runs out was not tested. No session of an hour was tested either.

### Few rights for OpenVPN

`openvpn.exe` runs as LOCAL SERVICE, without that account's privileges and with the integrity level of a user's program
(`LowRights`). It may start no process, and inherits nothing but its two pipes. The Mac runs OpenVPN as root.

Why this works: the driver's access list lets everybody open it for reading and writing
([ovpn-dco-win](https://github.com/OpenVPN/ovpn-dco-win), 2.8.8 to 2.8.15), and OpenVPN's own service for Windows has run it as an
unprivileged account since 2.7. A token with restricting SIDs would not work: the access list gives such tokens read access only.

On the runner it did work: `openvpn.exe` had the user S-1-5-19, medium integrity and one privilege (`SeChangeNotifyPrivilege`), opened the
driver and carried traffic. It could even set the adapter's MTU. The service sets the MTU as well, because OpenVPN goes on if
Windows does not let it. If Windows refuses anything else of this, the connect fails. The service never falls back to SYSTEM.

## The seconds after a reconnect

When OpenVPN sets the address itself, Windows keeps it Tentative for about 2 to 3.5 seconds on a reconnect, and traffic
for the tunnel's network takes the default route meanwhile (measured on the `windows-2025` runner, #384). The service adds
the address with the state Preferred, which Windows 10 and later accept and then check for duplicates in the background.
No setting of the adapter is changed for it.

In the runs of 2026-12-21 the address was usable at most 8 ms after it was added, and
the first request after `connected` went through the tunnel. The reply to `connect` contains this time. Before the address
is added, traffic for that network still takes the default route, as it does without a VPN.

## Compared with the macOS helper

| macOS | Here |
|---|---|
| Accepts only the signed app | Accepts any program of a user in the group. Windows does not protect a program from others of the same user, so a signature check would not add a real boundary. |
| Runs its own signed copy of OpenVPN | Runs the installed one, after checking that only administrators can change its folder and file. Its signature is not checked. |
| Runs OpenVPN as root; it sets addresses and routes | Runs it with few rights; the service sets the address |
| Config and password in files only root can read | Both through pipes and a local connection, never on disk |
| A code in the file is read again if the server asks again | The session ends instead |
| Every run of OpenVPN ends after one server; the app starts another run | One run tries the servers of the profile in turn |
| Whether a code was sent: from OpenVPN's log (`VPNLog.credentialsSent`) | From OpenVPN's state, which comes earlier |

## Checks

Without Windows, on a Mac:

```sh
PASSTUNNEL_C_INTERFACE=1 swift build -c release --product PassTunnelServiceCore
dotnet run --project Tests/windows/privileged-service -- policy-checks LIBRARY
dotnet run --project Tests/windows/privileged-service -- sign-in-checks "$(command -v openvpn)" LIBRARY
```

`policy-checks` has the hostile inputs. `sign-in-checks` signs in to a real OpenVPN server on 127.0.0.1 with the service's own code:
each way to add a code, a refusal, a server that asks again with and without a token, a slow one, a busy one, and one that is gone once
it has the code. It needs OpenVPN 2.7. Neither end
has rights or an adapter, so the network of the machine is not changed.

On Windows, the workflow "Windows OpenVPN tunnel" runs `Tests/windows/run-privileged-service-proof.ps1` with real tunnels, three
servers, and standard users. It covers the above and what only Windows can show: who may use the pipe, planted folders and
names, the account and rights of `openvpn.exe`, secrets on command lines and in files, another OpenVPN on the
same adapter, and cleanup after `openvpn.exe` or the service was killed. After a failed step, `evidence.log` has the last lines of the
service's and OpenVPN's logs.

## Limits and open points

- LOCAL SERVICE is one account for many services of Windows. `openvpn.exe` shares its profile folder and its part of the registry
  (`HKEY_USERS\S-1-5-19`) with them, and can read and change what they keep there. An account of its own, such as a virtual service
  account, would end that; nobody has tried whether the driver and the management connection work with one.
- Not supported: IPv6, a password for the key, a dynamic challenge, a server with a topology other than `subnet`, and what the
  ovpn-dco driver cannot do (compression, `fragment`, HTTP and SOCKS proxies, ciphers other than AES-GCM and
  ChaCha20-Poly1305). OpenVPN has another driver for the last, which would need a second adapter.
- A member of the group can keep others from connecting by holding the tunnel.
- A user who signs out stays connected. An administrator can end the session by stopping the service.
- Sign-ins that Windows treats as network logons (OpenSSH, remote PowerShell) are refused like remote clients.
- Another VPN that takes all traffic with a plain default route is not recognised as a conflict. One that uses two
  halves (`0.0.0.0/1`, `128.0.0.0/1`) is.
- Between the service's check that its adapter is free and the moment OpenVPN opens it, another OpenVPN could take it. The
  address is only added after the service's own OpenVPN has opened the adapter. In the prototype's run the driver refused a
  second open in both orders, so the race ends in a failed connect.
- An installer, updates, code signing, ARM64, sleep and network changes, and a second OpenVPN connected through another
  adapter at the same time are not tested.

## Next: routes and DNS

OpenVPN already reports the server's routes and DNS servers to the service, next to the address (`>UPDOWN:ENV`), once their pull
filters accept them. The next step is to

1. check them like the address: no route that takes over another adapter's network or cuts off the VPN server,
   and a decision on what a server may do with `redirect-gateway`;
2. set them on the service's own adapter only, with the host route to the server that `redirect-gateway` needs, and DNS for
   the domains the server names;
3. extend the journal from one address to a list, written before each change, and undo it after a disconnect, a crash and a
   restart of Windows, which keeps DNS settings but not these routes;
4. replace the effect of `block-outside-dns` when all traffic goes through the tunnel.
