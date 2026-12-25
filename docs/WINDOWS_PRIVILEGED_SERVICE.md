# Windows privileged service

The app for Windows runs without administrator rights. A small service connects and disconnects OpenVPN and Cisco AnyConnect for it, and must not
give a hostile standard user a way to SYSTEM or to another VPN on the machine (issue #392). The app is described in
[WINDOWS_APP.md](WINDOWS_APP.md). It is installed as [WINDOWS_INSTALLER.md](WINDOWS_INSTALLER.md) says. It ships
in the betas for Windows.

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

**Pushed routes and DNS** passed on Windows too. In their fourth run there (50914454395) all 51 steps and 462 of 462 policy checks passed, among them a
split tunnel with its names, a full tunnel with the filters, a hostile server, rules of other programs and of group policy, another VPN with
all traffic, a deleted adapter, every kind of cleanup and the imitated restart. [What the runs do not show](#what-the-runs-do-not-show) says what is left.

**The app's own way through the service**, and `reason`, `line` and `tunnel` in the reply, passed in the fifth run (50920192528). That run did not finish:
the step for the sign-out hung, so the three steps after it did not run again. In run 51005523410 it worked: the tunnel stayed when a Remote Desktop was disconnected, and ended at a real
[sign-out](#when-the-user-signs-out).

**Membership at each request** ([Who may ask](#who-may-ask), issue #403) worked in run 51005523410 on 2026-12-22. A user who was just added connected with the token from before. One who was removed was refused at
the next request, although the token still had the group, and a tunnel that was up ended after 4 seconds. Strangers, other services and restricted programs were refused, and
strangers who crowded the second pipe kept no member away. In run 51017279342 on the same day all 68 steps passed, with 523 of 523 policy checks, among them
clients that never close their end while the service runs, stops or is killed, and a second pipe whose name somebody else has. The service had that name 4.5 seconds after it was free (run 51010414259).

## Design

- **Service.** LocalSystem, OpenVPN and [Cisco AnyConnect](#tunnels-of-cisco-anyconnect), up to four tunnels at once, all of one user ([Several connections](#several-connections)). It starts
  `openvpn\openvpn.exe` in its own folder, which the [installer](WINDOWS_INSTALLER.md) puts there, in a job that ends the
  process when the service ends, however that happens.
  Processes are never found or stopped by their id.
- **Who may use it.** Members of the local group `PassTunnel Users`, and SYSTEM, which can do everything on the computer anyway. Nobody else, administrators included. The service looks at each request
  who is in the group now, so somebody who was just added connects without signing out. See [Who may ask](#who-may-ask). A session belongs to the user who started it; another member can neither see nor stop it, nor connect meanwhile.
- **Signing out** of Windows ends the user's sessions, because the next user could neither end them nor connect. See
  [When the user signs out](#when-the-user-signs-out).
- **Pipes.** There are two, for one and the same service. Their names are below `ProtectedPrefix\Administrators`, where only administrators can
  create pipes. Remote and anonymous clients are refused by the pipe itself. The client checks that SYSTEM owns the one it has opened before it sends
  anything, and lets the service learn who it is but not act as it.
- **Adapters.** The installer creates four for this service, `PassTunnel`, `PassTunnel 2`, `PassTunnel 3` and `PassTunnel 4`, one for each session. The service makes none, and takes only those in the installer's record, by their GUID: an adapter that merely has one of these names is not used. If something else is using one, it is left
  alone and the connect is refused. The service changes who may open it only if `openvpn.exe` could not ([Few rights](#few-rights-for-openvpn)).
- **Address.** OpenVPN sets none (`ifconfig-noexec`, `route-noexec`, `script-security 0`). It reports the server's address
  and MTU, and the service sets them. The address must be private, its network between /16 and /30, and it may overlap
  no route of another adapter except a default route, nor contain the VPN server.
- **Routes and DNS.** The service sets them too, with Windows' own functions: no script, `netsh` or PowerShell. See
  [Routes](#routes) and [DNS](#dns).
- **"Connected"** means that OpenVPN has finished, the address is Preferred, Windows chooses the tunnel adapter and
  that address for the tunnel's network, and routes, DNS and the filter are in place. If something else takes one of them away for
  3 seconds, the session **ends** with `route_lost`, `dns_lost` or `filter_lost`. Setting it again could go on for ever against another
  program, and after a move to another network the same routes can be wrong. Connecting again is up to the user, or to the app if the profile [says so](WINDOWS_APP.md#a-lost-connection). The DNS settings
  of the adapter itself are not watched.
- **Cleanup.** Every setting is in a journal, on disk, before it is made: the address, each route, the adapter's DNS and the rule for
  names. The service undoes them one by one, the last first, when OpenVPN exits for any reason, when the service stops, and when it
  starts again after a crash or a restart of Windows. It undoes only what is in the journal. A line that was cut off belongs to a setting
  that was not made yet, and is ignored. While something cannot be undone, the journal stays and connects are refused. What went away with
  a deleted adapter counts as undone. So does a rule for names once its key is deleted, even if the DNS client cannot be told; on
  connect that is an error. When the service starts, it also deletes rules with its own prefix, `PassTunnel-`, that the journal does not have.
  After a crash this waits for the next start of the service, so the installer has to let Windows restart it at once.
- **Files.** Logs and the journal are in `state` below the install directory, where standard users can create nothing.
  Access is for SYSTEM and administrators only. The service does not start if the folder is a link or has another owner or
  access list, nor if its own directory or library can be changed by others.

### Several connections

One user can have up to four profiles connected at once (issue #455), or fewer if there are fewer adapters. Each is a session of its own, with an adapter, an `openvpn.exe`, a journal (`journal.json`, `journal-2.json` and so on)
and a log (`openvpn.log`, `openvpn-2.log` and so on). Everybody else gets `in_use` until the last of them is over.

What two sessions both touch goes through one place, `Connections`. A session looks at Windows' network, decides, and sets what it needs, or undoes all of it, while no other one does the same.

- **The end of one changes nothing of the others.** Two sessions can need the very same route, past both, to a VPN server they share. It is counted, and goes with the last of them. After a crash the service undoes every journal,
  also the one of a version before that knew one connection, before anybody can connect.
- **Networks.** What a session has, it keeps: a network that two VPNs have stays with the first, and `leftOut` of the second says so. If one is inside the other, the narrower one is the exception to the wider one, whichever came first, as Windows
  itself decides. The server and the DNS servers of another session never get into a tunnel by the route of a new one.
- **Two addresses in one network** do not work, because Windows could not tell where a packet for it goes. The connect ends with `address_conflict`, also if the VPN's own network has the other one's server, DNS server or any of its routes in it.
- **All traffic** can go to one VPN only. A second one ends with `full_tunnel_conflict`. Beside a VPN with all traffic, a split one keeps its networks and names, whichever came first.
- **Much of the internet** is nearly all traffic. Beside a VPN with all traffic, the routes of another one together may have at most as many public addresses as one /8 (16,777,216), each counted once. More ends with `full_tunnel_conflict`,
  whichever came first. This limit is for each session, not for all of them together: beside a VPN with all traffic, three others can have three times a /8. What counts are the routes that are set, not those in `leftOut`. Not public are 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.0.0.0/24, 192.0.2.0/24, 192.168.0.0/16, 198.18.0.0/15, 198.51.100.0/24, 203.0.113.0/24 and 224.0.0.0/3.
- **Routes past the tunnel** (`net_gateway`). A server may want some networks to go outside its tunnel. Such a route lies on the adapter of the network the computer is in, and would take traffic out of any tunnel. So beside other sessions:
  - it is left out if one of them has all traffic, or if it has an address in common with a network, a route or a DNS server of one of them;
  - a VPN with all traffic does not come up beside a session that has such a route (`full_tunnel_conflict`). Only a route to the one address of its own VPN server does not count, as it needs that way itself. One to the server of a third session does count, because it would still be there after that session;
  - a route into the tunnel is left out if it has an address in common with such a route of another session. A DNS server in it is left out too (see below). If the VPN's own network has such a route in it, the connect ends with `address_conflict`.

  Alone, a server decides itself what goes past its tunnel, as before.
- **DNS servers.** A narrower network of another VPN can also take the address of this VPN's DNS server. Then this VPN has no DNS server: with it, its names would be told to the other VPN. A DNS server of a split tunnel is left out, and named in
  `leftOut`, if another session has a route to it, or a route past its tunnel for it, or if it is the VPN server of another session and only this tunnel would lead to it. It is not in `tunnel` either, and without another one the names are asked as before the connect. It does not
  come back when the other session ends, only with the next connect. A DNS server that no session names may still be asked through a VPN with all traffic, like the rest of the internet. For a VPN with all traffic, a DNS server that is not reached through its own tunnel
  is no DNS server, and without another one the connect ends with `dns_not_reachable`.
- **The way to a VPN server** can lead through the tunnel of another session, if that one has the server's network or all traffic. When that session ends, the service sets the way that Windows has without it. OpenVPN's packets then come from another address, and
  it is up to the server whether the session goes on. If not, it ends with `server_lost`. When a session that still connects goes on to another server, the ways of the others to the one before go at once.
- **Names.** Each session has its own rule. A name that another session has, or that is below one, stays there. If two want every name, the first gets it. The second gets only the domains and search domains its server names.
  A session that has every name keeps the domains and search domains that its server names as well: they are in its rule beside ".", so a later session gets neither them nor what is below them, and a wider name of a later one leaves them out. Beside such a session, a name without
  a dot (`com`) is left out, except `corp`, `home`, `internal`, `intranet`, `lan`, `local` and `private`. If the session with such a name came first, it keeps it, and `leftOut` of the one with every name says so. Names such as `co.uk` are not recognized.
  A session with all traffic and a DNS server has every name and its own ones in this sense, also when an earlier session had the rule for them: once that one is over, they are asked at the full tunnel's adapter, and no later session gets them.
- **The filter** is one for all sessions. If one of them has all traffic, DNS is let through every tunnel of ours and nowhere else, and each VPN server stays reachable for `openvpn.exe`. An exchange of the rules is one step for Windows, without a moment without them.
- **The driver's name** (`\\.\ovpn-dco`, [below](#few-rights-for-openvpn)) can be opened by one program at a time, like an adapter. So the service looks at an adapter and starts `openvpn.exe` for one session after the other, 20 seconds at most.
- **Setup and updates.** Each session has `openvpn.log` open to write from its first moment to its last, whichever log it writes. So [the installer](WINDOWS_INSTALLER.md#by-itself) sees with one look whether there is any, and no session can begin while it holds that file.

In run 51670574875 four `openvpn.exe` carried traffic at the same time as LOCAL SERVICE, with ovpn-dco 2.8.15 and with 1.3.3. Each was stopped and killed, and its adapter restarted, while the others went on.
In run 51699999987 on 2026-12-25 all 86 steps passed, with 844 of 844 policy checks, among them the ones with [several sessions](#checks) of the service itself. In run 51680798279 the server behind the tunnel of another session answered again 0.5 seconds after that one ended.

### Who may ask

Windows puts the groups of a user into the access token at the sign-in and never changes them there. So a token does not know who was added since, nor
who was removed. The service therefore decides about each request by itself, from what Windows says and never from what the client says:

1. It reads the message, but looks into nothing in it.
2. It takes the client's token from the pipe: the user, the groups and the restrictions.
3. It asks Windows for the members the group has now (`NetLocalGroupGetMembers`, security identifiers only). The request goes on if the user is one of them, or SYSTEM. If not, the
   message is wiped and the reply is `not_a_member`.

- **Groups in the group**, such as one of a domain: the client goes on if such a member is among the enabled groups of its token. Only the domain's server knows who
  is in it, and that is often reached through the VPN alone. So somebody who is added to or removed from *that* group needs a new sign-in. If an administrator takes the whole group
  out of `PassTunnel Users`, that counts at once.
- **`PassTunnel Users` in the token counts for nothing.** It can be from before a removal.
- **If Windows does not say** who the members are, the request is refused with `membership_unknown`. If there is no group of that name, nobody is a member.
- **Programs with fewer rights than their user** get `restricted_client`: with a list of restricting SIDs, in an app container, below medium integrity, or with
  the user or our group for refusals only. Windows would look at that itself at a pipe that names the group, but the list of members is about the user alone.
  The usual program of an administrator, without an administrator's rights, is not meant.
- **The session of somebody who is removed** ends within about 5 seconds, with the reason `not_a_member`: that user could not end it any more. If Windows
  does not say who the members are, it goes on, and requests are refused.

**Why two pipes.** Somebody who was just added has a token like a stranger's, so a pipe for them has to be open to strangers.

| Pipe | Who can open it | Connections |
|---|---|---|
| `PassTunnel` | whose token has the group | 8 for each user, 64 in all |
| `PassTunnelNewMembers` | everybody who is signed in at a screen or by Remote Desktop (`INTERACTIVE`), with medium integrity or more | 4 for each user, 16 in all |

The client tries the first, and the second only if Windows refuses it there. The decision above is the same at both. With one pipe for all, strangers could take
the connections of everybody who uses the VPN. This way they can only take those of people who were added since their last sign-in. Services, scheduled tasks
without a sign-in and app containers cannot open the second one, nor can `openvpn.exe`. A client may read and write, but not make another instance of either pipe.

**Clients that never close their end.** By Microsoft's documentation, Windows keeps an instance of a pipe as long as the service *or* the client has it open. So the service disconnects each client
before it closes its own end, also when it stops. After that a client's handle holds nothing: 320 kept handles stopped neither the service nor its next start. A service that is killed cannot disconnect
anybody. But run 51017279342 showed that Windows frees the name of a pipe as soon as no server has it open, whatever clients keep: right after a server was killed or had closed its end, and after the
service was killed with clients still connected. The next one got both names at its first try.

**A name that is taken** is never shared: the service only takes a pipe it makes first. If the first name is taken, the service does not start (exit code 4). Windows restarts it by itself only after a
crash, so it then stays stopped until it is started again. Without the second one it runs, and tries again every 5 seconds. A pipe that fails later is made again in the same way, which has to wait until
the service's own clients on it are done. Neither ends a tunnel. While the second pipe is missing, somebody who was added since the last sign-in gets no answer. The client then says
`no_pipe_for_new_members` and not that the service does not run, and the app says what helps.

What a hostile standard user on the same computer can do, who is not in the group:

| | Before | Now |
|---|---|---|
| Connect, disconnect, read the state | no | no |
| Open a pipe of the service | no | the second one: send up to 256 KiB, which are wiped unread, and get a refusal |
| Keep members from connecting | no | only those added since their last sign-in, with several accounts together or by opening it without a pause |
| Keep the service from starting, or end it | no | no |
| Pretend to be the service | no | no |
| Go on after a removal from the group | until the next sign-in | no |

### Config

The service checks every config with `PassTunnelServiceCore`, whatever the app checked before, and runs the sanitizer's output
as it is. The prototype accepted a short list of directives and wrote the config anew. That is gone: it would be a second
set of rules, and would refuse profiles that the app accepted on import. What remains on top of the sanitizer:

- **Options that act on Windows only.** `block-outside-dns`, `register-dns`, `ip-win32`, `disable-dco` and others like them would
  change something outside the tunnel or replace what the service does. Many profiles have them, so the service turns
  such lines into comments instead of refusing the profile. The Swift library names the lines (`OVPNWindowsOptions`), because it
  splits a line as OpenVPN does; a second tokenizer in C# had missed some spaces. On the Mac these options have no effect either, or
  OpenVPN does not know them. `route-delay` is one of them (issue #437): with it OpenVPN first waits until the adapter has the address (`test_routes` in route.c), and
  only then sends the `>UPDOWN` from which the service learns the address to set (`do_route` in init.c). Both wait for each other, until OpenVPN gives up after 30 seconds and says
  `CONNECTED,ERROR`. In run 51331460492 every connect with it failed, over UDP and TCP, and every one without it worked. A server's `route-delay` is dropped like every push that is not accepted (below). The app shows them from the same list before it stores a profile. `dns`, `dhcp-option` and `pull-filter` become comments too, but the service follows them itself.
  Options that change the form of OpenVPN's log go, because the service reads it. `cryptoapicert` is refused, because OpenVPN would look in the machine's
  certificate store, and so is `block-local`, which cannot be left out without exposing what it is meant to protect.
- **The command line.** After `--config`, so that it wins: no scripts, no network settings, the adapter, one try for each server, log
  level 3 without `mute` (below it DNS would be missing, from 4 on the log has the session token), and the sanitizer's `--tls-version-min`.
  `--single-session` is for a connect that starts while the network is slow. Over UDP, OpenVPN asks again when no answer came for one or two seconds. A server from 2.6 on
  keeps nothing until the client's second packet, and makes its session id from the client's address and the time, a new one every 30 seconds (`calculate_session_id_hmac`
  in ssl_pkt.c). If both answers come late and have two ids, OpenVPN 2.7.10 takes the first, answers it, and then goes over to the second (`tls_pre_decrypt` in ssl.c), but the server stays
  with the first. Every packet of it is then an `Unroutable control packet`, until the connect ends with `timeout`. With the option the second answer is dropped.
  It has a price: if the network is away for all of `hand-window` (60 seconds) just when the encryption is renewed, OpenVPN no longer goes on with the old key and the session ends,
  as it does after every outage longer than `ping-restart`.
- **Pushed options.** OpenVPN uses only those in `OpenVpnArguments.AcceptedPushes`, where the Mac accepts all but `verb`: what is not
  handled must not have an effect. The profile's own `pull-filter` lines come first and can only narrow that. `route-nopull` drops
  the server's routes and DNS and keeps the profile's.

The config goes to OpenVPN through a pipe (`--config stdin`), so the private key is never on disk. The Mac's helper writes it to a
folder only root can read.

### Limits

- A config has at most 128 KiB; the Mac allows 1 MiB. The slowest one took 0.35 s on a Mac.
- Each user has four config checks at a time, and all users together eight, and a number of connections to each pipe ([Who may ask](#who-may-ask)). A client has 5 seconds to send its
  request. A connect that is refused because of the sessions that are there is refused before its config is looked at.
- Of what OpenVPN says, the service keeps the few variables it needs, at most 64 characters each, and at most 1 MiB that it has not
  handled yet. More ends the session.
- A session has at most 1024 routes, 8 DNS servers, 16 domains and 16 search domains. More ends the connect, with `route_not_allowed` or
  `dns_not_allowed`. The profile has at most 50 pull filters of 100 characters.

### Routes

OpenVPN reports the server's address and the routes, those of the server and of the profile alike, next to the tunnel's address
(`>UPDOWN:ENV`). `RoutePolicy` decides about all of them before the first is added.

- **One route that cannot be used is left out**, as on the Mac, and the reply names it with the reason in `leftOut` (20 at most, then
  how many more, each once). That is a network this computer is in or a part of it, one inside any route of another adapter but the default route, also in
  parts and whatever its next hop, loopback, link-local and multicast, a gateway that is neither the VPN's nor the present default gateway, and IPv6.
  A route to the VPN server alone is left out too, but nobody misses it: it must not go into the tunnel, and the way there is seen to below. So only `service.log` has it, beside everything else that was not set.
  A wider route than another adapter's is added: the narrower one still wins, so that network stays reachable. So beside
  the tunnel of another program, that one keeps its networks, and ours gets the rest. Among our own it is [a little different](#several-connections).
- **The way to the VPN server.** If a route contains the server's address, the service first adds a route to that one address through the
  gateway Windows uses for it now. If there is none, the connect ends with `route_conflict`.
- **All traffic** (`redirect-gateway`, or routes that together cover all addresses) is `0.0.0.0/1` and `128.0.0.0/1`, added last. A
  default route is never added, changed or removed. Whether it is all traffic is decided before any route is left out. If another adapter has a
  route wider than /8, as another VPN with all traffic would, or routes that together cover everything, the connect ends
  with `route_conflict`. Networks this computer is in stay reachable, as on the Mac.
- `block-local` is refused, pushed or not: it asks for a protection the service does not give. Metrics are ignored, as on the Mac.
- **OpenVPN cannot read a route**, for example one with a name that does not resolve: it then reports none at all and goes on. The service
  sees that in the log and ends the connect with `route_not_allowed`. On the Mac only that route would be missing.

### DNS

On Windows OpenVPN does not report DNS to the management interface. The service lets its pull filter drop those options, and reads
them in OpenVPN's log, which has each dropped option on a line of its own. The lines are matched from the time at their start to their end, because
the server chooses much of the text in the log. The same log has the server's whole message. If that is missing, or has a DNS option that has
no line of its own, the connect ends with `openvpn_not_supported`: a later OpenVPN with other words must not look like a server without DNS. `DnsPolicy` reads them as on the Mac and Linux:

- Without a server, DNS stays as it is. `dns` comes before `dhcp-option`. Of several `dns server`, the first that plain DNS on port 53 reaches
  is used; if there is none, the connect ends with `dns_not_supported`.
- **Every name goes to the VPN's servers, unless the server names domains** with `resolve-domains`: then only those and what is below
  them. `DOMAIN` and `DOMAIN-SEARCH` are only search domains, as on the Mac.
- An address or domain that is not one ends the connect with `dns_not_allowed`. Servers with an IPv6 address are left out. If the server names no
  other, the connect ends with `dns_not_supported`.

The service makes a rule in Windows' Name Resolution Policy Table (NRPT), which sends names to certain servers and no others. DNS servers on
the adapter would not do: Windows asks the servers of all adapters. The rule is in the registry, where OpenVPN's own service for Windows puts
its rules, below a key with a new name each time. The key `DnsPolicyConfig` that holds the rules stays, empty, if it was not there.

**Rules of others** are never changed, and win:

- A name that is, or is below, a name another program has a rule for stays with that rule, and `leftOut` says so. The adapter's servers and
  search domains are only set if at least one name is left for the VPN.
- If **group policy** has such rules, Windows uses only those. So no name goes to the VPN: in a split tunnel the reply has "DNS as before" and
  names each domain in `leftOut`. The service does not write among the rules of group policy. They belong to the administrator, and a rule put
  there was not used in the first run, although the service had asked Windows to apply the policies again. OpenVPN's own service
  sends an undocumented notification in that case.
- A full tunnel that would get no name at all ends with `dns_conflict` instead, because the filter blocks the other servers.

If every name goes to the VPN, the adapter gets the servers and search domains as well. They are set after the rule and removed before it, so
that Windows does not ask other servers for names it makes with the VPN's search domain. One question still gets out: six times in the third run,
mostly within seconds of the end of a full tunnel, Windows asked the ordinary server for the domain controller of that domain
(`_ldap._tcp.dc._msdcs.corp.example`).

#### Search domains

With `resolve-domains` (outside a full tunnel) the adapter gets neither, and `leftOut` names each search domain. So `intranet.corp.example` works and
`intranet` alone does not. Windows could ask servers on the adapter for all other names. The search domain alone, without servers, was tried in the first two runs:

- Windows did use it. It asked for the short name as `n8104275.corp.example`, at the VPN's server only, and had the answer after 1 ms.
  But the lookup did not return to `curl` within 3 seconds, although with the whole name `curl` was connected 10 ms after the answer. That was
  probably the proof's own doing: Windows also asks with the runner's suffix, and [nobody answers that there](#short-names-in-the-proof).
- **Names of others went to the VPN.** Windows adds the domain to every short name, also to `wpad`, by which it looks for a proxy: it asked for
  `wpad.corp.example` right after each connect. A server that answers could name a proxy for web traffic that is not the VPN's.
- **The VPN's names went elsewhere.** At the end of the session Windows asked the ordinary DNS server for `wpad.corp.example`, just
  when the service removed first the rule and then the search domain.

The other place is the list for all adapters (`SearchList` in the registry). OpenVPN's own service adds its domains there only if that list, or the
one of group policy, is already in use. Otherwise it uses the adapter, and gives it the DNS servers too, also with `resolve-domains`. A list for all
adapters would send the same names to the VPN. It also belongs to others: nothing keeps another program from changing it between reading and
writing, so it could not be restored without the risk of losing such a change.

### Nothing past a full tunnel

When all traffic goes into the tunnel, `TunnelFilter` blocks two things on their way past it:

- **DNS**: port 53 over UDP and TCP, except through the tunnel and those of the user's other sessions, to this computer itself, and from the service's own `openvpn.exe` to a VPN server that uses that port. This is
  what `block-outside-dns` does, but always, not only when a profile asks for it.
- **IPv6**, which the service does not carry: all of it except to this computer, link-local addresses and multicast, without which Windows
  cannot find its neighbours. It is also blocked when a server only wants all IPv6 in the tunnel (`redirect-gateway ipv6`, or routes that together cover `2000::/3`).
  Many programs use one socket for both kinds of addresses, and Windows can show IPv4 to the IPv6 filters then, as `::ffff:a.b.c.d`. That is
  let through, except for DNS.

The filters are in a *dynamic session* of the Windows Filtering Platform, at the layer where Windows allows a program to connect. Windows
removes them by itself when the service closes the session or ends in any way, so they cannot outlive it and need no journal. The other ways
are worse: rules of Windows Firewall stay after a crash and can be switched off by a policy, turning off IPv6 or the DNS of other adapters
changes settings that are not the service's, and a driver would be far more than this needs. The filters come before the routes and go last.

This is about connections that this computer makes. One that comes in over IPv6 is still accepted and answered over IPv6: blocking those too
could cut off an administrator who works on the computer that way.

Three things follow. A DNS server that is not reached through the tunnel cannot be used, and if there is no other, the connect ends with
`dns_not_reachable`. If the server names none at all, names do not resolve, and the reply says so. And `resolve-domains`
has no effect in a full tunnel: every name goes to the VPN, because the other servers are blocked.

DNS over HTTPS and names on the local network (mDNS, LLMNR) are not blocked, as with `block-outside-dns`. A program that chooses the
address of another adapter by itself can still go past the tunnel with anything else over IPv4, as on the Mac.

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

### What it says about a connection

With `connect` the app says which profile it is (`profileId`: up to 64 small letters, digits and dashes). The service only gives it back, to the same user. It is no path and gives no right.

- **Each user hears only of their own.** While somebody else is connected, `status` says `disconnected`, and nothing of the other's connection, profile or past. Only `connect` has to say `in_use`, and the app then says that
  another user of this PC is connected.
- **The app can name the session** (`sessionId` with `connect`: 32 small hexadecimal digits, made at random). So it knows its own from the start, and can end it while it still connects. A `disconnect` that comes before the service has made the session
  gets `not_connected`. Without the field the service makes a name, and never the same twice. Any other text, and the name of a session or an end that the service still knows of the same user, is a `bad_request`. One that it no longer knows is accepted again, so an app has to make a new one each time. The name gives no right: whose a session is depends on the user alone,
  and the answers are the same whether or not another user has the name.
- **The last end** (`lastEnd`) is kept for each user until the service stops, and with `all` the last one of each profile (`ends`, 64 at most), in memory alone. In `ends` each has the `detail` of the reply that ended it. It can have words of the server in it, so the app may not show it as it is.
- **`status` with `all`** has every session of this user in `sessions`, the oldest first, each as the reply about that one. Without it the reply is about the oldest.
  A message has 256 KiB at most. If servers have sent so much text that all of it does not fit, the oldest details in `ends` go first, then all of them, then what the reply itself says about the oldest session, and last the details and `leftOut` of the sessions, which is cut to its first entry. The routes and names in `tunnel` always stay.
- **Another version.** The installer replaces app and service together, with the app closed. An app that sends no `profileId` is older than these fields and gets replies without them. The app skips what it does not know
  in a reply. The service refuses a request with something unknown in it, before it looks at anything.

A reply has a `code`, and for people a `detail`. What the app has to know besides has a field of its own:

| Field | |
|---|---|
| `reason` | with `connect_failed` and `disconnected`: `requested`, `signed_out`, `not_a_member`, `timeout`, `server_lost`, `openvpn_exited`, `openvpn_not_started`, `address_changed`, `route_lost`, `dns_lost` or `filter_lost` |
| `line` | with `config_not_allowed`: the number, the directive and why. Not if it is about the profile as a whole |
| `tunnel` | with `connected`, also as the answer to `status`: address, routes (`0.0.0.0/0` alone for all traffic), DNS servers and the names they are for |
| `leftOut` | with `connected`: what the session does without and the user can miss |
| `profileId` | with `connecting` and `connected`: what the app called the profile |
| `since`, `connectMilliseconds` | with `connected`: when it came up, and how long that took |
| `lastEnd` | how this user's last session ended: `profileId`, `at`, `code`, `reason`, `signInSent`, and `connectMilliseconds` if it had come up |
| `sessionId` | with `connecting` and `connected`, in the reply to the `connect` that made the session however it went, and in each of `ends`: the name of this one connection. `disconnect` can carry it, and then ends no other: the answer is `not_connected`. Without it, `disconnect` ends all sessions of this user |
| `sessions`, `ends` | only with `all`: see above |
| `anyConnectProblem` | only with `all`: why the installer has left no adapter for AnyConnect, `other_driver` or `not_added` as [below](#cisco-anyconnect), so that nobody signs in for nothing. It comes from the installer's record alone. An adapter that has gone since is only noticed by `connect` |
| `signInSent` | see below |

| Code | |
|---|---|
| `not_a_member`, `membership_unknown`, `restricted_client` | this client may ask for nothing ([Who may ask](#who-may-ask)). Nothing was looked at |
| `no_pipe_for_new_members` | from the client, not from the service: it runs, but its second pipe is missing. Nothing was sent |
| `already_connected` | this profile is connected, or the request names no profile and the user has any session |
| `too_many_connections` | each adapter has a session |
| `in_use` | somebody else is connected |
| `full_tunnel_conflict` | both VPNs carry all traffic, or one does and the other has more public addresses than a /8 or routes past its tunnel ([Several connections](#several-connections)). `detail` is the `profileId` of the other session and nothing else |
| `address_conflict` | the VPN's own network overlaps that of another session, or has its server, DNS server or a route in it. `detail` as above |
| `updating` | an installer is at work and may have to stop the service again. It ends with the installer |
| `sign_in_refused` | the server refused, with its reason if it gave one |
| `sign_in_expired` | the server asked for a new code, or no longer accepts its session token |
| `sign_in_unavailable` | the server could not check the sign-in now (`AUTH_FAILED,TEMP`) |
| `credentials_missing` | the profile wants a sign-in and none was given |
| `credentials_not_supported` | OpenVPN wants something else: the password of a key or of a proxy |
| `adapter_missing` | there is none of the adapters in the installer's record, or it has no driver any more. Installing again makes them |
| `adapter_in_use` | another program has the adapter open |
| `driver_not_supported` | the adapter's driver, or the one that runs, is a version PassTunnel does not work with. Another program's installer can bring one at any time |
| `adapter_not_usable` | Windows does not let `openvpn.exe` open the adapter, even after the service gave it an access list, or OpenVPN does not find the driver, even after the adapter was restarted |
| `connect_failed`, `disconnected` | anything else, with a `reason`, and in `detail` what OpenVPN says, or with `timeout` how far it got: `waiting for the server`, `signing in`, `waiting for the server's settings` or `setting up the adapter` |

`signInSent` is in every reply that ends a session, whatever ended it. If it is false, the app can use the code again. OpenVPN does not
tell when it sends the sign-in, and logs its first line about the encryption only after the server's answer to it. So the service
goes by the state `AUTH`, which comes with the server's very first packet: from there on it says "sent", also if the server was too
slow or its certificate was refused. It says "not sent" only if OpenVPN has ended by itself without that state.

### Cisco AnyConnect

`connect` has a second kind (issue #458). In place of `config` it has `anyConnect`, what [the program](WINDOWS_CONNECT_PROGRAM.md) gave the app at the end of the sign-in:

| Field | |
|---|---|
| `host`, `port` | the server of the profile. As in the program, the last part of a name cannot be a number: Windows reads `127.1` as an address |
| `address` | the address the sign-in was connected to. The tunnel goes there and nowhere else |
| `pin` | the server's key, `pin-sha256:` and 44 characters |
| `cookie` | the session, as Base64 like every secret here. 8 to 4,096 bytes |
| `udp` | `false` for TLS alone. Without it, DTLS as well if the server has it |

`profileId` is required, `sessionId` is as for OpenVPN. A `config`, `username`, `secret` or `oneTime` beside it is a `bad_request`: **the service gets no password and no code of such a server**. So is a value that breaks a rule of
the program's page. `detail` has the name of the field then, never its value.

`signInSent` says whether the cookie went to the server, or may have. If it did, the session is over with the connection, however that ended: a new connection needs a new sign-in. If it did not, the app can
connect with the same cookie again.

One connection of this kind is up at a time, beside OpenVPN ones, and at most four in all. Codes and reasons besides those above:

| | |
|---|---|
| `anyconnect_connected` | this user has one already. `detail` is its `profileId` and nothing else |
| `adapter_missing` | also when only the adapter for AnyConnect is not there. OpenVPN can work all the same. `reason` is `other_driver` if another program's tap-windows6 is in the way: that program has to be updated first, and then PassTunnel installed again. Otherwise it is `not_added`: install PassTunnel again |
| `address_not_allowed`, `route_not_allowed`, `dns_not_allowed` | the server wants something that no VPN gets, as with OpenVPN |

| `reason` with `connect_failed` or `disconnected` | | What the user can do |
|---|---|---|
| `session_refused` | the server does not know the session any more | sign in again |
| `server_ended` | the server ended it. `server.message` has its words and `server.limit` is `session` or `idle`, if it said so | sign in again |
| `server_lost` | the connection broke and did not come back within 90 seconds | sign in again |
| `settings_changed` | after a break, the server gave another address or other networks | sign in again |
| `key_changed` | the server has another key than at the sign-in, `server.pin`. The cookie was not sent | look at the new certificate, by a new sign-in |
| `no_connection` | nobody answers, or the encryption does not come about. The cookie was not sent | try again |
| `server_refused` | the server answers, but gives no tunnel. `server.message` has its words, if any | ask who runs it |
| `bad_settings` | what the server says about the tunnel cannot be used | ask who runs it |
| `program_failed` | the program ended without a reason, or said what it must not | look at the log |

`timeout`, `requested`, `signed_out`, `not_a_member`, `route_lost`, `dns_lost` and `filter_lost` are as for OpenVPN. While `connected`, `reconnecting` is true as long as the connection to the server is broken and the program tries the same session again;
routes and DNS stay, so nothing goes past a full tunnel. `expires` is when the server ends the session, and `tunnel.excluded` has the networks that go past the tunnel. The service never signs in again by itself, for it
cannot: that is the app's part.

### Tunnels of Cisco AnyConnect

`connect\passtunnel-connect.exe` carries the tunnel ([WINDOWS_CONNECT_PROGRAM.md](WINDOWS_CONNECT_PROGRAM.md)), as `openvpn.exe` does for OpenVPN: the service starts it with the [same few rights](#few-rights-for-openvpn), and sets the address, routes, DNS
and the filter itself. The app has signed in before, as the user. All that is said above about users, several connections, cleanup and updates holds for it. What is different:

- **The program is trusted no more than the server.** It reads what the server sends, so a flaw in it is the server's to use. The service takes its words only in the form of the contract: `started` first, `up` once, every field with its type and within its limits,
  at most 128 KiB for a line. Anything else ends the session with `program_failed`, and so does saying more at once than the service keeps (a million characters). Whatever a program says, at worst it ends its own session, never the service with the others. Events and fields that the service does not know are ignored. What `up` says then goes through the same rules as what an OpenVPN server pushes.
- **The adapter** is `PassTunnel TAP`, one of the driver tap-windows6, because the library of the program cannot use one of ovpn-dco. The installer writes its GUID down (`TapAdapter`), and the service takes no other. If the installer could not make one, or a broken one would not go,
  `TapProblem` in its record says why, and counts more than the GUID. The driver itself would let everybody open it. The installer closes it for all
  but SYSTEM and administrators, and before each session the service lets LOCAL SERVICE read and write as well. That list goes when the device starts again. If somebody else has the adapter open, the connect ends with `adapter_in_use`.
- **The address** is set alone, as a /32, with no network around it. It must be private like OpenVPN's. The network that the server takes its addresses from is a route like the others: a narrower network that
  this computer is in stays here. But an address that is itself in a network of this computer, or of another adapter, ends the connect with `route_conflict`, because then the two would be the same place.
- **The routes** have no next hop. `include` goes into the tunnel, and so do the network of the address and the DNS servers of a split tunnel. `exclude` goes past it, to the default gateway of the computer, with the rules for [routes past the tunnel](#several-connections); a network in
  both stays outside. With several default routes it is the one that Windows uses to the server, or the one with the lowest metric if the server is reached by another route. There can be 1,024 networks in `include` and 1,024 in `exclude`, as in the contract. What the service adds does not count. What would not go into the tunnel anyway is not set. `/0` and, with all traffic, `/1` are refused.
- **DNS.** With `names`, the server's DNS servers get those names and the default domains. Without, they get the default domains, and if there are none, or with `all_names`, every name. A DNS server of a split tunnel that would be asked past the tunnel is left out: the server
  meant it for the tunnel. At most 256 names and 64 domains.
- **The filter** lets `passtunnel-connect.exe` through to its one server, at its port by TCP and UDP, and at the port the server names for DTLS by UDP. Neither program gets to the server of the other by it. IPv6 is not carried: beside a full tunnel it is blocked, as with OpenVPN.
- **A break.** The program connects again with the same session, up to 90 seconds. Address, routes, DNS and the filter stay. Other settings than before end the session, because nothing of what is set would be right.
- **The cookie** is as good as a password until the session ends. It goes to the program through its standard input, and the service wipes its own copy right after. To find it in what the program says, the service keeps its length and hash alone. It is replaced by `[removed]` in the
  log and in the server's words, and a name that contains it is refused. A server that wants its own cookie in our log can still spell it backwards.
- **The server's words** go to the owner in the reply (`server.message`). They can repeat what was typed at the sign-in, and the service never had that, so it could not find it in them. Where an event has them, `connect.log` has `[not logged]`, also for a banner, and `an event that cannot be read` for one that is broken, and `service.log`
  has only the reason and the limit. Nothing that a server or a program says can look like an entry of that log: only the time begins a line there. A `log` line of the program is still written as it is, without the cookie, and can quote the server: only the program knows where in it the words are.
- **The end.** The service closes the program's standard input, so that it can tell the server, and gives it 6 seconds. Only when the process is gone are the settings undone.

`connect.log` and `journal-tap.json` are its files in `state`. `openvpn.log` is open during these sessions too, as the sign for the setup.

In run 51762133210 on 2026-12-25 all 28 steps passed, with 1187 of 1187 policy checks. The real program went to ocserv 1.2.4: a split tunnel, split DNS and all traffic, each alone and beside OpenVPN in both orders, a break of the connection, and a server that ended the session, had another
key, was not there, sent settings that it may not, or fell silent for good.

In run 51773866310 on the same day all steps passed, with 1202 of 1202 policy checks. New in it: the app hears why the installer has left no adapter, and an adapter that everybody may open is closed to users from the first session on, also after that session.

In run 51785920786 on the same day all steps passed again, with 1269 of 1269 policy checks. New in them: nothing that a program says ends the service or forges its log, the limits of the contract with what the service adds, and which way goes past the tunnel. Two default routes at once are in the policy
checks alone. The proof of OpenVPN passed with the same service (51785920268).

### Updates

With `update` a member can have a newer PassTunnel installed without a question of Windows (issue #449). [The installer's page](WINDOWS_INSTALLER.md#by-itself) has the request, the replies and the steps. What a member gets with it is one thing: a version that our key has signed and that is
newer than the installed one. What a hostile one could try:

| | |
|---|---|
| name a file, a folder, a program or an argument | there is no field for it. The version and the hash come from the signed text, the session and the SID from the token |
| a link, a file of somebody else, or an exchange between check and start | the service opens no file of a user: the bytes come through the pipe into `state\update`, which administrators alone can open. Setup copies them to `%ProgramFiles%\PassTunnel.update`, checks the copy, and starts it without closing it |
| an older or changed version | refused before the first byte of the installer, and by Setup once more. After an installation that was cut off, it must not be older than the files that are there either |
| end the connection or the app of somebody else | refused. Nothing in this way ends an app, or a connection of anybody |
| fill the disk, or keep the service busy | only with a genuine statement that is newer; one upload at a time on the PC, as many bytes as were signed, 15 seconds without a byte or two minutes in all end it, and five in an hour for each user. The files are deleted at once, and when the service starts |
| keep others from updating | for two minutes at a time, five times in an hour. Each can still have an administrator do it |
| stop the service again and again with updates that fail | after one that failed there is an hour's pause for everybody, also after a restart of the service. Nobody is connected then |

The program that installs is no part of the service and in no job, so it goes on when the service ends. It never waits for the service's answer.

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

### When the user signs out

A session belongs to a user, and to the Windows session its program ran in when it asked to connect. Windows tells a service about sign-outs
if it asks for that (`SERVICE_ACCEPT_SESSIONCHANGE`): the control `SERVICE_CONTROL_SESSIONCHANGE` with `WTS_SESSION_LOGOFF` and the number of the Windows session. If
it is that one, the tunnel ends like after `disconnect`, with the reason `signed_out`.

Locking the screen, switching users and a Remote Desktop that is disconnected have other events. The user is still signed in then, and the tunnel stays.

**A sign-out that was missed.** The service could be starting, or the user could sign out while the config is checked. So it notes who is signed in to that Windows session
before it does anything else (`WTSQuerySessionInformation`), and asks every 5 seconds. If it is somebody else or nobody, the tunnel ends. If Windows
does not say, it goes on. Two things follow:

- A program that was started as another user (`runas`) counts for the user who is signed in there, and its tunnel ends when that one signs out.
- If the event is missed and the same user signs in again within 5 seconds and gets the same number, the tunnel stays. It is still that user's.

If the service itself crashes, the tunnel is gone anyway.

### Few rights for OpenVPN

`openvpn.exe` runs as LOCAL SERVICE, without that account's privileges and with the integrity level of a user's program
(`LowRights`). It may start no process, and inherits nothing but its two pipes. The Mac runs OpenVPN as root.

Why this works: from 2.8.6 on the driver brings an access list that lets everybody open an adapter for reading and writing
([ovpn-dco-win](https://github.com/OpenVPN/ovpn-dco-win)), and OpenVPN's own service for Windows has run it as an
unprivileged account since 2.7. A token with restricting SIDs would not work: the access list gives such tokens read access only.

**An older driver** can be there because another program brought it ([WINDOWS_INSTALLER.md](WINDOWS_INSTALLER.md#the-driver-is-shared-with-everybody)). It brings no list, so
the adapter has the one of Windows, which on some computers lets only SYSTEM and administrators. Before each session the service opens its adapter once with the
rights `openvpn.exe` will have (`AdapterAccess`). "Denied" can also mean that another program has it open. Only if SYSTEM gets in right after `openvpn.exe` could not, four times in a row, the service gives this one adapter a list and restarts it. The driver, the adapters of others and the rights of `openvpn.exe`
stay as they are. The service does it and not the installer, because it has these rights to try with, and because another installer can exchange the driver later.

**The driver's name.** OpenVPN first opens `\\.\ovpn-dco` to see whether there is a driver (`dco_available` in dco_win.c). If not, it goes on without it, and ends with "Adapter 'PassTunnel' is using
ovpn-dco driver, tap-windows6 expected". The driver gives this name to its first adapter alone, and it goes with that one, for example when another OpenVPN is uninstalled. So the service opens
the name too, and restarts its own adapter if it is missing: then the driver gives the name to that one.

Before all this it checks the version, with the same rule as the installer: what Windows has written down for the adapter, and what the driver itself says.

| The adapter's list | What a standard user's program can do with it |
|---|---|
| the driver's, from 2.8.6 on | open it while it is idle: hold it, or run a tunnel of its own, but not set addresses or routes. While a session runs, nobody else gets in |
| Windows' own, which lets everybody | the same |
| Windows' own, which lets only SYSTEM and administrators, then the service's | nothing. LOCAL SERVICE may read and write, SYSTEM and administrators may do everything |

In run 51003019954, with ovpn-dco 1.3.3 on `windows-2025`, Windows' own list let everybody in. After the proof had narrowed it to SYSTEM and administrators, the service's list worked: `openvpn.exe` connected and a standard
user could not open the adapter, also after the driver was unloaded and loaded again. If the list has no effect, the connect ends with `adapter_not_usable`. Run 51010414163 showed the same, and the rest: an adapter that another program held was
`adapter_in_use`, and nothing about it was changed. With 1.2.1 on the adapter there was no session (`driver_not_supported`). After OpenVPN 2.6 was uninstalled the name was gone, and one restart of
our adapter brought it back.

On the runner it did work: `openvpn.exe` had the user S-1-5-19, medium integrity and one privilege (`SeChangeNotifyPrivilege`), opened the
driver and carried traffic. It could even set the adapter's MTU. The service sets the MTU as well, because OpenVPN goes on if
Windows does not let it. If Windows refuses anything else of this, the connect fails. The service never falls back to SYSTEM.

### Nothing from another OpenVPN

`openvpn.exe` gets an environment made for it (`ChildProcess.Variables`), and nothing of the service's own. Three variables are there because of another
OpenVPN on the computer. If one is missing, `openvpn.exe` 2.7.10 fills it at its start with a place below the folder in the default value of
`HKLM\SOFTWARE\OpenVPN`, or below `C:\Windows\System32` without that key. Whoever can write to that folder could then have a library loaded.

| Variable | Our value, below the folder of `openvpn.exe` | What is there |
|---|---|---|
| `OPENSSL_CONF` | `ssl\openssl.cnf` | nothing: OpenSSL goes on without a configuration |
| `OPENSSL_ENGINES` | `ssl\engines` | nothing: only the options `engine` and `show-engines` would look, and no profile may have them |
| `OPENSSL_MODULES` | `ssl\modules` | nothing: the providers OpenVPN needs are in `libcrypto` |

OpenVPN leaves a value alone that is set. Only administrators can put a file at these places. An empty value is no way to say "none": the C library can lose it,
and OpenSSL then looks in the folder it was built for.

`openvpn.exe` reads one more value of that key, `plugin_dir`, and only for the option `plugin`, which no profile may have. `exe_path`, `config_dir`, `config_ext`,
`bin_dir`, `log_dir`, `log_append`, `priority`, `ovpn_admin_group` and `ovpn_service_user` belong to OpenVPN's own service, which PassTunnel neither installs nor starts.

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
| Runs OpenVPN as root; it sets addresses and routes | Runs it with few rights; the service sets address, routes and DNS |
| Full tunnel: OpenVPN also sets IPv6 routes, and nothing past the tunnel is blocked | IPv4 only; IPv6 and DNS past the tunnel are blocked |
| A route that cannot be added is a warning | A route Windows refuses ends the connect; one that breaks a rule is left out |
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

`policy-checks` has the hostile inputs, who may ask, the rules for routes, DNS and the filter, and the journal cut off at every byte. `sign-in-checks` signs in to a real OpenVPN server on 127.0.0.1 with the service's own code:
each way to add a code, a refusal, a server that asks again with and without a token, a slow one, a busy one, one whose first answers come late with
two session ids, one that is gone once it has the code, and a network that fails for some seconds in the middle. It also compares what the service reads about routes and DNS with what that server pushed. It needs OpenVPN 2.7. Neither end
has rights or an adapter, so the network of the machine is not changed.

On Windows, the workflow "Windows OpenVPN tunnel" runs `Tests/windows/run-privileged-service-proof.ps1` with real tunnels, eleven
servers, and standard users. It covers the above and what only Windows can show: who may use the pipe, planted folders and
names, a user who is added and removed while a program of theirs runs, the account and rights of `openvpn.exe`, secrets on command lines and in files, another OpenVPN on the
same adapter, and cleanup after `openvpn.exe` or the service was killed. For routes and DNS it has a network behind the server, split DNS,
a full tunnel and a hostile server. With more adapters it has up to four sessions at once: each ends, is killed or loses its server while the others go on, two start and end at the same moment, all traffic in one of them, before and after a split one,
the conflicts, a server behind the tunnel of another session, and the service killed with two. A decoy takes the place of the runner's DNS servers and writes down every question, so one that does not
go through the tunnel is seen. After every kind of end it compares routes, DNS, the rules for names and the filters with those before.

The app takes the same way, without its window ([WINDOWS_APP.md](WINDOWS_APP.md#checks)). For a sign-out a user has to be signed in, which the runner
has no second screen for. So the user signs in from the Linux machine by Remote Desktop. The step is the last one and has two minutes. If the sign-in
does not work there, it is no failure, but the last line of `evidence.log` says that it was not shown.

With a full tunnel the runner does not reach GitHub. So another process ends the tunnel after 60 seconds, whatever the script does,
and most such steps should take far less. After a failed step, `evidence.log` has the last lines of the
service's and OpenVPN's logs.

AnyConnect has the workflow "Windows AnyConnect tunnel" and `Tests/windows/privileged-service-anyconnect.ps1`. First a stand-in takes the place of the program (`connect-stand-in.cs`) and does what no server can make the real one do: it crashes, hangs, floods the service, says what it must not. Then the
real one connects to ocserv. In `policy-checks`, `ConnectChecks` has the same without Windows.

## Limits and open points

- An AnyConnect server that gives its clients public addresses is refused (`address_not_allowed`), as with OpenVPN. One whose DNS servers all have IPv6 addresses is refused, too (`dns_not_supported`).
- The adapter for AnyConnect stays open for LOCAL SERVICE, but for no user, until its device starts again. Nothing goes through it without a session.
- An AnyConnect server that falls silent is noticed late: in the proof the session ended with `server_lost` after 153 seconds. Until then the status says `connected`, and `reconnecting` once the program tries again.
- With split DNS (`names`), Windows completes short names with none of the server's domains. Each such domain is in `leftOut`.
- After the first tunnel with all traffic, Windows itself no longer has its route for broadcasts (`255.255.255.255/32`) at the idle `PassTunnel TAP`, and makes it again with the next such tunnel. The service neither sets nor removes it.
- LOCAL SERVICE is one account for many services of Windows. `openvpn.exe` shares its profile folder and its part of the registry
  (`HKEY_USERS\S-1-5-19`) with them, and can read and change what they keep there. An account of its own, such as a virtual service
  account, would end that; nobody has tried whether the driver and the management connection work with one.
- Not supported: IPv6 in the tunnel, a password for the key, a dynamic challenge, a server with a topology other than `subnet`, and what the
  ovpn-dco driver cannot do (compression, `fragment`, HTTP and SOCKS proxies, ciphers other than AES-GCM and
  ChaCha20-Poly1305). OpenVPN has another driver for the last, which would need a second adapter.
- A member of the group can keep others from connecting by holding a tunnel, also with a locked screen or after switching users. An administrator
  can end the session by stopping the service or by signing that user out.
- Until the next sign-in, a new member can be kept from connecting by others who are signed in ([Who may ask](#who-may-ask)).
- That the list of members needs no server of a domain, also when it has a member from there, is what we expect of it. No computer in a domain was tried,
  nor one with Microsoft or Entra accounts, nor an app container.
- Sign-ins that Windows treats as network logons (OpenSSH, remote PowerShell) are refused like remote clients.
- With `resolve-domains`, short names do not work (see [Search domains](#search-domains)). Otherwise the adapter's search domains do nothing if the
  computer has a list of its own for all adapters. In a full tunnel Windows asked for a short name with the suffix of another adapter only, not
  with the VPN's search domain. The server had answered the first question with an error. Whether Windows goes on after "no such name" is not known.
- Where every name goes to the VPN, the one for a proxy (`wpad`) does too, so the server can name a proxy for web traffic.
- With `resolve-domains` in a full tunnel, every name goes to the VPN's server, except those of the user's other sessions. If that server knows only its own domains, others do not resolve.
- A DNS server of a split tunnel that no route covers, also none of [another session](#several-connections), is asked past the tunnel. The reply says so, and nothing is blocked. Beside a session with all traffic the question goes into that tunnel, and to a server in a network this computer is in it is blocked.
- A hostile server of one session can take a narrower part of another session's network, as it can take any network. The app asks before it connects two VPNs whose networks overlapped when they were last connected.
- While a session goes on to the next server of its profile, `openvpn.exe` may open the driver's name just when the service looks at it for another session. That connect can then fail, and works at the next try.
- Another VPN that takes all traffic with a plain default route is not recognised as a conflict. One that uses two
  halves (`0.0.0.0/1`, `128.0.0.0/1`) or other wide routes is.
- If the disk is full at the moment a route turns out to be somebody else's, the service remembers in memory that it must not remove it. If it
  also crashes before its cleanup, it removes that route at its next start.
- A log line of OpenVPN about a route it cannot read is recognised by its words alone.
- Between the service's check that its adapter is free and the moment OpenVPN opens it, another OpenVPN could take it. The
  address is only added after the service's own OpenVPN has opened the adapter. In the prototype's run the driver refused a
  second open in both orders, so the race ends in a failed connect.
- ARM64, a real sleep and a real change of network, and an OpenVPN of another program connected through its adapter at the same time are not tested.

## The server's link in the proof

In the first run with routes, the first request through a new tunnel got no answer in three steps. The packet log shows that the tunnel
was up: the request came out of the server's tunnel adapter, and the answer went into it. But then nothing left the Linux machine, neither
the tunnel's packets nor its own DNS questions, which have nothing to do with the tunnel. That began 10 to 30 ms after almost every
handshake and mostly lasted 2.1 to 3.3 seconds, sometimes twice in a row. It is the same with `openvpn.exe` alone, without the service, and in
the runs before the service set any route.

The cause is the link of the Linux machine. When the network of the host changes, Linux' driver for Hyper-V takes the link down for two seconds
(`netvsc_drv.c`, `netvsc_link_change`). `links.log` of the second run shows it: 59 times down, each time for 2.0 seconds, and within a second
of "connected" in 27 of 31 sessions, mostly 0 to 30 ms after it. Not one of the 1578 packets the machine sent left while the link was down. `curl` gave
up after three seconds. So the proof asks two things one after the other. The first packet, sent once and right after "connected", has to
arrive at the server; that needs no answer. Then it waits until the link of the Linux machine is steady, by that machine's own account, and
asks for the page once. With that, no request to an address failed in the second run.

## Short names in the proof

Windows asks for a short name with the suffix of an adapter only through that adapter. This is inferred from the packets of the third run, not
documented. The runner's suffix is on its uplink. The decoy is entered as DNS server there, too, but it is in WSL, and the uplink has no way to
it: all 984 questions the decoy got in two runs came from the WSL adapter, and none was for a short name with that suffix. The lookup
ended after 10 seconds. In a full tunnel the rule for all names sends the same question to the VPN's server, which answered at once with an error.

So for this one step the WSL adapter gets a suffix of its own, `office.example`, as in an office. The step asks for a short name without
the tunnel, where the decoy has to see it, and then for another one with the tunnel. The decoy has to see that as well, and the VPN's server
nothing but the one whole name the step asks for on purpose, which shows that it would have written down more. In the fourth run it was so, and
`wpad` was asked for at the decoy only.

## A lost runner

Twice on 2026-12-22 a proof ended with "The hosted runner lost communication with the server", without a log or evidence (issue #418): the installer's in run 51131522118 and this one in run
51163911460. The machine freezes when WSL starts, with or without PassTunnel:

- **It was seen again with small records that left the machine every 30 seconds** (run 51186086991). One machine that only made a Linux in WSL, without PassTunnel or OpenVPN for Windows, sent nothing after the first 30 seconds. Two with
  the installer's proof went silent 27 to 57 seconds after the step had begun. WSL starts there after about 45 seconds, and the installer is first run after 104 at the earliest.
- **The first two fit.** GitHub reports a loss late: two machines that cut off their own network and one that stopped Windows with a bug check were reported 44.4 to 44.6 minutes afterwards (run 51176314085). Counted back,
  the first machine was gone about 75 seconds after its step had begun and the second about 25, each give or take a minute. The service gets its adapter after 80 seconds at the earliest.
- **All three new ones had the same processor**, AMD EPYC 9V45: 3 of 6 machines with it that started WSL froze, and none of 19 with another one.
- **Without WSL nothing froze.** Two machines, one of them with that processor, installed and uninstalled PassTunnel 40 times in about 25 minutes, with 280 sessions, 160 of them full tunnels, and with `openvpn.exe` and the service killed 80 times each.

It is a [known fault of the runners](https://github.com/actions/runner-images/issues/14938): on some of Azure's hardware the whole virtual machine can freeze when Hyper-V runs in it. No limit of a step fires on a frozen
machine. Run the failed job again: it mostly gets another machine.

If another one is lost, count back 44.5 minutes from the end of the job. If that is after PassTunnel's first step, the cause is open. A crash of Windows looks the same from outside, but the machine is back after two
minutes. A task at its start can then upload what the event log says, which worked for the bug check above.

## What the runs do not show

- ARM64, a session of an hour, and a computer other than the runner.
- Search domains in a full tunnel: nothing was found by a short name there.
- What Windows sends through the runner's uplink. The decoy sees only what comes through the WSL adapter.
- A locked screen, and switching users. Only a Remote Desktop that was disconnected is shown, and a sign-out from one.

A real restart of Windows cannot be tried on the runner. The proof imitates one: it kills the service, keeps it from starting again, removes
the routes, cuts off the journal's last line, and then starts the service. A power failure, a full disk and a DNS client that is
switched off are only imitated in `policy-checks`.
