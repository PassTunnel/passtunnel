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

**Status:** the prototype of this service passed on GitHub's `windows-2025` runner on 2026-12-21, with OpenVPN 2.7.10 and
its ovpn-dco driver. What came after it (the shared config check, limits, sign-in, few rights for OpenVPN) is checked without
Windows, as [below](#checks), and **has not run on Windows yet**.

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
  such lines into comments (`ConfigPolicy.WithoutEffect`) instead of refusing the profile. On the Mac they have no effect
  either, or OpenVPN does not know them. `cryptoapicert` is refused, because OpenVPN would look in the machine's
  certificate store, and so is `block-local`, which cannot be left out without exposing what it is meant to protect.
- **The command line.** After `--config`, so that it wins: no scripts, no network settings, the adapter, one try, and the
  sanitizer's `--tls-version-min`.
- **Pushed options.** Only those in `OpenVpnArguments.AcceptedPushes` are used, where the Mac accepts all but `verb`: what is not
  handled yet must not have an effect.

The config goes to OpenVPN through a pipe (`--config stdin`), so the private key is never on disk. The Mac's helper writes it to a
folder only root can read.

### Limits

- A config has at most 128 KiB; the Mac allows 1 MiB. The slowest one took 0.35 s on a Mac.
- Each user has one config check at a time and 8 connections to the pipe, of 64 in all. A client has 5 seconds to send its
  request. While a tunnel is up, a connect is refused before its config is looked at.

### Sign-in

The app puts the one-time code into the secret, as on the Mac: after the password, before it, or as `SCRV1:` for a static
challenge. It sends the user name, the secret, and whether a code is in it.

OpenVPN asks for them on its management interface, a TCP connection on 127.0.0.1, because OpenVPN has nothing better on
Windows. OpenVPN connects to the service, not the other way round, and the service only talks to the process
it has started: Windows tells which process a connection belongs to.

- **Not on a command line, in a log or on disk.** The secret is sent as Base64 (management version 6, OpenVPN 2.7), which OpenVPN
  does not log. It does log the user name, and the service leaves that line out of the log it keeps. Lines stay below 768
  bytes: OpenVPN loses the start of a longer one and takes the rest for a command.
- **Never twice.** A secret with a code is given once and wiped. If the server asks again, as many do after an hour, the session ends
  with `sign_in_expired`, unless the server gave OpenVPN a token for that. A password without a code is kept and given again.
- **Wiped.** Requests, secrets and configs are kept in arrays that the garbage collector does not move, and are overwritten. .NET and
  Windows may still have copies in their own buffers, and OpenVPN has its own.

| Reply | |
|---|---|
| `sign_in_refused` | the server refused, with its reason if it gave one |
| `sign_in_expired` | the server asked for a new code |
| `credentials_missing` | the profile wants a sign-in and none was given |
| `credentials_not_supported` | OpenVPN wants something else: the password of a key or of a proxy |
| `connect_failed`, `disconnected` | anything else, with OpenVPN's reason |

`signInSent` says whether the sign-in went to the server. If not, the app can use the code again. It follows the same lines of
OpenVPN's log as the Mac's `VPNLog.credentialsSent`.

### Few rights for OpenVPN

`openvpn.exe` runs as LOCAL SERVICE, without that account's privileges and with the integrity level of a user's program
(`LowRights`). It may start no process, and inherits nothing but its two pipes. The Mac runs OpenVPN as root.

Why this should work: the driver's access list lets everybody open it for reading and writing
([ovpn-dco-win](https://github.com/OpenVPN/ovpn-dco-win), 2.8.8 to 2.8.15), and OpenVPN's own service for Windows has run it as an
unprivileged account since 2.7. A token with restricting SIDs would not work: the access list gives such tokens read access only. What
OpenVPN can no longer do is set the adapter's MTU, so the service does. If Windows refuses any of this, the connect fails. The service
never falls back to SYSTEM.

## The seconds after a reconnect

When OpenVPN sets the address itself, Windows keeps it Tentative for about 2 to 3.5 seconds on a reconnect, and traffic
for the tunnel's network takes the default route meanwhile (measured on the `windows-2025` runner, #384). The service adds
the address with the state Preferred, which Windows 10 and later accept and then check for duplicates in the background.
No setting of the adapter is changed for it.

In the prototype's run of 2026-12-21 the address was usable at most 1 ms after it was added, in every connect, and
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

## Checks

Without Windows, on a Mac:

```sh
PASSTUNNEL_C_INTERFACE=1 swift build -c release --product PassTunnelServiceCore
dotnet run --project Tests/windows/privileged-service -- policy-checks LIBRARY
dotnet run --project Tests/windows/privileged-service -- sign-in-checks "$(command -v openvpn)" LIBRARY
```

`policy-checks` has the hostile inputs. `sign-in-checks` signs in to a real OpenVPN server on 127.0.0.1 with the service's own code:
each way to add a code, a refusal, and a server that asks again with and without a token. It needs OpenVPN 2.7. Neither end
has rights or an adapter, so the network of the machine is not changed.

On Windows, the workflow "Windows OpenVPN tunnel" runs `Tests/windows/run-privileged-service-proof.ps1` with real tunnels, two
servers, and standard users. It covers the above and what only Windows can show: who may use the pipe, planted folders and
names, the account and rights of `openvpn.exe`, secrets on command lines and in files, another OpenVPN on the
same adapter, and cleanup after `openvpn.exe` or the service was killed. After a failed step, `evidence.log` has the last lines of the
service's and OpenVPN's logs.

## Limits and open points

- Windows has to show that OpenVPN starts and opens the driver with these few rights.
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
