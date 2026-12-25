# Windows installer

One file that a person downloads and runs: `PassTunnel-X.Y.Z-Windows-x64.exe` (issue #399). Afterwards the app starts and connects, and
"Installed apps" in the Windows settings removes it again. What is installed: the app ([WINDOWS_APP.md](WINDOWS_APP.md)), the service
([WINDOWS_PRIVILEGED_SERVICE.md](WINDOWS_PRIVILEGED_SERVICE.md)), the .NET and Visual C++ runtimes, OpenVPN 2.7.10 and its driver, and a second driver with [one adapter for AnyConnect](#the-second-driver-tap-windows6).

**Status:** works on GitHub's `windows-2025` runner. In run 50970048016 on 2026-12-22 every step of the [proof](#checks) passed: a silent installation,
a connection after a new sign-in, updates, one that fails, an older version refused, a repair, installing and uninstalling through the windows, an
installation by an administrator for the person who is there, that person's profiles, a name after `/USER=` on the first page, both ways to uninstall,
and OpenVPN installed before and after PassTunnel. After each uninstallation the computer was as before. **Not tried on Windows 10 and 11**
([What stays open](#what-stays-open)), and not part of a release yet. In run 51005523377 all of this passed
again, and a person who was signed in before the installation connected at once (issue #403).

**The installer is a 64-bit program** since issue #408. In run 51053579612 on 2026-12-22 every step of both parts of the proof passed with it, among them the trace of an installer that is ended in the middle. On
Windows 11 for ARM64 its first page opened, and a silent installation was refused with exit code 24. In run 51059139779 the first part passed again with the real 32-bit installer of 0.9.1 as the older version.
Whether it starts on the PC of issue #408 is [open](#what-stays-open).

**Four adapters** (issue #455): in run 51673916492 on 2026-12-24 an update from the published 1.9.1-beta.1 added the other three, and two profiles then connected at once. One that failed left the version before with its one adapter. An update and the uninstaller ended
two connections and left the computer as before, and a silent update waited until the last of two was over. Beside ovpn-dco 1.3.3 all four adapters used that driver.

**The adapter for AnyConnect** (issue #458): in run 51753925333 on 2026-12-25 the published 1.9.1-beta.1 and 1.9.2-beta.1 got the second driver and `PassTunnel TAP` with an update, also one that the service of the second did by itself with nothing to see. An update that failed, and one that was cut off,
left the version before without them. In run 51759146840 our adapter worked on the tap-windows6 9.26 of OpenVPN 2.6.4, which stayed as it was. In run 51761079908 every step of all parts passed.
Run 51773860672 showed the reason in the record where the adapter is left out, and that it is made after the other program's adapter has got its newer driver.

**Updates by the app and by `passtunnel update`** (issue #430): in run 51302370070 on 2026-12-23 every step of the [third part](#checks) passed. A click took 0.9.0 to 0.9.1-beta.1 in 17 seconds until the app was open again, and the command took
that to 0.9.2.

**Beside an older driver of another program** (issue #402), run 51003019954 showed with OpenVPN 2.6.19 and ovpn-dco 1.3.3: installing, connecting, the access list, the driver unloaded and loaded again, an update, a repair,
and uninstalling with everything as before. After the other OpenVPN was uninstalled, PassTunnel did not connect any more. The service now restarts its adapter for that. In run 51010414163 every step of both parts
of the proof passed, and with them what was open: PassTunnel goes on after OpenVPN 2.6 is uninstalled, an adapter that another program holds is left alone, one of theirs with our old device number too, and with
a refused driver that comes after PassTunnel there is no session. Run 51017279381 showed one thing that stays behind: [our device, after a program took its driver away by force](#what-stays-open).

| | |
|---|---|
| `packaging/windows/PassTunnel.nsi` | the one file: its windows, unpacking, the shortcut and the entry in "Installed apps" |
| `packaging/windows/pictures`, `make-pictures.swift` | the app icon for the first and last page, one file for each scale from 100% to 200%, and what makes them from `Resources/AppIcon.icns` on a Mac |
| `windows/PassTunnel.Setup` | a program without a window that does everything else and can undo it |
| `scripts/build-windows-installer.ps1` | builds both on Windows, and puts everything together |
| `scripts/build-nsis-windows.ps1` | builds the 64-bit parts of NSIS from its source |
| `scripts/assert-windows-x64.ps1` | fails if anything in the installer would run as a 32-bit process |
| `scripts/assert-windows-icon.ps1` | fails if `PassTunnel.exe` has no icon in all sizes Windows asks for |
| `Tests/windows/setup` | checks of the logic on a computer that is not real, with a failure at every step. Runs on a Mac too |
| `Tests/windows/run-installer-proof.ps1`, `installer-windows` | the proof on a real one, and the program that clicks through the windows |
| `Tests/windows/installer-proof-anyconnect.ps1` | the part with tunnels of Cisco AnyConnect |
| `Tests/windows/installer-proof-older-driver.ps1` | its second part, beside an OpenVPN with an older driver |
| `Tests/windows/installer-proof-update.ps1`, `installer-proof-server.ps1`, `update-server.ps1` | its third part, updates from the app and the command, and what stands for GitHub |
| `Tests/windows/installer-proof-silent*.ps1`, `installer-proof-published*.ps1`, `installer-proof-seat.ps1` | its other parts, updates that install themselves, and the users in front of a screen |
| `scripts/sign-windows-update.sh` | signs an installer for the app's updates |
| `Tests/windows/installer-start.ps1` | opens the installer on Windows 11 for ARM64 |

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

NSIS is not on the runner, and the build gets it ([below](#64-bits-only)). An NSIS script is hard to test, so it has only
the windows and the unpacking. The rest is C# (`PassTunnel.Setup`), compiled ahead of time to one program that needs no runtime: it has to
run while the folder with the runtime is being replaced.

### 64 bits only

Nothing in the installer runs as a 32-bit process. The first one did, with the start file and the plug-ins that NSIS publishes, and crashed on the first real PC before a window
came (issue #408). 32-bit programs of others crashed there in the same way, and 64-bit ones did not. Why is not known, and it did not happen on GitHub's runners. Turning off a protection of
Windows for the installer was not an answer.

NSIS's source can be built for 64 bits, but its project publishes only the 32-bit parts. So `scripts/build-nsis-windows.ps1` builds the start file and the three plug-ins that are used (System,
nsDialogs, nsExec), and puts them into NSIS's own package. Their source is not changed. Two files that only say how to build are: one leaves out zlib, which the compiler alone needs, and
one tells SCons the name of the 64-bit assembler. The compiler of NSIS (`makensis.exe`) is the published one. It is a 32-bit program, runs on the build computer alone and is not shipped.

| | |
|---|---|
| Pinned by its hash | NSIS's package and source, and SCons, which builds it |
| Not pinned | Visual Studio, which also compiles our programs, and Python: those of the runner. `licenses\THIRD_PARTY_NOTICES.md` in the installed folder says which versions they were |

`scripts/assert-windows-x64.ps1` looks into every file that is packed, and at the installer, whose start file the uninstaller has too. It fails on 32-bit programs and libraries. .NET libraries without native code
can have a 32-bit header and still run as 64 bits. They pass, unless their header asks for a 32-bit process.

**The address of the start file is fixed.** Windows puts the stack, the heap and all libraries, NSIS's plug-ins too, at addresses that cannot be guessed, but the start file itself always at the same one, as with every installer
of NSIS. The header says otherwise, but the list of places to correct (relocations) is not there. NSIS's build leaves it out on purpose (`/FIXED` in `SCons/Config/ms`), and building with it would not be enough:
`makensis` moves that list when it adds the icon and the texts, and neither its new place in the file (`CResourceEditor::Save`) nor its new address (`SetPESectionVirtualSize`) is written down. This was read in the source of 3.13. It would need a
changed `makensis`. Memory without the right to run (DEP) is on.

### What the starter of the installer cannot choose

An administrator who allows the installer to start sees PassTunnel's name, but not with what words it was started, or by which program. So:

- **No path comes from outside.** The log is always `%SystemRoot%\Logs\PassTunnel\setup.log`, in a folder only administrators can read or change. Whoever needs it
  elsewhere copies it. It stays after uninstalling, and begins anew after 1 MiB. [`installer.log`](#when-it-ends-without-a-word) is beside it.
- **`/USER=`** takes only a person's account, no group and no `Everyone`. A name with quotes, control characters or letters that are not seen is refused.
  What was typed is never shown or written down: the first page shows the user as Windows writes it, and says that it came from the command.
- **Helper**: `PassTunnel.Setup.exe` runs from `%ProgramFiles%\PassTunnel.setup`, which only administrators can even read. A file in it, open for the installer
  alone, makes sure that only one runs at a time. A standard user can neither change the program nor pretend that an installer is running.
- **`/UPDATE`** leaves out the first and the last page. Any program can start the installer with it, and the question of Windows is still there. `/ENDS` beside it says that a connection may end. It chooses nothing else,
  and does not go with `/USER=`, because no page would show the name.
- **`PassTunnel.Setup.exe update VERSION SHA256`** takes no path. It looks for the two files itself, and they must be that version with that hash ([One click](#one-click)).
- **What is left:** NSIS unpacks its own plug-ins and pictures below `%TEMP%` and copies the uninstaller there before it runs. Those folders are writable for administrators
  alone, but `%TEMP%` itself belongs to the account that elevates. If that is the person's own account, a program that already runs as this person could try to exchange such a
  folder in the moment before it is used. With another administrator's account it cannot. NSIS has no other place for them.
  For an update by the app, `%TEMP%` is a folder in `%ProgramFiles%\PassTunnel.update`, so there this is not open.

### Packages

`nuget.config` names nuget.org as the only source. Each Windows project has lock files with the hash of every package, one for .NET 9 and, for what is in the installer, one for
.NET 10. Every build uses them in locked mode, and one without a lock file fails. What .NET adds outside of lock files (its runtime, the program's
start file) is pinned in `build-windows-installer.ps1`, which fails for each package that is in neither place. `windows/Directory.Build.props` says how to renew them.

### OpenVPN: its official parts, in our own folder

`%ProgramFiles%\PassTunnel\openvpn` gets `openvpn.exe`, its DLLs and `tapctl.exe`, taken unchanged from the official
`OpenVPN-2.7.10-I001-amd64.msi` during the build. The build checks the pinned SHA-256 and the publisher's signature of the package, then
the signatures of the parts, with the signer's whole name. Running the official installer on the user's computer was the other way:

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
OpenVPN, LZO and the two drivers at the versions used, OpenVPN's own build scripts, and vcpkg's recipes for LZO and LZ4. It has to be published beside each installer: that is the
offer the GPL asks for ("equivalent access to copy the source code from the same place", section 3).

### The driver is shared with everybody

ovpn-dco 2.8.15 comes from its own official release, also with a pinned SHA-256 and Microsoft's signature. It is the version in OpenVPN's package, but unpacking
that package leaves the driver out, because it is offered only after a look at the Windows it is installed on. Windows has one `ovpn-dco.sys` for all programs, so it is not ours alone:

| On the computer | What the installer does |
|---|---|
| no ovpn-dco | adds ours, and writes down under which name Windows keeps it |
| one that somebody else brought, 1.3.1 to 1.3.4, 2.5.9 to 2.7.x, 2.8.2 or later | makes its adapter on that one and adds nothing |
| one that somebody else brought, any other | stops before it changes anything |
| two versions of somebody else, and a new adapter would get another one than theirs have | stops before it changes anything |
| only ours, older | adds the newer one, for every adapter with our driver. If another program has made one of its own on it, that one gets the newer driver too |

`DriverChoice.cs` alone decides this, with the versions in `windows/Shared/AdapterDevice.cs`. The service asks for the same versions before every session. It never tells the user to update, remove or close another program.

- **Why ours is not added beside another.** 1.3.3 and 2.8.15 have the same hardware id, service and file. A new adapter gets the package with the latest date, then the highest
  version, and Windows then puts that file in the place of the one all adapters use. So another package could change the driver of the other program.
- **Why some are refused.** With 1.3.0 and older, and with 2.0 to 2.5.8, a program on the computer can crash Windows (CVE-2025-50054). The fix is in 1.3.1 and in 2.5.9. 2.8.0 and 2.8.1
  write past a buffer with the keys that OpenVPN 2.7 uses from 2.8 on. Both were read in the driver's history. A newer one, 3.x among them, is used but was never tried.
- **What an older one still has.** 1.3.1 to 1.3.3 can hang Windows (CVE-2026-105390, fixed in 1.3.4 and 2.8.8), and some before 2.8.14 have other known flaws. They are there with or without PassTunnel, which cannot
  repair the driver of somebody else, but a tunnel of PassTunnel meets them too.
- **Who may open the adapter** is up to the service: [Few rights for OpenVPN](WINDOWS_PRIVILEGED_SERVICE.md#few-rights-for-openvpn).

What happens later:

| | |
|---|---|
| OpenVPN's installer comes after PassTunnel | it moves every adapter to its driver, ours too, even to an older one. PassTunnel goes on with it, or refuses to connect if it is one of the refused versions |
| OpenVPN is uninstalled | PassTunnel goes on: the service [restarts its adapter](WINDOWS_PRIVILEGED_SERVICE.md#few-rights-for-openvpn) if it has to. Windows refuses to delete a driver that our adapter uses, so it stays, also after PassTunnel is uninstalled: it is not ours |
| a program takes the driver away by force | our adapter has none. The app says that it is missing and to install PassTunnel again, which makes a new one, with our driver if no other is left |
| another OpenVPN takes our idle adapter | the connect is refused until it is free, as before |

Windows gives the device number of an adapter that is gone (`ROOT\NET\0001`) to the next one, and can keep the entry that names it. So an adapter counts as ours only if the settings
of the device's driver name our GUID too. A device without a driver has no such settings: it is ours if it was made for ovpn-dco and no other adapter names it. This is checked again right before it is removed.
A device of another program that got our number while Windows kept our entry, never had a driver and is named by no adapter would be taken for ours, which is very unlikely.

The uninstaller always removes our adapter, and never the driver of somebody else. It removes ours only if no adapter of others uses it, and, when it is the only one, OpenVPN itself is
not installed. It never forces Windows to.

The adapter `PassTunnel` is always our own, known by its GUID. An adapter with that name that is not ours stops the installation.

**Three more adapters**, `PassTunnel 2`, `PassTunnel 3` and `PassTunnel 4`, are there so that [four profiles can be connected at once](WINDOWS_PRIVILEGED_SERVICE.md#several-connections). An update from a version with one adapter adds them. All that is said here about our adapter
is true for each of them, with one difference: they are never a reason to stop. If a name belongs to somebody else, a new adapter would change the driver of others, or Windows makes none, `setup.log` says so, fewer profiles can be connected at once, and the next installer
tries again. Each one is written down (`MoreAdapters`) as soon as it is there. Going back after an update that failed takes away those that it has made (`NewAdapters`), because the version before would not know them. The service uses only the adapters in this record.
An extra adapter that does not work is deleted and made again. If Windows does not delete it, it stays in the record, the update goes on without it, and the next installer or the uninstaller tries again.

**Windows can say no for a moment.** In run 51724436751 the uninstaller could not remove `PassTunnel 4`, in the second in which `PassTunnel 2` was removed: "The data is invalid". No connection had used that adapter, and the two after it went without a word.
So for each adapter that is added or removed the setup goes on trying for 10 seconds, and looks each time whether it is still there. `setup.log` has every no. Only then it is a failure, and the uninstaller says to restart the computer.

### The second driver, tap-windows6

Cisco AnyConnect (issue #458) runs on openconnect, which cannot use ovpn-dco. So the setup also adds the driver tap-windows6 and one adapter for it, `PassTunnel TAP`, on a new installation and with every update. It asks nothing, and nothing has to be
restarted or closed. Only the service uses the adapter, for [connections of this kind](WINDOWS_PRIVILEGED_SERVICE.md#tunnels-of-cisco-anyconnect).

**The driver** is 9.27.0 from its official release (`dist.win10.zip`), with a pinned SHA-256 and Microsoft's signature. It is the version in OpenVPN's package too, but unpacking that leaves it out, as with ovpn-dco. `tapctl.exe`, which is there for ovpn-dco, makes this adapter as well.

**It is never a reason to stop.** If the driver or the adapter cannot be added, `setup.log` has "The network adapter PassTunnel TAP could not be added, so AnyConnect does not work" with the reason, OpenVPN works, the exit code is 0, and the next installer tries again.
The record has the GUID of the adapter in `HKLM\SOFTWARE\PassTunnel`, `TapAdapter`. The service reads it there. If there is no adapter that works, `TapProblem` beside it says why, in one word:

| `TapProblem` | Why | What helps |
|---|---|---|
| `other_driver` | ours was left out because of the tap-windows6 of another program: the last two rows of the next table | bring that program and the driver of its adapter up to date, then install PassTunnel again |
| `not_added` | anything else: Windows did not take the driver or the adapter, a broken one does not go, or somebody else has an adapter named `PassTunnel TAP` | install PassTunnel again. `setup.log` has the reason |
| no such value | the adapter is there | |

The word counts, whatever `TapAdapter` has: a broken adapter that does not go stays in the record, so that the uninstaller finds it. An installer that makes the adapter takes the word away. While an installation is not finished, the word is still that of the version before, and going back keeps it. If there
is neither a word nor an adapter, as after a program that has taken ours away, that is the same as `not_added`.

Windows has one `tap0901.sys` for all programs too, so the rules are those of ovpn-dco, but with a missing adapter in the place of a stop:

| On the computer | What the installer does |
|---|---|
| no tap-windows6 | adds ours, and writes down under which name Windows keeps it |
| one that somebody else brought, 9.21 or later | makes our adapter on that one and adds nothing |
| two versions, and a new adapter would move the adapter of another program to the newer one | leaves ours out |
| only one below 9.21 | leaves ours out: that is a driver for Windows XP with the same names |

Another driver is never replaced, neither by a newer one nor by an older one. The uninstaller removes our adapter, and the driver only if the installer has added it, no adapter of another program uses it and OpenVPN is not installed with it. What Windows leaves of a deleted package, the
entry of the kernel service `tap0901` and its file, goes too. Going back after a failure, a half-finished installation, Windows that says no for a moment and an adapter whose driver is gone are as for the three more adapters above. Going back to a version that does not know the
adapter takes adapter and driver away.

**Who may open it.** As the driver comes, every account of the computer may open such an adapter, and so read and write what goes through it. The driver looks for the value `AllowNonAdmin` in the settings of the device when that starts. This was tried on windows-2025 with 9.26 and 9.27
(runs 51747760364 and 51748475668):

| `AllowNonAdmin` | Who may open the adapter |
|---|---|
| `"1"`, as every adapter begins | everybody |
| `"0"` | everybody: only that there is a text counts |
| not there | SYSTEM and administrators. A newer driver writes `"1"` again |
| there, but not a text | SYSTEM and administrators, also after a restart of the device, after the driver was unloaded and loaded, and after a newer driver |

So the setup puts a value of the kind `REG_BINARY` there and restarts the device, right after it was made, and looks at it with each installation. A new adapter that cannot be closed is removed again (`not_added`). If one that was there already has been opened by another driver and cannot be closed, only
`setup.log` says so: the service sets its own list on the adapter before each session, whoever could open it until then, and refuses the session if Windows does not take the list. In run 51773866310 a standard user could open such an adapter before the first session, and not during it or after it. Until then every account can open that adapter, and a program that holds it keeps the session from beginning (`adapter_in_use`). A security descriptor on the device, which Windows has for this (`SPDRP_SECURITY`), changes nothing with this driver.
The adapter is closed for good, and the service needs to open it for its own program only: an access list that SYSTEM sets on the open device lets `LOCAL SERVICE` in, and is gone with the next restart of the device.

What happens later:

| | |
|---|---|
| OpenVPN's installer comes after PassTunnel | it makes no TAP adapter of its own when there is one already, also when that is ours, which it cannot use. Whoever needs one for OpenVPN adds it with "Add a new TAP-Windows6 virtual network adapter" in the Start menu |
| OpenVPN is uninstalled | its uninstaller deletes every adapter with this driver, ours too, and the driver. The next installer of PassTunnel makes both again. Profiles with OpenVPN are not touched |
| OpenVPN 2.7 is installed over an older one | the new driver can be there while its adapter stays on the old one. A new adapter would change that, so ours is left out |

**The program for AnyConnect** and its DLLs are in the folder `connect`. They are built on Linux ([WINDOWS_CONNECT_PROGRAM.md](WINDOWS_CONNECT_PROGRAM.md)), so the workflows do that in a job of their own, and `build-windows-installer.ps1` gets the folder with `-Connect`. It takes exactly the files that the
build has listed, by their hashes, and puts their licenses and their source beside those of OpenVPN. The setup checks, protects, closes and looks for the program like `openvpn.exe`.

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
and Windows 11, x64. On a 32-bit Windows the file does not start, and Windows says so. On ARM64 it stops. An ARM64 version needs the ARM64 package of OpenVPN and another `-r`; nothing here is in its way.

The folder is always `%ProgramFiles%\PassTunnel`. The service trusts only a folder that administrators alone can change, and a choice would make it easy
to pick another.

1. Look: no other program has an installed file open ([Files that are open](#files-that-are-open)), the files are complete, no newer version is installed, the driver, the service and the first adapter's name are free or ours.
   Until here nothing is changed. A program that has a file open is named with its process number, and never ended.
2. Close the app of every user. It is asked first, as Windows does it for an update. Windows cannot ask in another session, so the person there gets a message for half a
   minute. Only then an app that still runs is ended. Stop the service, which ends every connection and takes back their routes and DNS.
3. Put the new folder in the place of the old one, which is kept. The folder with the service's logs and its journal moves along.
4. Driver, adapters, the second driver and its adapter, group, service. Those that are there stay.
5. Start the service, and see that it keeps running. Put the command on the PATH.
6. Write down the version, and delete the old folder.

If anything from 2 on fails, everything is undone in the reverse order and the old version runs again, or nothing is left of a first
installation. Only a newer ovpn-dco stays, because the old version works with it. If the computer loses power in step 3 to 6, the service may not start until the
installer is run again, which first goes back to the old version. If only the installer was ended, [the program that waits for it](#by-itself) does it at once. An update does that too: the app offers it as soon as there is one, also the same version again if its files are there already, and it goes [by itself](#by-itself) if the service
runs. Only if the power goes between the two renames of step 3, or between the two of going back, is there no installed folder, and nothing but the installer helps.
Going back only renames too: the new version becomes `.undone`, the old one takes its place, and only then `.undone` is deleted. If a file in use keeps the new version from being renamed, it stays whole and goes on, and the next installer goes back. What cannot be deleted then, the next installer deletes.

From step 3 on the registry says `Unfinished`, with the version before. Taking that value away is the last thing an installation does, and one single step: until then the old folder is the version that counts, whatever number is
written beside it. If the way back does not work either (exit code 31), the value and the old folder stay, and the next installer goes back first, also one that then installs nothing.

The same version again repairs an installation, also a service that starts another program or as another account. An older one is refused.

### Files that are open

Windows tells which programs have an installed file open (Restart Manager). On a real PC it took 60 seconds to answer, and named two processes that were gone by then (issue #440). So whoever it names is asked for
by number and start time, and a process that has ended does not count. The installer looks at least twice and gives them ten seconds. After that it names them and offers to try again; nothing was changed then. Without windows,
and in an update from the app, it stops with the exit code 25. After any failure the button of the window says "Close".

### The group, and the first start

Only members of `PassTunnel Users` may use the service. The installer adds the person who is signed in where it runs, not the
administrator whose name was typed for the elevation. Without anybody signed in (remote management) it takes `/USER=name`, or adds nobody and says so.

An update adds nobody, because whoever is missing may have been left out on purpose. The exception is a name after `/USER=` that the first page has shown, when the
administrator then goes on. With `/S` there is no page, so the log says that the user was not added, and the command that does it. If the group has no member that Windows
still knows, the last page and the log say that nobody can connect yet.

The last page starts the app with the rights of the person whose desktop it is, never with the installer's. If that cannot be done, it says that PassTunnel is in the Start menu.

**The person can connect at once**, without signing out of Windows. Windows itself notices a new member only at the next sign-in, so the service looks who is in the
group ([Who may ask](WINDOWS_PRIVILEGED_SERVICE.md#who-may-ask)). The same goes for somebody who is added by hand later.

### The command on the PATH

`bin\passtunnel.exe` is for the [command line](WINDOWS_APP.md#command-line). It is a second start file for the app's program, with a console. The folder `bin` has nothing else in it, because it is on
the PATH of the computer, where other programs look for commands and DLLs. It is the last entry, and only administrators can change the folder.

- **Only our entry is touched.** The PATH is read and written as it is in the registry, with its variables, its kind (`REG_SZ` or `REG_EXPAND_SZ`) and its empty entries, and never goes through NSIS.
- **An entry that was there before** stays, also after uninstalling. That ours is ours is written down before it is added, so it is also found after a power cut.
- **No room.** Above 8191 characters the command line of Windows cannot work with the PATH any more. If ours would go beyond that, or the PATH is no text, it is not added, and the log says so. PassTunnel works without it.
- **An update** leaves the entry where it is, and adds it again if it is gone. It ends a command that hangs, which would keep the old files in use. A silent update does not, and waits for another time.

### For administrators

`PassTunnel-X.Y.Z-Windows-x64.exe /S [/USER=DOMAIN\alice]` installs without a window. The exit code is 0 when it worked. The log is
`%SystemRoot%\Logs\PassTunnel\setup.log`.

| Exit code | |
|---|---|
| 1 | another installer or uninstaller runs, or it failed before anything was changed |
| 2 | the name after `/USER=` is not a user |
| 20 | a newer version is installed |
| 21 | another program's OpenVPN driver that PassTunnel cannot use, or only with a change to it |
| 22 | an adapter with the name `PassTunnel` that is not ours |
| 23 | the files are not complete. For `update`: the signature or the file is not right |
| 24 | this Windows is too old or not x64 |
| 25 | another program has files of PassTunnel open. The log names it |
| 26 | a service with the name `PassTunnel` that is not ours |
| 27 | an update by the app would end a connection, whichever of several, and nobody has agreed to that ([One click](#one-click)) |
| 28 | the app or `passtunnel` is open, and a silent update ends neither ([By itself](#by-itself)) |
| 30 | it failed, and everything is as it was |
| 31 | it failed, and something could not be undone. The log says what |

`"%ProgramFiles%\PassTunnel\Uninstall.exe" /S [/FORGET]` uninstalls. It goes on as a copy of itself and so always ends with 0 at once. Whoever needs the exit code copies
`Uninstall.exe` to another folder and starts the copy with `/S _?=C:\Program Files\PassTunnel`, at the end and without quotes. It is then 0, 1 or 25.

### When it ends without a word

`setup.log` begins with `PassTunnel.Setup.exe`, which the installer has to unpack first. What the installer itself does is in `%SystemRoot%\Logs\PassTunnel\installer.log`, line by line before it does it. So after a crash
the last line says where that was:

```powershell
# As administrator
Get-Content $env:SystemRoot\Logs\PassTunnel\installer.log
```

- It is written from the first line of the script on, without a plug-in. **A crash before that leaves no file**: then it was in NSIS's start file or in what Windows and other programs load into it, and the
  event log of Windows ("Application Error") is the place to look.
- It has the version, the steps and exit codes, nothing about the person or the computer, and begins anew each time: a few hundred bytes. When all went well it is deleted, also by the uninstaller. It stays after an
  installation that failed, was refused or was cancelled.
- Only administrators can write there. They alone can read it, too, from the second step on. If the folder is new and the first step fails, others can read the two lines that are there.
  If the file cannot be closed to them, it is deleted, and the installer goes on without it.

## Uninstalling

It ends the app and all connections, and takes away the service, the rules for names, the adapters, the drivers under the conditions above, the group if the
installer made it, the entry in the PATH, the folder with its logs, the shortcut and the entries. There are no firewall rules: the service's filters are gone when it stops. If something cannot be removed, the
rest is, and the entry in "Installed apps" stays, so that it can be tried again. If another program has an installed file open, nothing is removed at all.

- **Profiles and passwords stay**, unless the person ticks "Also delete my profiles and passwords" (`/FORGET` with `/S`), which is off at first. Then the folder
  `%LOCALAPPDATA%\PassTunnel` of that person goes. It is deleted with the person's own rights, not as administrator, so that a link in it leads nowhere else. If nobody's desktop is there, it stops
  before it removes anything, instead of deleting the administrator's.
- **Other users' profiles** always stay. The page says so.
- **"Start with Windows"** is an entry in each user's registry. It is removed for everybody who is signed in. Windows does not load the registry
  of the others, and the uninstaller does not either: such an entry stays, and does nothing.

## Updates

Since issue #430 the app finds the updates that are meant for it and installs one with a click, and `passtunnel update` does the same with the same code (`Live/Updater.cs`).
With "Install updates automatically", which is on at first, the app also does it [by itself](#by-itself), with nothing to see (issue #449).

### Finding one

The app asks GitHub once a day, and once more when betas were turned on or off. "Check for updates automatically" turns that off, and "Check now" asks at once.

- **What is asked.** One `GET https://api.github.com/repos/PassTunnel/passtunnel/releases?per_page=100&page=1`, with the name `PassTunnel` as the user agent, which GitHub asks for
  (<https://docs.github.com/en/rest/using-the-rest-api/getting-started-with-the-rest-api>). Not `releases/latest`: that leaves out betas, and a release for the Mac alone would hide the installer in the one before.
  Only if all 100 releases of a page are for others does it ask for the next one, up to the fifth.
- **The signed file.** The daily look also downloads the `.update` file of the newest release ([The proof of a download](#the-proof-of-a-download)), below 1 KB, also when that release is the installed one. If this copy
  could not install the release with it, for example because the key has changed, the app offers only the page. "Check now" and `passtunnel update` do not do this. GitHub counts the downloads of each file, so the daily increase
  says roughly how many PCs run the app with the setting on, as `appcast.xml` does for the Mac. Only this total can be seen. The request has nothing in it that tells one PC from another.
- **What counts.** The highest version among the releases that have the installer for Windows. A release without one is passed over.
- **Betas.** `vX.Y.Z-beta.N` is one, and is older than `vX.Y.Z`. "Get beta versions" in the settings is off for whoever has a stable version. Whoever has a beta gets the next one unless that was turned off, because
  nothing else would tell about it, and the stable version when it is there. Turning it off also ends the download of a beta, and an answer that was on its way is not used. A pre-release on GitHub without `-beta.N` in its tag is not shown to anybody.
- **What a hostile answer could do.** From the answer the app takes version numbers and GitHub's numbers for two files, no address and no text, and at most 4 MiB. It follows no redirect. It can say
  "Version X.Y.Z is available", for which there is then no signature. It can keep quiet about a new version, which nobody notices. And it can **offer an older true version as the newest**, if that is still newer than the installed one,
  also one that was taken back: the signature says that a version is ours, not that it is the last. Remembering the highest version once seen would not help an app that has not seen it, and would keep everybody from the version before a
  release that was taken back. So a release with a fault needs a higher version, not only to be deleted. An answer has 30 seconds, however steadily it comes.

### The proof of a download

Beside each installer a release has `PassTunnel-X.Y.Z-Windows-x64.update`, a text of seven lines that `scripts/sign-windows-update.sh` writes:

```text
PassTunnel update 1
version 1.9.0
platform windows-x64
file PassTunnel-1.9.0-Windows-x64.exe
size 98304000
sha256 …
signature …
```

The signature is ECDSA with P-256 and SHA-256 over the six lines before it. The public key is `windows/Shared/update-key.pem`, built into the app and into `PassTunnel.Setup`. Version, platform, name, size and hash are all
signed, so no other true file of ours can be passed off as this version, and nothing that is not newer than the installed one is taken. **Without that file a build has no key and installs nothing**: the button opens the page, as before.

**Why not Sparkle's key**, which signs the Mac's updates:

| | A key of its own | Sparkle's Ed25519 key |
|---|---|---|
| Checking | part of .NET, which calls Windows | neither has Ed25519, so somebody else's cryptography would run as administrator |
| If it leaks | the Mac is not touched, and the other way round | both platforms at once |
| If it has to change | a new version for Windows | Mac apps that have the old one could not be updated any more |
| Cost | one more secret to keep | none |

### One click

1. **Question.** If the user is connected, the app says that the connection ends. If another user of the PC is, it says that too, and not who or with what: the service keeps that to itself, but Windows tells everybody which programs
   run, and there is one `openvpn.exe` of ours for each connection, or one `connect\passtunnel-connect.exe` in session 0 for AnyConnect. The same program in the session of a user is a sign-in and no connection. "Cancel" changes nothing. If a connection comes up while it downloads, it asks then.
   A yes is for the end of all VPN connections on this PC, because the setup ends whatever there is, and the question says so. The app itself ends only those of this user that were there then, each by its name (`sessionId`). `disconnect` carries that name, and the service compares it in the step that ends the connection. If another one of this user has come since, that one goes on, and the update stops. This counts until an administrator approves in Windows: from then on everything ends, also what has begun meanwhile.
2. **Download.** First the `.update` file, at most 4 KiB. If its signature is wrong, or it is about another version, the installer is not even fetched. Then the installer, at most as long as was signed, with its hash
   compared. Both go to `%LOCALAPPDATA%\PassTunnel\update`. GitHub sends downloads to a server of its own once: only `https` to `*.githubusercontent.com` is followed. 20 seconds without a byte end it, and so do two hours.
3. **The service takes it**, and Windows asks nothing ([below](#by-itself)). Only if the service cannot be reached, or does not take it because of its state, does **Windows ask for administrator rights**, once, for `PassTunnel.Setup.exe` in the installed folder. It is told the version and the hash that the user has seen, and whether a connection may end.
   Before the download the app has looked once more. If there is another version now than the one that was clicked, it shows that one and waits for another click.
4. **Checked again, as administrator, by the program that starts it.** Setup makes `%ProgramFiles%\PassTunnel.update`, which administrators alone can open, and goes on as a copy of itself there. That one reads the download with the
   rights of the person at the desktop, so that a link there leads to nothing that person cannot read. The signature must be ours, the version newer than the installed one, and version and hash those of step 3. The installer is
   compared before a byte of it is written, copied, and the copy compared again. It is then started without closing the file in between, so nobody can change it. Whatever was in the folder before is deleted, never started.
   The copy starts it only when the first Setup says so. That one waits 4 minutes at most, and then ends the copy without having said it.
   After the word nobody ends the copy, because it alone brings everything back. If it has not started the installer within a minute, the app calls it failed, but the installer can still start, and then goes on by the rules below.
5. **The installer runs** from there with `/UPDATE`: a window with the progress and nothing to click, and the rules under [Installing](#installing), so that a failure brings the old version back. If it fails, it says why.
   If there is a connection of anybody now, or one is being prepared, and nobody has agreed to end it, it stops before it changes anything, with the exit code 27. It adds nobody to the group, and refuses `/USER=`.
6. **Afterwards** the app opens again if the installer has closed it, not if the user had, `%ProgramFiles%\PassTunnel.update` is deleted, and how it ended is written to `HKLM\SOFTWARE\PassTunnel`, `LastUpdate`, which `passtunnel update --check` reads.

Whatever goes wrong before step 5 changes nothing: the app says it in a sentence, deletes the download as far as it can, unless it was there before the click, and still offers the page. How long the installer takes has no limit, because it can show a message that
somebody has to read. Until that is closed, `update --check` says `installing`, as long as the copy or the installer runs, by their full paths. If both are gone without a result, it says `failed`.
"Cancel" and Ctrl+C work until the service or Windows is asked.

### By itself

Issue #449. No question of Windows, no window, no message. The service does what needs an administrator.

**When.** The app downloads the update right after the daily look that has found it, checks it, and keeps it in `%LOCALAPPDATA%\PassTunnel\update`, across restarts too. It asks the service to install it as soon as all of this has held for two minutes:

- "Check for updates automatically" and "Install updates automatically" are on
- the app's window and its flyout are closed (a minimized window is open), and there is no dialog and no profile that is just being added
- nobody on this PC is connected or connecting, and this app is not waiting to reconnect
- no app runs in the Windows session of anybody else
- the last try is long enough ago: 10 minutes after one that only came at a bad moment, 1, 6 and then 24 hours after one that failed. If the app has closed for one and Setup then found a bad moment all the same (25, 27, 28), it is 10 minutes, 1 and 6 hours. After it
  has closed for nothing four times, whatever the reasons were, the app does not try that version by itself any more, so that something that stays in the way does not close and open the app again and again. A newer version or a click starts anew

The app keeps the last one in `%LOCALAPPDATA%\PassTunnel\attempts.json`, so it holds over a restart. After three failures in a row, or when it has given up, the settings say so in a quiet line, and nothing else does. The `.update` file of the daily look is used again and
not downloaded a second time, so the number of its downloads means what it meant before. If the installer cannot be downloaded, it is tried again after an hour. The download is deleted when it is not wanted any more: one of the two settings is off, betas are off, or the
newest release is another one. If a click comes during the download, the click has the last word.

**The request.** `{"op":"update","statement":"…","background":true}` on the pipe of the service, which knows the user as with [every request](WINDOWS_PRIVILEGED_SERVICE.md#updates). `statement` is the `.update` file. There is no path, no word for a command line and no way
to ask for the end of a connection.

1. The service checks the signature with the key it was built with, and that the version is newer than the installed one. It answers `send_installer`.
2. The client writes the installer into the pipe: as many bytes as were signed, and nothing around them. So the service opens no file of a user.
3. The service writes them to `state\update` in its own folder, which administrators alone can open, and compares the hash. Then it runs
   `PassTunnel.Setup.exe update VERSION SHA256 --for SESSION SID [--background]`. Session and SID are those of the client's token.
4. Setup does steps 4 to 6 of [One click](#one-click), with `state\update` in the place of the download, and `/S /UPDATE` for the installer. The second reply is `update_started`, and the app ends itself if it is still idle and the update is still wanted.

| Reply | |
|---|---|
| `send_installer` | the first one. Everything else is the last |
| `update_started` | the installer runs. How it ends is in `LastUpdate` |
| `update_not_genuine`, `update_not_newer` | the signature or the file is wrong; the version is not newer |
| `update_in_progress` | another update is at work |
| `already_connected`, `in_use`, `service_stopping` | there is a connection of this user or of another one; the service ends |
| `app_open` | the app is open in the Windows session of somebody else |
| `update_later` | this user has sent 5 installers in an hour, or an update has failed less than an hour ago |
| `update_failed` | Setup has not started it; the exit code is in `detail` |

**A silent update ends nothing.** `/S /UPDATE` gives Setup the word `--silent`. It then waits up to a minute for every app and every `passtunnel` on this PC to end, tells them nothing and ends none. If one is left, it stops with 28.

**No connection is lost in the last moment.** The service opens `state\openvpn.log` to write before it does anything for a connection, and closes it when the last of the tunnel is undone. Each of several connections does so for itself, so the file is free only when none is left. Setup opens the same file so that nobody else can write to it, and looks for our `openvpn.exe` and, in session 0, `passtunnel-connect.exe`. If one of
the two shows a connection, it stops with 27. Otherwise it keeps the file open and sends the ordinary stop, for which it waits a minute. Nobody can connect meanwhile: a connect that finds the file held is answered with `updating` and leaves nothing behind. `setup.log` says "Nobody is connected, and nobody can connect until the service has stopped"
or "Somebody is connected or just connecting, so the service goes on". Every update without the word that a connection may end does it this way. The service of 1.9.1-beta.1 differs in two points. It answers `internal_error`. And it closes the file just before it undoes the tunnel. Setup can stop it in that moment, but then the connection is ending already, and the service
undoes everything before it stops.

**While an installer runs, the new service connects nobody**, because Setup may still have to go back. It looks at each connect: if the record says `Unfinished` and the installer has its lock open, the answer is `updating`. The last step of the installation takes `Unfinished` away, and the lock goes with the installer, however that ends. So a service that Windows starts again after a crash
knows it too, after a power cut nobody waits, and nothing refuses for ever. `service.log` says it at the start: "an installer is at work, so nobody connects until it is done". If only the installer is ended and its Setup goes on, the service can connect before Setup is done.
If somebody is connected with the new version when Setup has to go back, it does not: it ends with 31, the new version goes on, and the next installer finishes the work. It is the same when the service does not confirm that it has stopped.

**Why no control codes.** The first draft asked the service itself, with a control code of its own, and the handler returned 170 when somebody was connected. Measured on windows-2025 (run 51580333886): `ControlService` reported success although the handler had returned 170 and the service went on. So Setup could not tell a yes from a no, nor from a service that does not know the code.
The file and the lock need no answer, work with the older version, and give users nothing that they could send to the service.

**Afterwards** the app is opened again in the session it was open in, if the same user is still signed in there: with `--after-update --background` as the icon alone. The first word keeps every
window away, also when Windows does not take the icon at once (it is tried again every five seconds) or when the app runs already. If it was not open, nothing is opened.

**The program that waits** for the installer does each of these on its own, so that one that fails keeps nothing from the others: go back, start the service, write down the result, open the app, tidy up. All of that is under the lock of the installer, so no other one begins in between. If another one is at work, or a Setup that goes on without its installer, it waits for that first, and after 30 minutes only opens the app. If the installer was ended after it began to exchange the files, it goes back to the
version before, as the next installer would, unless somebody is connected. A service that is just stopping is started again when it has stopped. An installer without windows has 30 minutes, far more than the limits of its steps together. After that it is ended, and the way back is the same. So no update blocks the next ones for ever. A Setup
that goes on without its installer has the same limit, but only the one that this update has started: Windows keeps that in a job.
The copy is one of the installed version. So the first update from 1.9.1-beta.1 still has the old one, which only waits, writes down the result and opens the app. Going back by itself begins with the update after that.

| Registry, `HKLM\SOFTWARE\PassTunnel` | |
|---|---|
| `LastUpdate` | `VERSION CODE TIME` of the last one that was started, with `-` for the code while it runs |
| `Updated` | `VERSION TIME` of the last one that worked. The settings show it |

**With a click or by `passtunnel update`** it goes the same way, without `background`, so Windows asks nothing there either. If the service then says that the user is connected (`already_connected`) and the user has agreed to end that, the app ends it with `disconnect` and asks again. That uses the yes up: whoever is connected then stays connected. The question of Windows cannot do that: Setup only gets the word that a connection may end, not which one. The app looks once more before it asks, but a connection that takes the place of the first while the question is open ends too, and so does any one of another user after a yes to that. The setup still waits for the app and the command to end. So the app closes itself, after a form that is open, and the command tells the app to and ends. If the service cannot be reached, or does not do it because of its state (somebody else is connected or has the app open, an update has
just failed), the app asks Windows for an administrator as in step 3. A silent update never does that.

### Who could exchange the file

| Who | |
|---|---|
| GitHub, a proxy, somebody in between | cannot: the signature is not theirs. They can keep a new version from being seen |
| another user of the PC | cannot: neither folder is open to that user |
| another program of the same user | can change the download, which the service and step 4 then refuse, also if it is another true version. It can ask the service for a true newer version itself, and gets that and nothing else ([Updates](WINDOWS_PRIVILEGED_SERVICE.md#updates)). It cannot change the copy, and nothing is started from the download |
| the same, against the question of Windows | can ask for administrator rights itself, at a moment when the user expects it, also for our Setup with a true newer version that the user has not seen. That is so without PassTunnel too. It can also change the running app, whose words then mean nothing, but not step 4 |
| a program that already runs as administrator | everything. On an account with administrator rights, Windows itself does not call its question a boundary (<https://www.microsoft.com/en-us/msrc/windows-security-servicing-criteria>) |

The question of Windows shows "Unknown publisher" until our programs are signed.

## Signing and checking a download

This is about the first download by hand. [The app's own updates](#the-proof-of-a-download) are signed with a key of ours, which Windows does not know.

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

A beta is `X.Y.Z-beta.N`, with a tag of its own ([Betas for Windows](RELEASING.md#betas-for-windows)). `next-version.sh` does not count such tags. In a program's file version, which has only numbers, it is `X.Y.Z.0`.

## Publishing it with a release

Betas have a workflow of their own ([Betas for Windows](RELEASING.md#betas-for-windows)), and the page <https://passtunnel.github.io/windows/> leads to the newest one. Stable releases do not have the installer yet, and `release.yml` is
unchanged: whether the Windows version is ready is the owner's decision. [RELEASING.md](RELEASING.md#windows-installer) says what
a release would have to do. As soon as one has the installer, the app tells its users about it.

## Checks

```sh
dotnet run --project Tests/windows/setup
```

The workflow "Windows installer" builds four installers: an older version, a beta after it, this one, and one whose service cannot start. Three more come from a job of their own
([From the published betas](#from-the-published-betas)). All parts below run at the same time, each on a fresh runner. A job beside them reads every script with PowerShell's own parser, in seconds.
A run that is started by hand can take only some `parts`, or `none` for that job alone. With `installers-from` and the number of an earlier run it builds nothing and takes the installers of that one, which is for
changes to the proof alone. Its summary says so, and which programs have changed since: such a run is no proof of them.

The first part:

1. refuse groups and wrong names after `/USER=`, a service of somebody else with our name, and a first installation that fails: nothing is left each time
2. install silently for a standard user. The app of that user, signed in since before, connects at once. After the next sign-in the user connects, too,
   through the installed service to the server in WSL. Start the installed app. `passtunnel` is found through the PATH and says the same, and nothing of it to another user
3. update while connected with two profiles, and while a `passtunnel` hangs: both connections end, the network is as before, the profiles stay
4. an update that fails while two are connected, after which the old version still connects; an older version, which is refused; the same version again, which repairs files and service
5. a silent update with a name, which adds nobody. An update, and the way back after one that was ended in the middle, while a standard user's program tries to write, rename and delete in the installed folder, `.new`, `.old`, `.undone`, `.setup`
   and `state`. Two installers at once. A file that a standard user's program has open: it is named and nothing changes, for the uninstaller too, with its exit code
6. uninstall, again with two connections and while a `passtunnel` hangs, and compare with before: the PATH, services and their settings, drivers, adapters, groups and their members, folders, registry keys and values, access
   lists, rules for names, firewall and certificates
7. install with the windows, with a picture of each, and uninstall the same way: the box for the profiles is off at first, and with a tick the profiles of
   that user go and not those of the others
8. the same while the desktop belongs to a standard user's process and the installer runs as another account: that person gets into the group, the app runs as
   that person, and that person's profiles go. A name after `/USER=` is on the first page
9. install OpenVPN after PassTunnel, and before it: it must have the same files, driver, adapters and services after PassTunnel is gone,
   and it can still make an adapter with each of its two drivers
10. a computer whose administrator forbids devices with tap-windows6: PassTunnel is installed and updated without the adapter for AnyConnect, says so and connects. Without that rule the next installer makes it
11. a service named `OpenVPNServiceInteractive` whose program belongs to another product: the same process, settings and file after installing, updating and uninstalling

After each installation in all parts, the record names the adapter for AnyConnect, an administrator may open it, and a standard user may not. Where it is left out, the record has the right word for the reason, and otherwise none.
In between it looks that nothing installed is a 32-bit program, ends an installer in the middle to see what `installer.log` says, and that this file is there after each failure and gone after each success.

On another fresh runner, beside OpenVPN 2.6.19 with ovpn-dco 1.3.3:

1. install and connect as a standard user, also twice at once, without another driver package. The evidence has the driver of each adapter, the version that is loaded, the access lists, and who may open what
2. an adapter that only administrators may open: the service gives it a list, and a standard user still may not open it. One that another program holds: it is in use, and gets none
3. connect after every adapter was off and the driver unloaded; update; repair
4. uninstall: the computer is as before, and the other OpenVPN can make an adapter
5. a newer package that nobody uses: the installer stops and changes nothing. An adapter of theirs with the device number that ours had: it stays, and ours is made anew
6. uninstall OpenVPN 2.6 while PassTunnel is there: it still connects, after the service has restarted its adapter once. Then take the driver away by force: the app's service says that the adapter is missing, and the installer repairs it
7. OpenVPN 2.6 after PassTunnel; and OpenVPN 2.6.12 with ovpn-dco 1.2.1: before PassTunnel, where the installer stops, and after it, where the service refuses to connect
8. OpenVPN 2.6.4 with tap-windows6 9.26 and without ovpn-dco: our adapter uses that driver, and theirs keeps its driver, its settings and who may open it. With 9.27 there too and unused, ours is left out. After OpenVPN was uninstalled, and our adapter with it, the installer makes it
   again with our driver, and the uninstaller leaves neither. Left out once more, and the driver of their adapter updated as the Device Manager does it: the next installer makes ours

On a runner of its own, Cisco AnyConnect with nothing but what the installer has brought: a standard user signs in to ocserv with the installed program, and the installed service carries a split tunnel, one with all traffic, and one beside OpenVPN in both orders. The program and the service are killed.
A silent update leaves a connection alone and ends with 27, once because of the open log and once because of the program alone, which then runs in session 0 without the service.
An update ends the connections and goes on with the same adapter, one that fails leaves the old version working, and the uninstaller, while connected, leaves the computer as before. All of it passed in run 51785983076 on 2026-12-25.

On a third fresh runner, updates. The older version, the beta and the one that fails are test builds (`-NoSource` with `-UpdateKey` and `-UpdateServer`), which ask a server on that runner and take a key that is made for the run and
thrown away. The script refuses both options for a build with its source, which is what others get. It also looks into the finished programs for keys and servers, and the workflow builds the version for others while the environment
names other ones.

1. a beta is not offered to a stable version, nor a newer release for the Mac alone
2. `PassTunnel.Setup.exe update`, as administrator, refuses one changed bit, another key, another true installer with and without its own signature, the installed version and a missing signature. Nothing is stopped or left.
   It does not start a true installer that lies in the protected folder, nor one that it has checked, when the program is gone that waits for it. `/UPDATE` with `/USER=` is refused, and that user is not in the group
3. the app says that a changed download is not the update, and still offers the page. The command refuses it, one with another key, and a true older one under a new number
4. betas are turned on in the app's window and "Update" is clicked: the beta is installed and the app is open again, with the same profiles and settings
   Then a connection that is only being prepared: Setup stops with 27. Another program with Setup's name is no update that runs
5. the one that fails, while something keeps the way back from working: exit code 31, and the next installer, which refuses to install, brings the beta back. Then `passtunnel update` with the one that fails: the service does it without
   a window, and `update --check` tells it. A second time the service refuses for an hour, so it goes by the question of Windows: `installing` as long as the installer's message is open, and the beta still works
6. while connected, the command wants an answer and changes nothing without one. Setup without the word that a connection may end stops with 27, and the connection stays. When another user is connected, the command says so without a name. With `--yes` it updates, while a standard user's program tries to write, rename, delete and hold everything, `.update` included. A closed app stays closed
7. the version that others get refuses what the test builds take
8. every request had only the address, the host and the name `PassTunnel`; after uninstalling, the computer is as before

### An update by itself

Each on a runner of its own (`-Part`). Where somebody sees something, that is a standard user who is signed in by Remote Desktop from the runner's Linux, with a real desktop. A program in that Windows session (`app-start seat`)
starts and clicks for the proof, and writes down every window that becomes visible, however shortly, and every `consent.exe`. The windows it does not count are those of Windows itself, by their programs; they are in
`windows-*.log` too. If nobody can sign in, the part fails.

| Part | |
|---|---|
| `silent` | first that a connection that is up, being made or ending when the setup wants to stop the service keeps it from that (27). That the watch sees a window and a question of Windows. A request while the app is closed: the beta is installed and no app opened. Then the app as an icon finds, downloads and installs the next version by itself: no window and no question, the app is an icon again with the same user's rights, profile and settings are as before, `LastUpdate` and `Updated` are right, one download. Meanwhile another user's program tries to write, rename, delete and hold everything. The new version connects |
| `silent-waits` | an open window, a minimized one, a closed one with a dialog in it, and "Install updates automatically" off: nothing for 160 seconds each, which is longer than the two minutes. Then it is installed, also after the app was started again, without a second download |
| `silent-connections` | the user is connected, with two profiles and then with one of the two, another user is, another user has the app open: nothing for 160 seconds each, and it is the same `openvpn.exe`, which still carries something. Then the update, of which the other user sees nothing. Somebody who connects while the setup waits keeps the connection (27). Up to four times somebody connects around the moment in which the service stops: whoever hears "connected" is connected, also after the update |
| `silent-refused` | another key, a changed bit, a byte before the installer, too few bytes and then the end or silence, two at once, more than five in an hour, the installed version, an older one, no member, a restricted program, a connection of the user or of somebody else. Nothing is stopped or left. |
| `silent-failures` | the version that does not start: the old one runs again, with the app, and nothing is tried again, also after a restart of the service and of the app. The installer is ended after the files were exchanged, and in another try between the two renames, when there is no installed folder: the program that waits for it goes back, and the version before runs again, with the app, and without another installer. It is ended while it stops the service, too, and once another installer seems to be at work: then nothing is touched until that one is done. In another try a file of the new version stays open: that version stays whole and connects, and the next installer goes back. The program that waits for it is ended too, as when the power goes off: after a start of the service the app takes the same version again by itself, and it is done |
| `silent-obstacles` | the user turns it off while the service has the installer already: the app stays, and nothing is installed (28). Another program keeps a file open for good (25): the app closes for it four times, with pauses of 10 minutes, one hour and six, which are not waited for but set back, and then no more; when the file is closed and it starts anew, it is installed. Another installer is ended while its setup goes on: the update leaves files and service to that one, which installs its version. The setup is held after it has started the new service: nobody can connect for 150 seconds, and at once when it is done; if the new service is ended then, the one that Windows starts connects nobody either, and the setup goes back |
| `silent-click` | the button and `passtunnel update --yes`, connected and with the app open: no question. Without the service there is one, and without an answer nothing changes. While somebody else is connected, the command asks for a yes, and that connection stays |

### From the published betas

Their updater takes only what our real key has signed, and that key is in no proof. So this is in two parts, `published` and `published-updater`, which run beside each other. To choose `published` runs both. Their jobs follow the proof in small steps
(`installer-proof-follow.ps1`), so that a [lost runner](WINDOWS_PRIVILEGED_SERVICE.md#a-lost-runner) still tells how far it was:

1. the published installer of v1.9.1-beta.1 itself, by its hash, is installed. A test build of this code, 1.99.0, replaces it as that version's setup would start it, adds the other three adapters and the one for AnyConnect, and two profiles connect at once. The same with v1.9.2-beta.1, without a window.
   Then again, while a connection is up, being made or ending, which keeps the service from being stopped (27), and while somebody connects as it is being stopped
2. the source of the first tag as a test build, 0.8.0. An update that fails, and one that is ended when all adapters are there, leave it with its one adapter and no second driver. Then it installs the older version of this code by a click, in its own way. From there on it goes by itself, with nothing to see. Here the user is the runner's own administrator, because the old way needs one. Last, the source of the second tag, 0.8.1, whose service installs this code by itself

On Windows 11, which GitHub has only for ARM64, it opens the installer up to its first page. Without windows the installer stops there with the exit code 24, after its helper has run. Windows translates it there, so this says
little about a PC with x64, and nothing is installed.

The installer, its hash, the source archive and the pictures are the workflow's artifacts.
The version of the one to try is 0.9.2. To tell a new build from the one on a computer, start the workflow by hand with another
X.Y.Z above 0.9.1: `gh workflow run windows-installer.yml --ref BRANCH -f version=0.9.4`.
With X.Y.Z-beta.N, such as 0.9.4-beta.1, whoever installs it is offered the betas after it without a setting. Such a run has only the first two parts
and Windows 11: the updates need a stable version.

If the job ends with "The hosted runner lost communication with the server", see [A lost runner](WINDOWS_PRIVILEGED_SERVICE.md#a-lost-runner).

## What stays open

- **When a program takes the driver away by force**, PassTunnel gets new adapters, but the old devices stay in Windows without a driver, also after uninstalling: all four in run 51673916492. In run 51017279381 the installer did not find it any more: Windows
  seems to delete the entry that names the device together with the driver. The step passed in run 51010414163 only because it did not look for such devices, and the device numbers there suggest the same. It does nothing
  as it is. If another program brings ovpn-dco later, Windows makes one more adapter of it ("Local Area Connection"). An administrator can remove it in the Device Manager.
- The reason of the crash in issue #408, and whether the 64-bit installer starts on that PC.
- Windows 10 and Windows 11 themselves: the runner is Windows Server 2025. It uses the driver for Windows 11; the one for Windows 10 is only seen to be in its release and signed.
- Entries Windows keeps by itself for each adapter there ever was (`Tcpip\Parameters\Interfaces`) may stay. The proof tells them and does not fail.
- **Updates were only tried against a server on the same computer**, not with a real release, and never with the real question of Windows: on the runner it is off, so the rights are there without it. So nobody has seen
  what happens when it is refused, or when the name of another administrator is typed.
- Updates by themselves: a PC that sleeps or is shut down in the middle was only tried by ending the programs. A window of a program in session 0 cannot be seen by the proof; that would only show as an update that does not end.
  Which windows are Windows' own is a list of programs, so a window that one of those showed for us would be missed, except a notification with our name. The step from the published beta with a signature of the real key was not tried.
- If GitHub answers with an old list, or not at all, the app cannot know that there is something newer, and may offer an older true version that is newer than the installed one ([Finding one](#finding-one)). It says when it last asked.
- Another user whose connection an update ends, after a yes, is only told by the message that the app closes, so not if the app does not run there. Without that yes no update begins while there is a connection. With it, and the approval of an administrator, everything ends, also a connection that begins in the last moment and those of other users.
- An app that hangs, or a `passtunnel` that waits for an answer, keeps silent updates away as long as it runs. So does an app that is open in another Windows session.
- A user who is not in the group `PassTunnel Users` gets no silent update from the own app. The button works, with the question of Windows.
- A power cut between the two renames of [step 3](#installing), or of going back, needs the installer by hand.
- A yes is for "the connection": if another one takes its place while Windows asks for the rights, that one ends too.
- The first installer by hand warns about a connection on its first page, whether there is one or not.
- If the PC is shut down while the message of a failed update is open, `update --check` says only that it failed. The reason is in `setup.log`. Nobody has left that message open for longer than a minute in the proof.
- If the local disk does not answer, the app waits for it, with an update as with the profiles.
- If the update's installer is ended by force, `%ProgramFiles%\PassTunnel.update` stays until the next update or the uninstaller.
- How the windows look above 100%: the runner's screen has no other scale. NSIS takes the scale of the main screen at the sign-in, so on a second screen
  with another one Windows enlarges the window and it is less sharp.
- SmartScreen, the question for administrator rights with another person's password, and virus scanners other than Defender. In the proof a small program stands for
  that person's Explorer. If Windows does not give the installer the rights of a real one, the app is not started from the last page, and the profiles cannot be deleted.
- The message to people in other sessions of the same computer.
- A connection of another program through ovpn-dco while PassTunnel is installed or removed.
- The driver gives the name `\\.\ovpn-dco` only to the first adapter. If that is ours and PassTunnel is uninstalled, the other OpenVPN does not find the driver until its adapter or Windows starts again, and
  works without data channel offload meanwhile, or not at all. This was read in the source. The uninstaller does not restart the adapter of another program.
- Beside an ovpn-dco that is refused, PassTunnel cannot be installed, not even for AnyConnect alone.
- tap-windows6: only 9.26 and 9.27 were tried. The runner cannot be restarted, so unloading the driver stands for that.
- **The first newer tap-windows6 of ours needs new code.** So far 9.27.0 is the only one we have shipped, so there is nothing that replaces an older one of ours: the installer would keep it. That has to be written and tried together with the new version.
- **OpenVPN installed after PassTunnel gets no TAP adapter of its own**, because its installer counts ours, which it cannot use. With ovpn-dco it does not need one. Whoever does adds it from OpenVPN's entry in the Start menu.
- **OpenVPN's uninstaller deletes `PassTunnel TAP` and the driver**, with every other adapter of tap-windows6. AnyConnect does not work until PassTunnel is installed again or updated. OpenVPN in PassTunnel goes on.
- Without `PassTunnel TAP` because of two versions of another program (`other_driver`), a newer version of that program may not be enough: OpenVPN 2.7 brings the newer driver and can leave its adapter on the old one. Then "Update driver" in the Device Manager helps, or removing that adapter, and then PassTunnel has to be
  installed again. The installer does not do it, because the adapter is not ours. The record does not say whose driver it is, and `setup.log` has only the versions.
- An adapter of somebody else named `PassTunnel TAP` keeps ours away as `not_added`, and installing again does not help until it has another name. Only `setup.log` says so.
