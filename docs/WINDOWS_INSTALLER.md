# Windows installer

One file that a person downloads and runs: `PassTunnel-X.Y.Z-Windows-x64.exe` (issue #399). Afterwards the app starts and connects, and
"Installed apps" in the Windows settings removes it again. What is installed: the app ([WINDOWS_APP.md](WINDOWS_APP.md)), the service
([WINDOWS_PRIVILEGED_SERVICE.md](WINDOWS_PRIVILEGED_SERVICE.md)), the .NET and Visual C++ runtimes, OpenVPN 2.7.10 and its driver.

**Status:** works on GitHub's `windows-2025` runner. In run 50943875163 on 2026-12-22 every step of the [proof](#checks) passed: a silent installation, the hint to
sign out, a connection, updates, one that fails, an older version, a repair, both ways to uninstall, and a computer that has OpenVPN already. After each
uninstallation the computer was as before. The font, the picture on the first and last page and the check that no box is ticked came after that run. **Not tried on
Windows 10 and 11** ([What stays open](#what-stays-open)), and not part of a release yet.

| | |
|---|---|
| `packaging/windows/PassTunnel.nsi` | the one file: its windows, unpacking, the shortcut and the entry in "Installed apps" |
| `packaging/windows/pictures`, `make-pictures.swift` | the app icon for the first and last page, one file for each scale from 100% to 200%, and what makes them from `Resources/AppIcon.icns` on a Mac |
| `windows/PassTunnel.Setup` | a program without a window that does everything else and can undo it |
| `scripts/build-windows-installer.ps1` | builds both on Windows, and puts everything together |
| `Tests/windows/setup` | checks of the logic on a computer that is not real, with a failure at every step. Runs on a Mac too |
| `Tests/windows/run-installer-proof.ps1`, `installer-windows` | the proof on a real one, and the program that clicks through the windows |

## Choices

Sources were read on 2026-12-22 unless another date is given.

### Installer tool: NSIS 3.13

Nothing with a paid tier or a fee that could apply to us, so:

| Tool | Licence | |
|---|---|---|
| **NSIS 3.13** (2026-09-27) | zlib/libpng; its bzip2 module has bzip2's licence, its LZMA module the CPL 1.0 with an exception for what is made with it. For any use, without a fee: <https://nsis.sourceforge.io/License> | used |
| Inno Setup | free to use, but since 6.5 commercial users are asked to buy a licence, which its page calls "not strictly required": <https://jrsoftware.org/isorder.php>, <https://jrsoftware.org/isorder-terms.php> (dated 2026-08-13) | a paid tier |
| WiX | MS-RL, but its binaries come with a maintenance fee for users with revenue: <https://raw.githubusercontent.com/wixtoolset/wix/main/OSMFEULA.txt> | a fee |
| MSIX | part of Windows | must be signed, and its service and driver support does not fit |

NSIS is not on the runner. The build downloads `nsis-3.13.zip` and checks its pinned hash. An NSIS script is hard to test, so it has only
the windows and the unpacking. The rest is C# (`PassTunnel.Setup`), compiled ahead of time to one program that needs no runtime: it has to
run while the folder with the runtime is being replaced.

### OpenVPN: its official parts, in our own folder

`%ProgramFiles%\PassTunnel\openvpn` gets `openvpn.exe`, its DLLs and `tapctl.exe`, taken unchanged from the official
`OpenVPN-2.7.10-I001-amd64.msi` during the build. The build checks the pinned SHA-256 and the publisher's signature of the package, then
the signatures of the parts. Running the official installer on the user's computer was the other way:

| | Our own folder | The official installer |
|---|---|---|
| A computer that has OpenVPN | its OpenVPN stays as it is | is replaced by our version, or replaces ours |
| Updates | with ours, tested together | the user or OpenVPN's updater changes the version under the service, which reads OpenVPN's log |
| Uninstall | our folder goes | nobody knows whether the user still wants it |
| Trust | the folder is ours, and the service checks it | the same, but in a folder others install into |
| Also installs | nothing | a window of its own, two services, an entry at the start |
| Licence | the same duties, and we have to publish the source | OpenVPN's own download |

A security fix in OpenVPN therefore needs a new PassTunnel, as on the Mac.

**Old encryption.** The package also has OpenSSL's `legacy.dll`, which stays out. OpenVPN loads it only for the option `providers`, which PassTunnel refuses in
every profile, as on the Mac. So a PKCS #12 file locked with RC2, the default before OpenSSL 3, does not open. The user has to export it again
with AES. To open such files one day, the service itself would have to ask for `--providers legacy default`, and the file
would go to `openvpn\ssl\modules`, where the service already [lets `openvpn.exe` look](WINDOWS_PRIVILEGED_SERVICE.md#nothing-from-another-openvpn).

**Licence.** OpenVPN is GPL-2.0 and a program of its own that the service starts, as on the Mac. Its licence text and those of its parts are in
`%ProgramFiles%\PassTunnel\licenses`. The texts and versions are listed in [THIRD_PARTY_NOTICES.md](../packaging/windows/THIRD_PARTY_NOTICES.md) there. The build makes a second file, `PassTunnel-X.Y.Z-Windows-third-party-source.zip`, with the source of
OpenVPN, LZO and the driver at the versions used, and OpenVPN's own build scripts. It has to be published beside each installer: that is the
offer the GPL asks for ("equivalent access to copy the source code from the same place", section 3).

### The driver is shared with everybody

ovpn-dco 2.8.15 comes from its own official release, also with a pinned SHA-256 and Microsoft's signature. It is the version in OpenVPN's package, but unpacking
that package leaves the driver out, because it is offered only after a look at the Windows it is installed on. Windows has one `ovpn-dco.sys` for all programs, so it is not ours alone:

| On the computer | What the installer does |
|---|---|
| no ovpn-dco | adds ours, and writes down under which name Windows keeps it |
| one that somebody else brought, 2.8.8 or later | uses it and adds nothing |
| one that somebody else brought, older | stops before it changes anything, and asks the user to update OpenVPN first |
| only ours, older | adds the newer one |

The service runs OpenVPN without rights, which works because the driver lets everybody open it. That was read in the source of 2.8.8 to 2.8.15, so an older
one is not trusted to. A newer one, 3.x among them, is used but was never tried. The uninstaller removes a driver only if the installer
added it, no other OpenVPN adapter is left and OpenVPN itself is not installed. It never forces Windows to.

The adapter `PassTunnel` is always our own, known by its GUID. An adapter with that name that is not ours stops the installation.

### .NET 10 and Visual C++ in the folder

- **.NET** is in the folder (self-contained), one copy for app and service. Nobody has to install it, and no other program can change its version.
  .NET 9, which the projects are built with elsewhere, has had no security updates since 2026-11-10
  (<https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core>). The installer has .NET 10 (until 2028-11-14), at a pinned
  version whose package hash is checked. **A security fix in .NET needs a new PassTunnel.**
- **Visual C++**: `vcruntime140.dll`, `vcruntime140_1.dll` and `msvcp140.dll` beside the program, which Microsoft allows
  (<https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files>). They come from the runner's Visual Studio. Its version moves,
  so no hash can be pinned; Microsoft's signature is checked, and the hashes are in the file list.

`FILES.sha256` in the folder lists every file. The installer checks it before it changes anything, so that a file taken away by a virus scanner
is noticed.

## Installing

Windows 10 from build 17763 (1809, the oldest that still gets updates: <https://learn.microsoft.com/en-us/windows/release-health/release-information>)
and Windows 11, x64. On ARM64 it stops. An ARM64 version needs the ARM64 package of OpenVPN and another `-r`; nothing here is in its way.

The folder is always `%ProgramFiles%\PassTunnel`. The service trusts only a folder that administrators alone can change, and a choice would make it easy
to pick another.

1. Look: the files are complete, no newer version is installed, the driver and the adapter's name are free or ours. Until here nothing is changed.
2. Close the app of every user. Stop the service, which ends a connection and takes back its routes and DNS.
3. Put the new folder in the place of the old one, which is kept. The folder with the service's logs and its journal moves along.
4. Driver, adapter, group, service. Those that are there stay.
5. Start the service, and see that it keeps running.
6. Write down the version, and delete the old folder.

If anything from 2 on fails, everything is undone in the reverse order and the old version runs again, or nothing is left of a first
installation. Only a newer driver stays, because the old version works with it. If the computer loses power in step 3 to 5, the service may not start until the
installer is run again, which first goes back to the old version.

The same version again repairs an installation. An older one is refused.

### The group, and the first start

Only members of `PassTunnel Users` may use the service. The installer adds the person who is signed in where it runs, not the
administrator whose name was typed for the elevation. Without anybody signed in (remote management) it takes `/USER=name`, or adds nobody and says so.

**Windows gives a member the new rights only at the next sign-in.** Groups are put into the access token when a person signs in, and nothing
adds one later (<https://learn.microsoft.com/en-us/windows/win32/secauthz/access-tokens>). Letting everybody at the pipe until then would
be a way around the rule that protects it. So after the first installation the person has to sign out of Windows once:

- the installer's last page says so,
- the app starts, takes profiles and shows codes. It sees that this user is a member and says "Sign out of Windows once", not "ask an administrator".

An update does not need it.

### For administrators

`PassTunnel-X.Y.Z-Windows-x64.exe /S [/USER=DOMAIN\alice] [/LOG=C:\path\setup.log]` installs without a window. The exit code is 0 when it worked, whether or not somebody
has to sign in again. The log says it.

| Exit code | |
|---|---|
| 20 | a newer version is installed |
| 21 | an OpenVPN driver that is too old |
| 22 | an adapter with the name `PassTunnel` that is not ours |
| 23 | the files are not complete |
| 24 | this Windows is too old or not x64 |
| 30 | it failed, and everything is as it was |
| 31 | it failed, and something could not be undone. The log says what |

## Uninstalling

It ends the app and a connection, and takes away the service, the rules for names, the adapter, the driver under the conditions above, the group if the
installer made it, the folder with its logs, the shortcut and the entries. There are no firewall rules: the service's filters are gone when it stops. If something cannot be removed, the
rest is, and the entry in "Installed apps" stays, so that it can be tried again.

- **Profiles and passwords stay**, unless the person ticks "Also delete my profiles and passwords" (`/FORGET` with `/S`), which is off at first. Then the folder
  `%LOCALAPPDATA%\PassTunnel` of that person goes. It is deleted with the person's own rights, not as administrator, so that a link in it leads nowhere else.
- **Other users' profiles** always stay. The page says so.
- **"Start with Windows"** is an entry in each user's registry. It is removed for everybody who is signed in. Windows does not load the registry
  of the others, and the uninstaller does not either: such an entry stays, and does nothing.

## Updates

The app asks GitHub at most once a day which release is the latest, and says so in the settings and in the sidebar. It downloads and installs nothing: a button
opens the release's page. "Check for updates automatically" turns it off, and "Check now" asks at once. The words follow the Mac app.

- It sends one `GET /repos/PassTunnel/passtunnel/releases/latest` to `https://api.github.com` with the name `PassTunnel` as the user agent, which GitHub asks for
  (<https://docs.github.com/en/rest/using-the-rest-api/getting-started-with-the-rest-api>). No version, no cookie, nothing about the user. GitHub sees the IP
  address, as with every download.
- **What a tampered answer could do.** From the answer the app takes only a version number, and only `vX.Y.Z`, higher than its own, of a release that has the Windows
  installer. It makes the address of the page itself and never uses one from the answer. It follows no redirect and reads at most 1 MiB. So the worst is a wrong
  "Version X.Y.Z is available", with a link to a page of the real project.
- Releases without a Windows installer are not shown, so the Mac's releases do not alarm anybody.

## Signing and checking a download

It is unsigned for now. Windows SmartScreen shows "Windows protected your PC", and the person has to choose "More info", "Run anyway". The question for administrator
rights says "Unknown publisher". The release page has to say that, and how to check the file:

```powershell
Get-FileHash .\PassTunnel-X.Y.Z-Windows-x64.exe
```

The result must be the line in `PassTunnel-X.Y.Z-Windows-SHA256SUMS.txt`. A workflow of the release can also attest it, as it does for the Mac
([Checking the provenance](RELEASING.md#checking-the-provenance)).

**Later**, nothing has to be designed again: `build-windows-installer.ps1 -SignWith script.ps1` calls the script with the path of each file that is not signed yet: our
programs and DLLs one by one before the file list is made, the uninstaller while NSIS makes it, and the finished installer. SignPath Foundation signs open source projects
without a fee (<https://signpath.org/terms>). Its terms want an automatic build from the public source, no parts that are not open source except
system libraries, and its name as the publisher. Whether Microsoft's Visual C++ files and the runtime count as system libraries is **a question to ask them**.

## Version

There is one version for all platforms, in the git tag; `scripts/next-version.sh` computes the next from the commits ([Choosing the version](RELEASING.md#choosing-the-version)).
No file here has a version of its own: `build-windows-installer.ps1 -Version X.Y.Z` gives it to the programs, the installer and "Installed apps", as
`build-app.sh --version` does on the Mac.

## Publishing it with a release

Not done yet, and `release.yml` is unchanged: whether the Windows version is ready is the owner's decision. [RELEASING.md](RELEASING.md#windows-installer) says what
a release would have to do. As soon as one has the installer, the app tells its users about it.

Before the first one: the [privacy page](../site/privacy/index.html) speaks of the Mac alone where it says who asks GitHub for updates.

## Checks

```sh
dotnet run --project Tests/windows/setup
```

The workflow "Windows installer" builds three installers: an older version, this one, and one whose service cannot start. Then, on a fresh runner:

1. install silently for a standard user. The app of that user, signed in since before, says to sign out once. After the next sign-in the user connects
   through the installed service to the server in WSL. Start the installed app
2. update while connected: the connection ends, the network is as before, the profiles stay
3. an update that fails, after which the old version still connects; an older version, which is refused; the same version again, which repairs
4. uninstall, and compare services, drivers, adapters, groups, folders, registry, rules for names, firewall and certificates with before
5. install with the windows, with a picture of each, and uninstall the same way: the box for the profiles is off at first, and with a tick the profiles of
   that user go and not those of the others
6. install OpenVPN first: it must have the same files, driver, adapters and services after PassTunnel came and went

The installer, its hash, the source archive and the pictures are the workflow's artifacts.

## What stays open

- Windows 10 and Windows 11 themselves: the runner is Windows Server 2025. It uses the driver for Windows 11; the one for Windows 10 is only seen to be in its release and signed.
- Entries Windows keeps by itself for each adapter there ever was (`Tcpip\Parameters\Interfaces`) may stay. The proof tells them and does not fail.
- The app's own question to GitHub was only tried against a server on the same computer.
- How the windows look above 100%: the runner's screen has no other scale. NSIS takes the scale of the main screen at the sign-in, so on a second screen
  with another one Windows enlarges the window and it is less sharp.
- SmartScreen, the question for administrator rights with another person's password, and virus scanners other than Defender.
- A connection of another program through ovpn-dco while PassTunnel is installed or removed.
