# Windows privileged service (prototype)

An experiment for issue #384, in `Tests/windows/privileged-service`. It is not shipped and is not part of
`Package.swift` or of the macOS build. It answers one question: can an app without administrator rights connect
and disconnect OpenVPN on Windows through a small service, without giving a hostile standard user a way to SYSTEM
or to another VPN on the machine?

**Status:** two runs on 2026-12-21, on GitHub's `windows-2025` runner with OpenVPN 2.7.10 and its ovpn-dco driver. Every
step passed in the second. `Tests/windows/run-privileged-service-proof.ps1` runs it in the workflow "Windows OpenVPN
tunnel".

Shown in the second run:

- A standard user connects, receives data through the tunnel at the first try, and disconnects.
- Refused: a user outside the group, an anonymous client, a remote client, a client that hides who it is, and an
  oversized message. Another member can neither see nor stop the session. 40 silent connections block nobody.
- Dangerous profiles are refused: 34 hostile profiles, each refused through the pipe with its expected code.
- A standard user cannot take the pipe's name or create the state folder. A pipe, folder or junction an
  administrator planted there is noticed.
- After `openvpn.exe` was killed, the service was killed, or the service was stopped while connected, no process, address,
  route or DNS change was left, without a request to disconnect. Settings of other adapters stayed as they were, and an
  unrelated OpenVPN kept running.
- A tunnel whose network overlaps another adapter's route is refused.
- If another OpenVPN has opened the service's adapter, the connect fails, no address is left and the other one keeps
  running. While the service is connected, another OpenVPN cannot open the adapter and the session keeps its traffic.

## Design

- **Service.** C#/.NET without third-party packages, LocalSystem, one tunnel at a time. It starts
  `%ProgramFiles%\OpenVPN\bin\openvpn.exe`, in a job that ends the process when the service ends, however that
  happens. Processes are never found or stopped by their id.
- **Who may use it.** Members of the local group `PassTunnel Prototype Users`, enforced by the pipe's access list,
  as the Linux daemon does with its group. A session belongs to the user who started it; another member can neither
  see nor stop it.
- **Pipe.** The name is below `ProtectedPrefix\Administrators`, where only administrators can create pipes. Remote and
  anonymous clients are refused by the pipe itself. The client checks that SYSTEM owns the pipe before it sends the
  profile, and lets the service learn who it is but not act as it. A client has 5 seconds to send its request.
- **Profile.** Parsed as OpenVPN does it, reduced to a short list of directives, and written anew from the values
  (`ConfigPolicy.cs`). Certificates and the key are decoded and encoded again. Of the options the server pushes, only
  those in `AcceptedPushes` are used; routes, DNS and IPv6 are dropped.
- **Network settings.** OpenVPN sets none and may start no program (`ifconfig-noexec`, `route-noexec`,
  `script-security 0`). The service adds the one address itself, and only if it is private, its network is between /16
  and /30, and it overlaps no route of another adapter except a default route.
- **Adapter.** One the installer creates for this service, named in `dev-node`. If something else is using it, it is
  left alone and the connect is refused.
- **"Connected"** means that OpenVPN has finished, the address is Preferred, and Windows chooses the tunnel adapter and
  that address for the tunnel's network. If that stops being true for 3 seconds, the session ends.
- **Cleanup.** The address and its adapter are written to a journal before the address is added. The service removes the
  address when OpenVPN exits for any reason, when the service stops, and when it starts again after a crash. While the
  address cannot be removed, connects are refused.
- **Files.** Config, logs and journal are in `state` below the install directory, where standard users can create
  nothing. Access is for SYSTEM and administrators only. The service does not start if the folder is a link or has
  another owner or access list, nor if its own directory can be changed by others.

## The seconds after a reconnect

When OpenVPN sets the address itself, Windows keeps it Tentative for about 2 to 3.5 seconds on a reconnect, and traffic
for the tunnel's network takes the default route meanwhile (measured on the `windows-2025` runner, #384). The service adds
the address with the state Preferred, which Windows 10 and later accept and then check for duplicates in the background.
No setting of the adapter is changed for it.

In the second run of 2026-12-21 (`windows-2025`) the address was usable at most 1 ms after it was added, in every connect, and
the first request after `connected` went through the tunnel. The reply to `connect` contains this time. Before the address
is added, traffic for that network still takes the default route, as it does without a VPN.

## Compared with the macOS helper

| macOS | Here |
|---|---|
| Accepts only the signed app | Accepts any program of a user in the group. Windows does not protect a program from others of the same user, so a signature check would not add a real boundary. |
| Runs its own signed copy of OpenVPN | Runs the installed one, after checking that only administrators can change its folder and file. Its signature is not checked. |
| Refuses a list of dangerous directives (`OVPNSanitizer`) | Accepts a list of harmless ones. A product would call `OVPNSanitizer` through a C API. |

## Limits and open points

- Only the tunnel's own network is reachable. Pushed routes and DNS, IPv6, passwords, `tls-crypt` and more than one
  `remote` are not supported.
- A member of the group can keep others from connecting by holding the tunnel or many connections at once.
- A user who signs out stays connected. An administrator can end the session by stopping the service.
- Sign-ins that Windows treats as network logons (OpenSSH, remote PowerShell) are refused like remote clients.
- Another VPN that takes all traffic with a plain default route is not recognised as a conflict. One that uses two
  halves (`0.0.0.0/1`, `128.0.0.0/1`) is.
- OpenVPN runs as SYSTEM, so a flaw in OpenVPN itself is a way to SYSTEM. It no longer needs SYSTEM to set addresses; a
  restricted account is worth trying.
- Between the service's check that its adapter is free and the moment OpenVPN opens it, another OpenVPN could take it. The
  address is only added after the service's own OpenVPN has opened the adapter. In that run the driver refused a second
  open in both orders, so the race ends in a failed connect.
- An installer, updates, code signing, ARM64, sleep and network changes, and a second OpenVPN connected through another
  adapter at the same time are not tested.
