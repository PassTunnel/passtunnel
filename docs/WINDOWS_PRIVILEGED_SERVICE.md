# Windows privileged service (prototype)

An experiment for issue #384, in `Tests/windows/privileged-service`. It is not shipped and is not part of
`Package.swift` or of the macOS build. It answers one question: can an app without administrator rights connect
and disconnect OpenVPN on Windows through a small service, without giving a hostile standard user a way to SYSTEM
or to another VPN on the machine?

**Status: compiled, and its platform-neutral checks pass. The Windows part has not run yet.** Everything below
describes what the code is written to do. `Tests/windows/run-privileged-service-proof.ps1` tests it in the workflow
"Windows OpenVPN tunnel"; until a run of that has passed, treat it as unproven.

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

When OpenVPN sets the address itself, Windows keeps it Tentative for about 2 to 3.5 seconds on a reconnect (measured on
the runner, #384), and traffic for the tunnel's network takes the default route meanwhile. The service adds the address
with the state Preferred, which Windows 10 and later accept and then check for duplicates in the background. No setting
of the adapter is changed for it. The reply to `connect` contains the measured time until the address was usable. That
this closes the gap is unproven until the proof has run.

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
- An installer, updates, code signing, ARM64, sleep and network changes, and a second OpenVPN connected at the same time
  are not tested.
