# PassTunnel app for Windows

What the app in `windows/PassTunnel.App` stores, how it connects, and what it cannot do yet (issue #396). It ships as a beta.
Its installer is in [WINDOWS_INSTALLER.md](WINDOWS_INSTALLER.md). [APP.md](APP.md) is the spec for the Mac. Here is what is different, or decided anew for Windows.

| Folder | |
|---|---|
| `windows/PassTunnel.App/Views`, `State` | the views, and what they show. They know nothing of files, Windows or the service |
| `windows/PassTunnel.App/Live` | what happens behind them: profiles, codes, connecting |
| `windows/PassTunnel.App/Commands` | what `passtunnel` does with the same code: arguments, answers, exit codes |
| `windows/PassTunnel.App/Windows` | the calls to Windows: DPAPI, Windows Hello, clipboard, notification area, registry, terminal |
| `Tests/windows/app`, `app-pictures`, `app-start` | the checks |

It is C#/.NET with Avalonia, and has two parts beside it:

- `PassTunnelAppCore.dll`, built from the Mac app's Swift code ([WINDOWS_C_INTERFACE.md](WINDOWS_C_INTERFACE.md)). It reads `.ovpn` files,
  decides what a profile may contain, makes the codes and puts password and code together. The app has no rules of its own for any of this.
- The service, which connects ([WINDOWS_PRIVILEGED_SERVICE.md](WINDOWS_PRIVILEGED_SERVICE.md)). The app has no administrator rights, and
  its user has to be in the group `PassTunnel Users`. If that is not so, or the service is missing or stopped, a page says it at the start.
  Somebody who is added can connect at once. Everything but connecting works without the service, too.

The app itself uses the network for one thing: once a day it asks GitHub whether there is a newer version, if the setting is on, reads what the newest one has signed, and downloads a newer one, by itself or when the user clicks "Update"
([Updates](WINDOWS_INSTALLER.md#updates)). It talks to `api.github.com` and, for that file and a download, to `*.githubusercontent.com`. Everything else goes through the service's pipe, which is on this PC.

## Process model

- One app for each user. A second start shows the window of the first and ends.
- Closing the window keeps the app in the notification area. Quit there ends it, after a question if any connection is up. It names them all, and they end too. If there is another one when the user answers, the app asks again.
- For an update that installs itself the app ends while its window is closed and nobody is connected, and comes back as the icon alone ([By itself](WINDOWS_INSTALLER.md#by-itself)).
- If the app ends in another way, the connections stay. The next start finds all of them.
- A connection ends when its user signs out of Windows, or is removed from the group. Locking the screen or switching to another user does not end it.
- "Start with Windows" is an entry of this user in the registry (`Run`), without a window at the start.
- `passtunnel connect` opens the app the same way, as the icon alone, if it is closed ([why](#which-program-connects)).

## Command line

`passtunnel` does what the app does, also while the app is closed (issue #466). The installer puts it on the PATH ([how](WINDOWS_INSTALLER.md#the-command-on-the-path)),
so it is there in every terminal that is opened afterwards. It needs no administrator rights.

```text
passtunnel status     [ID] [--json]
passtunnel connect    [ID] [--force] [--wait] [--timeout S] [--no-app] [--json]
passtunnel disconnect [ID] | --all [--wait] [--timeout S] [--json]
passtunnel toggle     [ID] [--no-app] [--json]
passtunnel code       [ID] [-c|--copy] [--json]
passtunnel copy       ID username|password|code
passtunnel list       [--json] [-q|--quiet]
passtunnel show       ID [--json]
passtunnel set        ID key=value… [--json]
passtunnel add        NAME --type code [--json]
passtunnel import     FILE [--name NAME] [--json]
passtunnel export     ID [-o FILE] [--json]
passtunnel rm         ID [-y|--yes] [--json]
passtunnel secret     ID password|totp [--json]
passtunnel default    [ID] [--json]
passtunnel log        ID [-f|--follow] [-n N] [--activity] [--json]
passtunnel route      TARGET [--json]
passtunnel diagnose   [--check-clock] [--json]
passtunnel update     [--check] [-y|--yes] [--json]
passtunnel version    [--json]
passtunnel completion powershell
passtunnel help       [COMMAND]
```

The names, options, answers, JSON and exit codes are the Mac's, so [CLI-JSON.md](CLI-JSON.md) holds here too, and so do its short forms (`ls`, `on`, `up`, `off`, `down`, `otp`, `logs`, `remove`, `delete`), `--no-input`, `--no-auth-prompt` and `PASSTUNNEL_NO_INPUT`.
What is different on Windows is on this page. The JSON has fewer fields, because the app for Windows can do less, and the messages are in English only, like the app.

The argument is the **id** of a profile, as on the Mac: `work` for the profile "Work". Somebody who types the name instead hears the id. Without an id the command takes the [default profile](#profiles), or the only one that there is;
with several and no default it says so (exit code 2). `code` takes the default if it has codes, or the only one that has.

- **`list`** needs no service: `auto_reconnect`, `id`, `is_default`, `name`, `type` (`openvpn` or `code`), `username`, `password_mode`, `otp_mode`. A saved password is called `keychain` here too.
  Only a profile that [Windows Hello](#windows-hello) protects has `protected` (`true`) and `require_auth` (`always`) as well.
- **`status`** asks the service once, about all connections, and gives up after 10 seconds. Any number of profiles can have the state `connected`: `auto_reconnect`, `id`, `is_default`, `name`, `type`, `state`, and while connected `ip`, `since` and `duration_seconds`.
  With an id it is that one alone, and the exit code is 3 if it is not connected.

Both only read. They start no app, do not touch one that runs, and decrypt nothing: no password, code, secret, key or configuration is in what they print, and neither are the words of a server, which can say anything.
Their JSON is a list in the order of the sidebar, empty without profiles.

Only on Windows, because the service there remembers it:

| Field | |
|---|---|
| `connect_milliseconds` | how long connecting took, from the moment the service began. Waiting for a fresh code is not in it |
| `last_end` | how the last connection of this profile ended: `at`, the service's `code` and `reason` ([the list](WINDOWS_PRIVILEGED_SERVICE.md#sign-in)), and `connect_milliseconds` if it had come up. Gone when the service starts again |

While the app makes a [lost connection](#a-lost-connection) again, `state` is `disconnected`, or `connecting` once the service has begun a try, and there is more. `tries` and `next_try_at` are the Mac's:

| Field | |
|---|---|
| `tries` | how many have failed. From zero again when the network is another one or the PC woke up |
| `next_try_at` | when the next one begins, or when the code comes that a try waits for. Not there while one runs or without a network |
| `reconnect` | only on Windows: the `phase` (`waiting`, also for a code, `no_network`, `connecting` or `stopped`), and `attempt` and `of`: which try of how many |

After the app has given up, `reconnect` stays with the phase `stopped`, `stopped_at` and `reason`, until the next connect: `tries_used`, `sign_in_refused`, `sign_in_in_doubt`, `sign_in_expired`,
`unstable`, `in_use`, `not_lost`, `no_use`, `unwanted`, `codes_in_doubt` or `needs_confirmation` ([why](#a-protected-profile)). This comes from the app and not from the service, so the command only believes it while that app runs, and never against the service.

If the last try failed, there is a `failure` as on the Mac, with `at`, `credentials_sent` and one of the kinds `auth_rejected`, `unreachable`, `timeout`, `cancelled` and `failed`. `error` is the
service's fixed word for it here, not a sentence.

The [exit codes](CLI-JSON.md#exit-codes) are the Mac's. On Windows they mean this:

| Exit code | |
|---|---|
| 0 | it worked. For `status` without an id, whether something is connected or not |
| 1 | the profiles could not be read (`file_error`; `list` and `status` leave out single files that are damaged, with a word about it on stderr), the profile is damaged, which a profile with codes and without its code secret is too, or has a line that the service refuses (`config_invalid`), Windows cannot decrypt what is saved, or the key of Windows Hello [is gone](#when-the-key-is-gone) (`keychain_error`), or the clipboard is in use (`internal`) |
| 2 | another command or option, or something that this profile does not have (`invalid_argument`) |
| 3 | there is no such profile (`profile_not_found`). `status ID`: it is not connected |
| 4 | something has to be typed, and nobody can (`input_required`), or [Windows Hello](#in-passtunnel) was cancelled (`auth_cancelled`) or cannot ask (`auth_unavailable`) |
| 5 | there is no service (`helper_not_installed`), or it does not run, does not answer, or refuses this user (`helper_unavailable`). Also if `status` finds a connection of a profile that is not here: better no answer than a wrong "disconnected" |
| 6 | it did not connect: `credentials_rejected`, `server_unreachable`, also if the VPN did not connect within a minute and the sign-in was not sent by then, `credentials_missing`, `other_vpn_active` or `destination_changed` ([below](#connect-and-disconnect)), or `connect_failed` |
| 7 | the VPN did not connect within a minute, and the sign-in was sent, or the time of `--timeout` was over, sent or not (`timeout`) |
| 8, 9, 10 | [`update`](#updating) |
| 130 | Ctrl-C |

**The window and the command cannot disagree**: both ask the service which profiles are connected and since when (`Live/TunnelStatus.cs`). The window asks every two seconds while
connected. It also shows how long connecting took and, when nothing is connected, how the last connection ended.

### Which program connects

**The command itself, always**, whether the app is open or closed, with the same code as a click on "Connect" (`Connector`, `Live`). It does not ask an open app to do it. The reasons:

- With `--no-app` and a closed app the command has to connect by itself anyway. To let an open app do it would be a second way beside that one, with rules that could drift apart.
- Nothing is lost by it. A [connection stays](#process-model) when the program that made it ends, and the service, not the app, decides who connects.
- What is typed at the terminal, a password or a code, goes to the service and to no other program.
- An app that hangs, or an older one after an update, is in nobody's way.

So there can be two programs of one user that connect, or more: the app and any number of commands. What they need to know of each other is in [their files](#what-it-stores), which one at a time reads and changes (`changing`):

- **A code is written down before it is sent**, by whoever sends it, and the one who comes second sees that and does not send it. It looks at the service once more, because the other one is probably connecting this very profile.
- **Two that begin with one profile at the same moment**: the service takes the first and refuses the second (`already_connected`) before it has sent anything. The second then waits for the connection of the first and says how that went.
- **Two profiles at the same moment**: the service looks at each once more after its sign-in, as with two clicks.
- **A sign-in of a command that was refused stops the app too**, as [its own](#a-lost-connection) does, whether the command still runs, has ended or was killed, and also if it was refused while the try of the app was already on its way to the service. The same goes for any other try of a command that did not come up: nobody but the user begins the next one. Two programs that each try once more could lock an account.
- **An open app hears of it** through the pipe of its second start: that there is something new to look at, and before `passtunnel disconnect` ends something, that the user wants this. It asks the service then. A command never waits for an answer and never depends on it. An app that has heard nothing sees the connection
  within two seconds if it shows one already, and otherwise when its window is opened. It knows from the service that an end was asked for, and does not take it for a loss.

**If the app is closed, `connect` and `toggle` open it** when the connection is up, as the icon in the notification area and without a window. The Mac does the same with its menu bar. It shows what is connected and [makes a lost connection again](#a-lost-connection), if the profile says so, as if it had been
connected by a click. `--no-app`, or `PASSTUNNEL_NO_APP=1`, leaves it closed. Then nobody makes a lost connection again, and nothing in the notification area shows it. It ends with `passtunnel disconnect`, or as [every connection](#process-model).

The app is not opened, and one line says so, while the connection stays:

- from a terminal that was opened with "Run as administrator", because the app would have the rights of the administrator for as long as it runs
- where this user has no desktop, for example with `runas /user:`

### `connect` and `disconnect`

`connect` returns when the connection is up or has failed. In this order:

1. It asks the service what is connected. This profile is: that is the result, exit code 0. It is just being connected, by the app or another terminal: the command waits for that and says how it went.
2. It compares the profile with the other connections, before it asks for anything. What the app would [ask in a question](#several-at-once) is here:
   - Two that cannot be together: `other_vpn_active`, exit code 6, and nothing was sent. If that is known only from the last time this profile was connected, `--force` tries it anyway. What the profile's own file says stays a no. `--force` never ends another connection. That is a matter for `passtunnel disconnect`.
   - Networks or names that both would take: a warning on stderr, and in the JSON [`warnings`](CLI-JSON.md#connectwarning). It connects.
3. It asks for what the profile [does not keep](#asked-at-each-connect), at the terminal, and nothing that is typed can be seen. With `--no-input`, or if the input or stderr is no terminal, it ends with `input_required`. A password or code can never be given as an argument, because every program of this user can read those.
4. For a [protected profile](#in-passtunnel) it says to which server the sign-in will go, and Windows Hello asks.
5. It connects, and waits for a fresh code first if one is needed. Right before the sign-in goes out it reads the profile once more. If the app has changed it or deleted it since the command began, nothing is sent: `destination_changed`, or `profile_not_found`. Whether it is still there is looked at once more when the pipe of the service is open. If it is not, nothing is sent, and the code that was reserved for it is free again.

**Ctrl-C and `--timeout` end what this command has begun, and nothing else.** The command looks for that one last time when the pipe of the service is open, right before it writes the sign-in. Up to there nothing goes out any more, also if it was waiting for a code, for a file or for the service. Then it asks the service for the end before it does anything else.
What has been written into the pipe cannot be taken back: the service may just be giving it to OpenVPN, and a server that has it may count it, also as one that was wrong. So the command says at the end what became of it: "Your sign-in was not sent.", "Your sign-in had already been sent." if the service has said so, or that it may have been, if the service did not
say. In JSON that is in the `message`. The next `connect` waits for another code unless the service has said that this one was not sent. A connection of the app or another terminal goes on, also if it began a moment earlier than this command noticed. If the service does not confirm the end within 10 seconds, the command says that on stderr, with `--json` too. A second Ctrl-C ends the command at once, and whatever it has begun
goes on without it. The time of `--timeout` begins after everything was typed. The question of Windows Hello is in it, unlike Touch ID on the Mac. When the time is over, the question is called off, and an answer that still comes does nothing.

`disconnect` ends a connection of this profile whoever made it, also one that is being made, and stops the app's [tries](#a-lost-connection) to make it again. It succeeds only when the service has confirmed the end: otherwise it is `helper_unavailable`, or `timeout` after `--timeout` seconds (60 if none are given).
It means what there was when it asked the service: a connection by its name, and whatever the app had begun by then or does by itself. If somebody clicks "Connect" a moment later, that goes on.
Nothing to disconnect is no error. `--all` is for all profiles that are here. A connection without a profile, of another program, stays, as in the app, and so does what somebody begins while the command runs, also when it was waiting for the app to give up its tries. Of what has begun since then it only ends a try of the app, which the app has [written down](#what-it-stores) as one. Any other connection stays, also if nobody could write down who has made it, and one line says so.
A command in another terminal that is only waiting for a code is not known to anybody, and goes on. Ctrl-C there ends it.

`toggle` ends a connection that is there, or being made, and makes one otherwise.

**The words of others** are never among ours. What a server answers, and the words of OpenVPN, are on a line of their own, in quotation marks, and in the JSON in `reply` or `reason`. A quotation mark in them cannot end ours. Whatever looks like a credential is `<redacted>` there, as [in the log](#code-copy-show-and-log). Characters that could change something in a terminal are left out everywhere, from the names of profiles too.

### Profiles

`set`, `add`, `import`, `export`, `rm`, `secret` and `default` do what the window does, and `passtunnel` needs neither the window nor, except for `rm`, the service. Such a command holds [the files](#what-it-stores), reads the profile as it is at that moment, and writes it.

**An open app hears of it** and shows the profile as it is now. It also reads all of them again when its window comes to the front, so one that has heard nothing is not far behind.

- **An editor that is open** stays, with what was typed. Save writes only what the user has changed there, so a setting that `passtunnel` has changed meanwhile stays too. Of the same setting, the last one counts.
- **A connection that is there goes on** as it was made. The next one has the new settings. A lost connection that the app is about to make again is made with them, or not at all if `auto_reconnect` is off by then.
- **A profile that was deleted** is not written again by an editor, and not connected by a command or an app that was waiting for a code with it. If the service had the sign-in already, and was still looking at the profile, `rm` finds no connection. Whoever has asked for that one ends it as soon as it is up, and says so.
- **Another profile can get the id of one that was deleted**, if it has the same name. Whoever was busy with the first one changes, deletes and connects nothing then, and says that there is another one now: a password that somebody was typing for `secret`, the yes to a question of `rm` or of the window, Save in an editor. For that each profile has a random mark in its file, which is no secret, stays with every change and is neither shown nor exported. Files of 1.9.2-beta.4 and older have none, which tells them from any new one. If the app learns of the other one only when Save is refused, the editor shows that one from then on, and says why nothing was saved.

What each of them does here:

- **`set`** has these keys: `name`, `order` (the place in the list), `username`, `password_mode`, `otp_mode`, `digits`, `period`, `algorithm`, `require_auth`, and for a VPN `otp_delivery`, `otp_template` and `auto_reconnect`. `require_auth` is [`always` or `off`](#in-passtunnel). The other keys of the Mac are refused, because PassTunnel would do nothing with them on Windows. All settings of one command are saved, or none.
  `password_mode=ask` and `otp_mode=ask` or `none` delete what was saved, and one line says so. The way back is `passtunnel secret`. An error never repeats a value.
- **`add`** creates an account. A VPN on Windows needs a file, so it comes with `import`.
- **`import`** takes an `.ovpn` file, or a `.passtunnel` file of any system, by its ending or by what is in it. What the file does not bring, a password or a code, is asked for at each connect until `secret` saves it, and one line says how. Without a user name `connect` says what to do (`credentials_missing`), and the app opens the editor.
  `skipped` also has the lines that only the service on Windows leaves out, with the reason `windows`. A profile that takes [files from another folder](#adding-a-profile) needs a person who agrees at the terminal, and there is no option for that: otherwise `input_required`. The command has read these files before it asks, also with `--no-input`, because only then it knows whether they can be used. Before the yes it shows only their paths, saves nothing and gives nothing to anybody. Settings of the Mac that do nothing here are named on stderr.
- **`export`** writes `ID.passtunnel` in the current folder, or the file after `-o`, over one that is there, as on the Mac. User name, password and code secret are not in it. **The private key of the VPN is**, because nobody could connect without it.
  Only this user and Windows itself can read the file, whatever rights its folder has and also if it takes the place of one that others could read. It is written beside it first, so there is never half a file. That goes for a drive that keeps rights. On a USB stick with FAT or exFAT, whoever has the stick can read it. In a shared folder others cannot open it, even if they are to have it: give it to them in another way, or change its rights. On a share of another system it depends on that system, and if it refuses such a file, that is `file_error`. An administrator of the PC can always get at it.
- **`rm`** asks, or needs `--yes`. It ends the connection of the profile first. If the service does not say whether there is one, nothing is deleted (`helper_unavailable`), because a connection without its profile would be hard to end. Without the service there is none. The file, what was saved, the activity and the entry as the default go together.
- **`secret`** asks at the terminal, and what is typed is not shown. With a file or another program as its input it takes all of that, without the end of the line: `Get-Content secret.txt | passtunnel secret work totp`, or `passtunnel secret work totp < secret.txt` in the old command prompt. It has to be UTF-8.
  A code secret alone keeps the digits, the period and the algorithm that the profile has. An `otpauth://` link brings its own.
  Windows PowerShell 5.1 gives a program a `?` for each letter outside ASCII unless `$OutputEncoding` says otherwise, and nobody can see that afterwards. Its `Get-Content` also reads a UTF-8 file without a byte order mark wrongly. So such a password is better typed, or taken from a file with `cmd /c "passtunnel secret work password < secret.txt"`. After a password with a `?` in it that was not typed, the command says so. The JSON has `id`, `secret` and `saved`. `encrypted` is missing, because everything is. For a protected profile Windows Hello asks before it is saved. After a code secret a person at a terminal sees the current code, to compare it.
- **`default`** is only for the command line. The window does not show it.

If the files are not free within 5 seconds, or the disk is full, it is `file_error` and nothing was changed. A setting that PassTunnel could not read again is refused before it is written.

### `route`, `diagnose` and `completion`

- **`route`** asks Windows which way it would take to an address, a network or a host name, which Windows looks up first. A way through a connection of PassTunnel has the name of the profile. For that it asks the service, and without one it says so and goes on. `via` is also `tunnel` for the adapter of another VPN, as far as Windows says that it is one.
- **`diagnose`** connects nothing: the version of PassTunnel and of Windows (`windows_version`), whether the service answers (`helper`, with `state`, `responding` and `error`), whether the PC is online, and for each profile what would keep it from connecting. `damaged` has the files of profiles that cannot be read. The exit code is 0, whatever it finds.
  `--check-clock` also asks the time server that Windows is set up with, or `time.windows.com`, once and only then. The question says nothing about this PC, not even its time. In a company network Windows can take the time from its domain, and the command asks the one above all the same.
- **`completion powershell`** prints a script that completes commands, options and ids with Tab, in PowerShell 7 and in 5.1. For every new window, this line goes into the file that `$PROFILE` names: `passtunnel completion powershell | Out-String | Invoke-Expression`.

There is no `pin` and `unpin`, because PassTunnel has one icon for all profiles, no `helper`, because the installer looks after the service, and no `secret-store`, because Windows encrypts. Each says so, with the exit code 2.

### `mcp`

`passtunnel mcp` is the server by which an AI assistant asks PassTunnel, on standard input and output, with one JSON-RPC message on each line. The protocol, the names of the tools and their arguments are the [Mac's](../README.md#use-with-ai-assistants-mcp).
A client starts `C:\Program Files\PassTunnel\bin\passtunnel.exe` with the argument `mcp`, and keeps it for as long as it runs.

- **Each tool is the command of the same name** (`Commands/McpTools.cs`), run with `--json` and `--no-input`, so everything on this page holds for it: `list_profiles` is `list` with the `state` of each, `get_status` is `status`, `get_logs` is `log`, `route_for` is `route`. A result is the JSON of the command, in an object where the command gives a list. An error has its codes.
- **`connect` and `disconnect` are only there with `--allow-connect`**, which the user writes into the settings of the client. Without it, an assistant can look and change nothing.
- **What it never gives out**: a password, a code secret, a code, a key or a configuration file. There is no tool for `code`, `copy`, `show`, `secret` or `export`, and none that changes a profile. The user name of an account is left out too. User name, server and addresses of a VPN are in what it reads, as in `log` and `status`, because without them it could not help.
- **What a server or OpenVPN has said** is in `reply`, `reason`, `not_set` and the log, without control characters and what looks like a credential. It stays the words of somebody else, and an assistant can take them for instructions. The texts of the tools warn of that. It is one more reason to allow `connect` only if it is wanted.
- **Nobody can be asked** for anything that has to be typed. A profile that asks for a password or a code at each connect ends with `input_required`.
  Windows Hello does ask, because its question is on the desktop and not at the terminal. `connect` of a [protected profile](#in-passtunnel) waits for that, and its text tells the assistant to say so to the user. The server is not shown anywhere before that. `passtunnel mcp --no-auth-prompt` never asks: `auth_unavailable`.
- **`wait: false`** gives the answer after a second. The connect goes on in this server, and `get_status` says what becomes of it, also while it waits for a code, which the service does not know of. If it comes to nothing, that stays there until something else is tried with the profile, by whomever.
- **A second `connect`** of a profile whose first is not over follows that one. It sends no other sign-in, also when the first is rejected. One that comes after a `disconnect` begins when that is over.
- **`disconnect` ends a connect of this server first**, also one that waits for a code. That one's answer is `cancelled`. So is that of a request that the client takes back, but nobody hears it. A `connect` without `wait` that was answered is not taken back any more, only ended by `disconnect`.
- **It stays on the PC**: no port, and the rights of the user who runs the client. Whatever can start it could run `passtunnel` as well. Only `route_for` with a name (DNS) and `diagnose` with `check_clock` ask anything of the network.
- **It ends** when its input does, after it has finished what was asked, with Ctrl-C, and **for an update**: every program from the folder of the app is [in the way of one](WINDOWS_INSTALLER.md#by-itself), and a client can keep its server for days. So it looks every five seconds whether Setup waits, and ends then with a word on stderr. The client has to start it again, which some do by themselves: one that is started while Setup is still at work ends at once with the same words. An update by itself never begins while anybody is connected.

An account has the type `code` and always the state `disconnected`, as with `status`. The texts of the tools say that it never connects.

### `code`, `copy`, `show` and `log`

- **`code`**, and `copy` of a password or a code, ask with Windows Hello first if the profile is [protected](#in-passtunnel). `code` prints the code and the seconds that are left, and to a file or a program the code alone. It does not count as used by that: the app does not know what becomes of it. `code -c` and `copy` put it on the clipboard as [the app does](#clipboard). The command is over long before it has to go from there again, so a second
  `passtunnel` without a window stays for that time, and up to five minutes longer if another program does not let go of the clipboard. A silent update [waits](WINDOWS_INSTALLER.md#by-itself) for it, as for every `passtunnel`.
- **`show`** has the settings of a profile and whether a password and a secret are saved, and whether Windows Hello protects them, never the values. Of the Mac's fields, `password_encrypted`, `totp_encrypted`, `config_file` and `connect_refusal` are missing: everything is encrypted, and the configuration is no file that somebody could open.
- **`log`** prints what PassTunnel did for a profile: connecting, codes, the sign-in, the reason for an end, by the app and by the command. That is what the Mac shows with `--activity`, which is accepted here and changes nothing. `source` is always `activity`. `--follow` works with it, unlike on the Mac.
  Whatever looks like a credential comes out as `<redacted>`, in the text and in the JSON: the saved password and code secret of the profile, tokens and answers to a challenge of OpenVPN, and what stands behind `password=`, `otp:` and the like. All but the first two are not even in the file. Where Windows cannot decrypt what is saved, over SSH for example, and for a profile that Windows Hello protects, only the last two: nobody is asked for a log.
  OpenVPN's own log, which is the Mac's `raw`, belongs to the service, and only administrators can read it: `%ProgramFiles%\PassTunnel\state\openvpn.log`.
- **`version`** has `version` and `app_path`. There is no build number on Windows, and the service always comes with the same installer.

### Where it is refused

| | |
|---|---|
| SSH, PowerShell remoting and every other sign-in over the network | the service [refuses them](WINDOWS_PRIVILEGED_SERVICE.md#who-may-ask): `helper_unavailable`, exit code 5, and the command says that this is why. `list`, `show`, `log` and `version` work. What needs [Windows Hello](#in-passtunnel) does not: `auth_unavailable` |
| Remote Desktop, or a second Windows session of the same user | works. The connection belongs to the Windows session in which the command ran, and ends when the user signs out there. An app that is open in another session of the user is told, and none is opened beside it |
| `runas /user:` | works, with the profiles of that user. The connection ends when whoever is signed in to this Windows session [signs out](WINDOWS_PRIVILEGED_SERVICE.md#when-the-user-signs-out) |
| A scheduled task or a service without a sign-in | was not tried. It has no Windows session of a user that the connection could belong to |
| Another user of the PC is connected | `connect_failed`: only one user can be connected at a time |

### Updating

`passtunnel update` does what the button "Update" does, with the same checks ([Updates](WINDOWS_INSTALLER.md#updates)). Its JSON, errors and exit codes are the Mac's
([UpdateReport](CLI-JSON.md#updatereport)). What is different here:

- **It ends before the installer does**, because it is one of the files that are replaced: with `"status" : "installing"` and the exit code 10. How it went, the next `passtunnel update --check` says in `last_update`,
  also beside `error` when GitHub does not answer.
  Its `exit_code` is [the installer's](WINDOWS_INSTALLER.md#for-administrators). While the files are being exchanged the command can be missing for a moment, so a script waits before it asks, and asks again.
- **Windows asks nothing.** If the service cannot do it, the command says why, with the exit code 9, and [nothing has changed](WINDOWS_INSTALLER.md#when-the-service-does-not-do-it). The app of this user closes for it when the setup waits for nothing else and nothing is being typed there, and opens again.
- **It ends all VPN connections of this user**, so it asks first. `--yes` answers that. They are compared by their names once more before anything ends: if one has begun since the download was done, it does not end, and the update stops.
  Without a terminal and without `--yes` it is `input_required`, and nothing is changed. While another user of the PC is connected there is no update, also with `--yes`. The command says that somebody is, and not who.
- **Without a desktop** of this user, over SSH for example, it is `update_unavailable`, and nothing is downloaded. `--check` works there.
- Betas are included if the settings of the app say so. If they are turned off while a beta is downloaded, it is not installed: `cancelled`, with the exit code 4.

## What it stores

Everything is in `%LOCALAPPDATA%\PassTunnel`, which does not go to other PCs with a roaming profile:

| File | |
|---|---|
| `profiles\<id>.json` | one profile or account, with the fields of the Mac app's `profile.json` in it. The config, with its private key, the password and the code secret are encrypted. Name, server, user name and settings are not |
| `used-codes` | which codes were sent, by the app or by `passtunnel`, encrypted |
| `session.json` | for an app that starts again while connected, or that finds what `passtunnel` has connected, for each connection: its name, when the sign-in was sent, whether the user asked for the end, and how often in a row it did not hold. Which ones there are, the service says. Once somebody has asked for the end of a connection, no other program that knows it takes that back. If the end that a user has asked for cannot be written down, the file is deleted instead: without it nothing is connected again by itself |
| `activity\<id>.jsonl` | what happened to each profile, the last 500 events, for `passtunnel log`. No password and no part of a code. The user name and the server's words are in it. Gone with the profile |
| `networks.json` | the address, networks and DNS that the last connection of each profile had, for [the question about an overlap](#several-at-once). What was left out the last time, beside another VPN for example, is kept from before. Gone with the profile, and when it gets another file |
| `reconnect.json` | while lost connections are made again, and after that was given up: for each profile which try, when, why. For the command alone. The app deletes it at its start |
| `settings.json` | the settings |
| `default.json` | the id of the default profile, for `passtunnel`. Gone with the profile |
| `update` | a folder with the download of an update, until it is installed or not wanted any more |
| `update-window` | a copy of the program that is seen while an update exchanges the files ([Installer](WINDOWS_INSTALLER.md#by-itself)) |
| `attempts.json` | which update did not work or was handed to the service, how often it failed or closed the app for nothing, and when it may be tried again |
| `updates.json` | when it was last asked whether there is a newer version, which, whether it can be installed from the app, and whether there was none |
| `running` | open while the app runs, always empty |
| `changing` | open while the app or a command changes one of the files that both use, always empty |

- **Encrypted** means with DPAPI, for this user on this PC. Another user cannot read it, and neither can a copy on another PC. Another
  program of the same user can: Windows has no boundary there. For the password and the code secret there can be one, [Windows Hello](#windows-hello).
- A file is written beside the old one and then takes its place, so it is always the old one or the new one.
- **The app and `passtunnel` write the same files.** Whoever changes a profile, `default.json`, `used-codes`, `session.json`, `networks.json` or the activity has `changing` open meanwhile, and reads the file anew first, so nothing of the other one is lost. If one does not get it within 5 seconds, it sends no code, and for the next half minute it tries only for a moment each time, so that the waits of one connect do not add up: a code that cannot be written down is not sent. The other files it leaves as they are, also when one of them cannot be read or written. Then a line is missing in the activity, the next start asks once more about an overlap, or the app takes a connection for one of another program: it shows it, and does not make it again when it is lost.
- **What is asked at each connect is not stored.** If the user chooses that for a password or a code secret that was saved, Save writes the file without it.
- Files of 0.9.2 open as they are. The other way round, 0.9.2 names an account, and a profile that asks for something, as damaged and leaves it alone. Such a
  profile has `"version": 2` for that: 0.9.2 would send its password without the code. A profile that Windows Hello protects has [version 3](#the-file). All other files keep version 1.
- "Reconnect automatically" is the Mac's field `auto_reconnect` in the profile. A file without it is off. 0.9.5 and older read files with it, keep it and do nothing with it, so they stay at version 1.
- **A damaged profile** is left as it is, and named in the sidebar. The others work. It counts as damage too if a profile with codes has no
  code secret, because the app would send the password alone.
- If Windows cannot decrypt a profile, for example after an administrator has set a new Windows password, it stays in the list, and the app asks for its file and secrets again. A code
  secret can also be removed in the editor.
- Secrets are never in a log or an error. In memory they are overwritten after use where .NET allows it. What is typed into a
  field is a .NET string, which cannot be. So is what a command looks for when it takes a secret out of an error or a warning. The app asks Windows to leave its memory out of crash reports.

## Adding a profile

The review page shows what the library found in the `.ovpn` file, before anything is stored: servers, certificates, and the lines left out, also those
that only the service leaves out on Windows. The files the profile names are taken into it.

A profile can name **files outside its own folder**. One from somebody else could take any file of the user that way, and send it to its server. The page
shows their full paths, and the profile can only be added once the user allows it. The app has read these files by then, but has shown, stored, used and sent nothing of them. No path in a profile leads to a server: `\\server\share`, devices and links are refused before anything is opened. A drive letter that the user has
connected to a share is his own.

A code secret alone makes codes as nearly every server has them: 6 digits, 30 seconds, SHA-1. In a profile that has other settings already they stay as they are, as on the Mac. An `otpauth://` link, also one in a QR code, brings its own settings. Under
"Advanced", below the code, the user can choose them, here and in the editor: 6 to 8 digits, a period of 1 to 600 seconds, SHA-1, SHA-256 or SHA-512, as in
the library. It is open from the start when they are not the usual ones. The code changes at once, to compare it with an authenticator app. For a saved profile
that needs no secret from the user: the app decrypts the saved one for each code that it shows, as for the profile's page, and saves only the settings.

### From a QR code

The field for the code secret takes a QR code as well, for a new VPN, for an account and in their editors. What is in it goes the way of a pasted `otpauth://` link:

- **Scan QR on screen**: a code that is on any of the screens now.
- **Choose image…**, or an image file dropped anywhere on the form: PNG, JPEG, GIF, BMP or WebP. A picture dragged out of a browser is often no file, and is
  not taken.
- **Paste**: a copied file, else a copied picture, else text. If the picture has no code and there is text, the text is used, because Excel for one copies both.

The first `otpauth://` link counts, as on the Mac. Other codes beside it do not matter. Codes that count and the export of an authenticator app are refused, in the Mac
app's words.

**The picture** can come from anybody. A file has at most 32 MB, and a picture 50 million pixels, which is checked before it is unpacked. The search tries a
limited number of the marks that a QR code has in its corners, because the time grows with their third power, and begins nothing new after 8 seconds. After 30
seconds the form goes on without an answer, and the search is stopped, as it is when the user goes on to something else. That takes as long as the attempt it is
at. Only one picture is read at a time, so the next one waits for it. Text from the clipboard does not. The clipboard is not read on the thread of the window,
because the program that copied may make the picture only when it is asked for. Nothing is written to a file, and the pixels are overwritten when the search is over. The text of the code is a .NET
string for a moment, as one that is pasted.

**The screen** is only looked at after a click, once. The app's own windows disappear for about half a second, so that they cover nothing and are not in the picture:
Windows "cloaks" them, which leaves them where they are, with the keyboard. If Windows gives no picture within 3 seconds they come back without one, and until it has
answered no other is asked for. Every screen is taken in its own pixels. On Windows there is no permission to ask for,
and no choice of a window as on the Mac.

[ZXing.Net](https://github.com/micjahn/ZXing.Net) finds the codes (Apache-2.0). It is only managed code, for any processor, and needs no other package. The alternatives with
native code, such as OpenCV or zxing-cpp, would add a library to ship and to keep safe. Skia opens the pictures. It comes with Avalonia anyway.

## Asked at each connect

"Ask each time", beside the password and the one-time code, leaves either or both out of the profile (`password_mode` and `otp_mode` are `ask`, as on the
Mac). The code format can still be chosen, except when the server has a field of its own for the code.

- With "Ask each time" for the code there is no field for a secret, and a search for a QR code that is still going on ends without a result.
- Connect then asks in a dialog in the window, also when it came from the notification area. Nothing is sent before everything is typed.
- What was typed goes to the service like a saved value. It is for this one connect: not stored, not in the activity, a notification or "Copy details". Of a
  generated code the activity shows the first half, of a typed one nothing.
- Cancel, Esc and closing the window end the question, and nothing has happened. If another connection has to end first, it stays until all is typed.
  If by then there is one more that [overlaps](#several-at-once), the app asks about that, and for the password or code once more.
- After a refused sign-in nothing is tried again. "Try again" asks anew.
- If a form is open in the window, a connect from the notification area only shows the window, so that the form is not lost.
- The user name is always saved. The Mac can ask for that too.

## Windows Hello

"Ask with Windows Hello before connecting" in the editor protects the saved password and the saved code secret of one profile (issue #507). For an account it says "before copying". It is **experimental**, and off for every profile at first.
It is the counterpart of [Confirm with Touch ID](../SECURITY.md#confirm-with-touch-id-secure-enclave) on the Mac. It is not a question that PassTunnel asks and could leave out: without the answer of Windows Hello PassTunnel cannot decrypt the two either.
What it does and does not protect from is in [SECURITY.md](../SECURITY.md#windows).

It is there when Windows Hello is set up on the PC, and the profile has a password or a code secret saved. Otherwise the switch is grey and says why. A new profile has to be saved first. It never falls back to something weaker.

| | Windows Hello asks |
|---|---|
| The list, the status, the log, exporting | no |
| Connecting | once, each time |
| Making a lost connection again | no, [unless the PC slept](#a-protected-profile) |
| Showing or copying a code, copying a password | yes |
| A new password, code secret or configuration, or taking the two secrets away or one of them | yes, on Save |
| Name, order, user name, code format and other settings | no |
| Turning it on | yes, [more than once](#how-it-works) |
| Turning it off | yes |
| Deleting the profile | no |

- **An answer is for one thing only**, with one exception: after "Show code", or after something was copied, the code is there for a minute, and what is copied from this page in that time needs no other answer. That is **also the password**: whoever has confirmed for the code can copy the password within this minute without another question, and the other way round. Connecting does not use that minute. The code is hidden at once when the screen is locked, the session goes to another user or to Remote Desktop, or the PC sleeps.
- **Connecting** asks in this order: about an [overlap](#several-at-once) and for what is [not saved](#asked-at-each-connect), then with Windows Hello, and only then it ends another connection, waits for a fresh code and sends. So whoever cancels has sent nothing and lost nothing.
- **Another connection** that the user has agreed to end ends after the answer, also if it was lost meanwhile and the app has made it again or is about to. One that somebody has begun anew since the question stays, and is still made again if it is lost.
- **The server** is on the page right before Windows asks, and it comes from the configuration itself and not from the file's field for the list. With several servers it is the first, and how many more there are. Windows shows a window of its own, and PassTunnel cannot write anything into it.
- **Save** waits with the form open, and takes nothing new meanwhile: no file, no picture and no secret. Cancel ends the question first, and the form is as it was. Nothing is saved without the answer.
- If a command has turned the protection on or off since the form was opened, a new password, code secret or configuration is not saved, because the switch in the form shows something else. The form opens again as the profile is now, and says why. What was typed has to be typed again.
- **An answer that comes too late does nothing**: after Cancel, after the profile was deleted, or if one byte of its file has changed since it was read. That holds until the sign-in goes out, also while a connect waits for a fresh code: it is looked at for the last time when the pipe of the service is open. The app holds no [file](#what-it-stores) while Windows asks.
- **The digits, period and algorithm** of a saved code secret are not in the editor while it is hidden. `passtunnel set` changes them, or the secret can be entered again.
- If neither of the two is saved any more, the protection ends: there is nothing left to protect. So Windows asks for that as well, also when they go because the profile asks at each connect from now on, or gets a configuration without a sign-in. If [the key is gone](#when-the-key-is-gone), it works without an answer: nobody could use them any more.

### How it works

1. Windows has one key of PassTunnel for each user, with the name `PassTunnel`. It is made when it is needed for the first time, and never replaced. Windows uses it only after a fingerprint, a face or the PIN. PassTunnel never sees the private part.
2. Each profile has 32 random bytes, the challenge, which is no secret. Windows Hello signs it: RSA as in PKCS#1 v1.5, where the same input always has the same signature.
3. HKDF-SHA256 makes two keys from the signature, with the challenge as its salt: one for the password, one for the code secret. Neither the signature nor the keys are written anywhere, and both are overwritten after use.
4. Each of the two secrets is encrypted with its key (AES-256-GCM), with a new nonce each time it is written. DPAPI encrypts the result once more, as for every profile, so another user or PC can do nothing with it.

What is encrypted **belongs to the profile, to its place there, and to the configuration** (the additional data of GCM). If anybody changes the configuration outside PassTunnel, a server in it for example, the password cannot be decrypted any more, and nothing is sent. The user name and the code format do not belong to it: they cannot take the password to another server.

**Turning it on proves that it works on this PC.** Microsoft does not promise that the signature stays the same. So the app has Windows Hello sign the challenge twice, checks that each signature is one of PKCS#1 v1.5, and that what the first one encrypts can be decrypted with the second. That is why Windows asks several times, and the switch says so beforehand.
If any of it fails, nothing is saved and the app says that Windows Hello on this PC cannot be used for this. Each later signature is checked too, and before a file is written the app decrypts what it is about to write and compares it.

### The file

| In `profiles\<id>.json` | |
|---|---|
| `version` | 3. An older PassTunnel names such a profile as damaged and leaves it alone. It would lose `protected` when it saves |
| `protected` | `format` (1), `key`, the SHA-256 of the public key, and `challenge`. This alone says that the profile is protected |
| `password`, `code_secret` | as above. One that only DPAPI has encrypted, beside `protected`, makes the file damaged |
| `require_auth` in `profile` | `always`, as on the Mac. Changing it by hand changes nothing |

A profile without the protection keeps its version and has none of this. Old copies of its file stay as they were: **turning it on does not protect a backup from before**.

### A protected profile

- **"Reconnect automatically"** works for it. The app then keeps the password and the code secret from the moment it connects, and [makes a lost connection again](#a-lost-connection) without a question. They are in its memory, encrypted by Windows (`CryptProtectMemory`), so they do not get into the page file in the clear. A program of the same user that reads the memory of the app can still get at them.
  If the setting is off, nothing is kept.
- They are dropped when the user ends the connection, the app gives up or is closed, the profile is deleted or gets another password, code secret or configuration, and **when the PC sleeps**. Locking the screen does not drop them, so a connection comes back behind the lock.
- **A connect that the PC sleeps in** sends nothing that was confirmed before the sleep. While it waits, for a fresh code for example, it ends, and says that Windows Hello has to ask again. So does a try to make a lost connection again. If its sign-in was out already, the connection can come up, but nothing is kept for it. Windows tells the app about a sleep. A command hears nothing of it, and takes it for one when it did not run for more than 10 seconds.
- Without them the app does not ask by itself. It gives up (`needs_confirmation`), with a notification. A click on that opens the window and connects, and Windows asks. So it is after sleep, after a restart of the app, and for a connection that `passtunnel` made.
- "Connect" from the notification area opens the window, because the server is shown there. If a form is open in it, the form stays with what was typed, and the server is on the page **behind** it.

### In `passtunnel`

- `connect`, `toggle`, `code` and `copy` ask, and so do `secret` and `set` where the table says so. A line on stderr says what for before Windows asks, and `connect` names the server. Each command asks anew.
- `passtunnel set ID require_auth=always` turns it on and `off` turns it off. The Mac's `connect`, which leaves the codes without a question, is refused.
- Cancelled is `auth_cancelled`. If nobody can be asked, because Windows Hello is not set up, in an SSH session, when nobody answers for three minutes, or with `--no-auth-prompt`, it is `auth_unavailable`. Both have the exit code 4, and nothing was sent or saved. `--no-input` alone does not keep the question away.
- If the profile was changed while Windows asked, or before the sign-in went out, it is `destination_changed`. If the PC slept after the answer, it is `auth_unavailable`. Nothing was sent then.
- What Windows did not [set](#connecting) is not repeated by a command that only followed the connect of another program: it does not know the password, and could not take it out of the server's words. It says that there is something, in `not_set` of the JSON as well, and the app shows what.

### When the key is gone

Windows deletes the key when the PIN is reset ("I forgot my PIN"), and maybe with other changes to the account. Nobody can decrypt the two secrets then. There is no second copy, because that would be the weakest point of all this. The editor says so beside the switch.

- The app tells three cases apart. **The key is gone**, or there is another one: the secrets have to be entered again. **The configuration or a secret was changed outside PassTunnel**: the configuration has to be replaced too. **Windows cannot ask now**: everything is still there, and it may work in a moment. The first two are `keychain_error` in `passtunnel`.
- Nothing is deleted or overwritten in any of them. Entering only one of two secrets is refused, because the other one could not be used. All that is saved has to be replaced in one go, in the editor. Whoever no longer wants one of them, or both, takes it away there.
- The new ones get a new challenge and the key that there is now, and the same proof as when it was turned on.

## Accounts

An account is a name with a user name, a password, a one-time code, or any of them, and no VPN (type `code` in the library). "New account…" is on the page
"Add a VPN". It is in the same list, with a person in the place of the status, and shows its code. It never connects and has no switch in the notification
area. Each part has a button to copy it, the user name too, and all go [the same way as a code](#clipboard).

## A code is used once

A server takes each one-time code once, and some lock an account after a few that are wrong. So:

- **Before** a code goes to the service, the app writes down that it was used. If it cannot, it does not connect. `passtunnel` does the same with the same file, so the two never send one code twice, also not when they begin [at the same moment](#which-program-connects).
- Whether a code was really sent is what the service says (`signInSent`). Only if it says no, the code can be used again. No answer counts as sent.
- If the code of this moment was used, the app waits for the next one, also after a restart. "Wait for a fresh code" makes it wait as well when the
  code is about to end.
- This belongs to the code secret and not to the profile, because two profiles for one account have the same codes.
- It also belongs to the period. A secret has other codes with another one, so after a wrong period was put right nobody waits for a code that was never sent.
- Codes of the last three days are kept, and at least 32, in case the clock is set back. If `used-codes` cannot be read, every
  code up to that moment counts as used, and that is stored too, each time it happens anew. The clock may have been ahead before, so for three days no code is sent without the user.
- After a sign-in was refused, nothing is tried again by itself. That also holds for a [lost connection](#a-lost-connection).
- All this is for codes that the app makes. One that the user types is sent as it is, as on the Mac: the app does not know when it ends.

This holds for one user of one PC. **Two Windows users with the same VPN secret** know nothing of each other, and neither do two PCs or a phone: each can
send the same code once. The second is refused by the server, and its user has to wait for the next code.

## Several at once

Each profile connects, ends and is made again by itself, up to four at a time. The app looks up everything the service says by the profile, and ends a connection only by its name
(`sessionId`): without the name it would end all of them. It makes the name itself, at random, and sends it with `connect`. So from the start it knows which connection, and which end, is its own.
Every reply to `status` is about all profiles, and the app takes it for all of them, whichever of them it asked for. Only one that is older than the app's own last connect or disconnect does not count.

- **An overlap** is asked about before anything is sent, as on the Mac: what both tunnels would take, in a table, and Cancel, "Connect both" or "Switch to". Switch ends the connections that the question names, and no other. "Connect both" is for those alone as well.
- **A connection without a profile here** can be of another program that uses the service. The app does not end it, but names it under the list of profiles, with a button that ends what is named there. Only one that the app has made itself is ended without a word: its profile was deleted. Such a connection is not in the
  question about an overlap. If it rules out the new one, the service says so after the sign-in.
- **A yes to an end is for one connection**, by its `sessionId`, not for the profile. If that one is gone, the end is done, and nothing else ends. A question to end, delete or quit is asked again if there is another one by the time of the answer. A connection of this profile that another program has made is shown and not
  [made again](#a-lost-connection). So a click on Connect also takes a connection that is there already as it is. If that one has ended by the time the app looks, the app says how, and does not sign in by itself. Only Cancel stops whatever the app's own connect becomes.
- What the connected one takes is what the service reports. What the new one will take is only known after its sign-in, so the app goes by its configuration and by what it had the last time (`networks.json`). If the service left something out then, the configuration still counts for that. Its DNS lines count as the service reads them: `DOMAIN-ROUTE` says nothing there, unlike on the Mac.
  Not known before: names that a connected VPN with all traffic has listed itself, and a DNS server that the service will not use because another VPN has a route to it. Both are shown afterwards, among the settings that were not applied. A profile that was never
  connected, and has nothing of it in its file, is connected without a question.
- **Two that cannot be together** have no "Connect both": if one carries all traffic of the PC, and the other does too, or takes more than a /8 of the public internet with all its routes; if the new one carries all traffic, and the connected one has routes past the VPN (`net_gateway`) other than the way to its own server or to that of the new one; or if one gives the PC an address in a network that the other uses too. The service decides that, after the sign-in, so its
  no comes with a sentence of its own that names the other VPN. Of the routes past the VPN in the other profile, those count that the service has set, and not those that it says it left out. It names at most 20 things, and fewer in a very long reply; what it does not name counts as set.
  The app knows the same rules, but not the VPN servers that the connections have found, nor routes past the VPN that a server gives and the profile does not have, nor what the new one will get if that is not what it had the last time. If the two profiles have servers with names, it takes one single address past the VPN for each of them as the way there.
  The other way round, beside a VPN with all traffic, such routes past the VPN are left out, and shown among the settings that were not applied.
  A [lost connection](#a-lost-connection) is not tried again beside one that rules it out, by what the service says right before.
- What overlaps is worked out by the library (`tunnel-overlaps/find`), with the rules of the Mac for its question.
- The answer is for the connections in the question. If another one has come up by then, or one that was to stay cannot any more, the app asks again.
- Switch in the notification area is for one profile. "Disconnect all" is there while more than one is connected.

## Connecting


- When a connection drops there is a notification, if the setting is on, and the reason on the profile's page. It has no buttons. A
  connection that the user ended is no drop. If the server or a route was lost within 150 seconds after this PC's network changed, the app says that the network changed.
  OpenVPN's own word for a lost server, such as `connection-reset`, is only in the service's log and reply and in "Copy details".
  The line about the end has the service's time, because the app can learn of it much later, when the PC wakes up.
- Address, routes and DNS come from the service's reply. So does the line of a profile that the service refuses.
- What a server says when it refuses is shown as it is, except when the password, the code or both together are in it, also in Base64, hex or the usual
  escapes. Then its words are left out everywhere. They are left out as well when it refuses after the connection was up, because the app no longer knows what it sent.
- "Copy details" is for the user's IT team. It has the server and the reason, but no user name, not even inside the server's own words.

## A lost connection

"Reconnect automatically if the link drops" in the editor makes a lost connection again without the user. It is off for every profile at first, also for those that were there before. It is not possible for
a profile that asks for its password or code: what was typed is not kept. For one that Windows Hello protects there is [more](#a-protected-profile). The rules are in `Live/Reconnector.cs`.

**No account may get locked by it.** That comes before everything else:

- Only a connection that was up is followed, and only if it got lost: the server or OpenVPN is gone, the address changed, something took away the routes, DNS or the filter, or the service ended or started
  again. Not if somebody ended it, the user signed out, or the server asked for a new sign-in.
- Right before it sends anything, also after a wait for a code, a try asks the service once more. If another program has signed in with this profile since the connection was lost, the app stops, whatever became of it. `passtunnel` counts as one too until its connection is up.
  While it waits it stops as soon as any reply of the service has such an end. And with its sign-in the app tells the service which end was the last one it has heard of. If there has been another one since, [the service begins nothing](WINDOWS_PRIVILEGED_SERVICE.md#what-it-says-about-a-connection), and the app looks once more.
  An app or a service of 1.9.2-beta.4 or older does not have this last safeguard. During an update an old one can still run beside a new one for a moment. Then there is only the look right before.
  It knows its own connections by their names, and looks at no times: a clock can be set back. If the last end that the service has is not of the connection that the app was following, nobody knows how that one ended, and nothing is tried.
  The service only keeps the last end of each profile. One that a later end has replaced before the app looked is not noticed.
- A try is followed by another only if the service says that **no sign-in was sent**. After one that was refused, after one that was sent and did not connect, and when nobody knows, the app stops and says so.
- A connection that drops again within 2 minutes counts as a failed try. After the third in a row the app stops, because each of them is a sign-in.
- The codes go the usual way: each is written down before it is sent and never sent again. A try waits for the next code if this one was used, or has 5 seconds or less left, whatever the setting says.
  A code with a period of 5 seconds or less always has so few, so there it is sent if it was not used. While nobody knows [which codes were used](#a-code-is-used-once), the app stops.

**When:** after 5, 15 and 45 seconds, then every 30, ten tries in all. Without a network (no adapter with a gateway, apart from the VPN's own) it waits, for as long as it takes, and tries nothing. A network that comes or changes
begins the count again, with a try after 2 quiet seconds. So does waking up, with a try 30 seconds later at the earliest: a laptop with Wi-Fi was measured to find names again after 42 seconds, and a PC can wake up for a moment only.
From the moment Windows says that it sleeps until it says that it woke up, or the app ran on for 5 minutes, nothing begins, because a try that sleep cuts off can have sent its sign-in.
The app notices sleep because Windows says so and because its own clock stood still; both, and a change of
network with them, only move the time of the one next try. A try that waited for its code meanwhile sends nothing, does not count, and begins again after the same quiet time.

**Each try begins with what the service has.** If this profile is connected, somebody else did that, and the app shows the connection. One of `passtunnel` it makes again when it is lost, one of another program it does not. Those of other profiles stay as they are; only if one of them [rules this one out](#several-at-once) the app stops. Unlike a click on Connect, a try never ends a connection. If a try gets no reply,
the app asks what the service has: it goes on with its own connection, and otherwise stops and says that it does not know. Cancel ends only a connection of this profile.

**The user's word ends it at once**, for the profile it is about, also a try that is running: Cancel, connecting it, deleting the profile, turning the switch off, Quit. So does Windows when it ends the app, for a sign-out or an update. A connection that
the user wanted to end, and that the service did not confirm as ended, is not made again later.

**After a restart of the app** no wait and no try goes on. A connection that is still up is followed as before, because the switch says so. `session.json` keeps what counts for that: its name, whether the user asked for its
end, and how often in a row it did not hold. A connection that the file does not know is shown and not followed.

The page, the list, the notification area and `passtunnel status` show which try it is, when it comes, and why the app gave up. "Notify when a connection drops" also covers "reconnecting", "connected" and "could not reconnect", whether the window is
visible or not.

What is different from the Mac (decision D-7 in [ARCHITECTURE.md](ARCHITECTURE.md)):

| Mac | Windows |
|---|---|
| tries again after some failures even if the sign-in was sent | never |
| three tries, up to ten if the server does not answer | one count of ten, because only tries without a sign-in are repeated at all |
| no limit for a connection that comes up and drops again and again | stops after the third |
| needs `unattended` | the same thing: neither password nor code is asked |

## Clipboard

A copied code, password with code, or part of an account is marked so that Windows keeps it out of the clipboard history and the cloud. If a mark cannot
be set, nothing is copied. It is removed after the time in the settings, and when the app ends, but only if it is still there. While another program
has the clipboard open, the app tries again every second; at the end for 10 seconds, so that it can be closed.

## What it cannot do yet

- FortiGate, Cisco AnyConnect and Palo Alto GlobalProtect. It has OpenVPN and codes only.
- Connect by itself at the start. A lost connection it can [make again](#a-lost-connection).
- Make a connection again when the server asks for a new sign-in. The service's answer does not tell a server that only wants a new code from one that has refused the old session.
- Start a new profile from a QR code, as the Mac app does. It is read where a VPN or an account asks for its code secret.
- Show what happened to a profile before the app was started. The list in the window begins anew with each start; `passtunnel log` has all of it.
- Open or save share files (`.passtunnel`) and check the clock in the window. [`passtunnel`](#profiles) can do both.
- Groups, and asking for the user name.
- Protect the private key in a configuration with [Windows Hello](#windows-hello), or a profile that signs in with a certificate alone.
- What the service cannot do, IPv6 in the tunnel among it ([Limits](WINDOWS_PRIVILEGED_SERVICE.md#limits-and-open-points)).

## Checks

| Where | What |
|---|---|
| `Tests/windows/app` with the library | the logic, with a made-up clock, service and clipboard. Runs on a Mac too |
| the same with `windows` | the real DPAPI, clipboard, screen, pipe and single instance, and for `passtunnel` the question at a terminal, the input from another program, the programs that it leaves behind, the way to an address and the completion in both PowerShells |
| the same with `whole` | the app without its window and the real service: a standard user imports a profile, connects with a code, uses a page and a name behind the server, starts the app again, connects with the next code and quits. Then it loses the connection and makes it again: `openvpn.exe` is killed, a route is taken away, the server goes silent, the process is held for 40 seconds, which is the closest a runner comes to sleep, and at the end the PC gets another gateway while the app waits. Each sign-in has a code of its own, and after Cancel none follows. With two connections at once: one ends, or loses its server and comes back by itself, while the other goes on; `status --json` has both, a new app finds both, and quitting ends both. Two in one network, and two with all traffic: the service refuses the second, and the next time the app knows it before it asks for anything. A user outside the group, and one whose service is stopped, get the right page |
| `Tests/windows/app-pictures` | every view in light and dark, with example data, and what can be dropped on them |
| `Tests/windows/app-start` | the real window, for a new user and with a stored profile, in light and dark |

For `passtunnel` the logic has a stand-in for the terminal, the app and the service (`Shell.cs`): each command with and without `--json`, each exit code, and the app and the command in each other's way. The installed command connects for real in the part
[`command`](WINDOWS_INSTALLER.md#the-command-connects) of the installer's checks.

```sh
PASSTUNNEL_C_INTERFACE=1 swift build -c release --product PassTunnelAppCore
dotnet run --project Tests/windows/app -- LIBRARY
dotnet run --project Tests/windows/app-pictures -- FOLDER
```

The rest runs on GitHub: `whole` in the workflow "Windows OpenVPN tunnel", because it needs a server, and everything else in "Windows".
**Not tried:** Windows Hello itself with a person in front of it: what it signs on PCs of different makers, whether its window comes to the front from the window, the notification area, a terminal and an MCP client, what a changed and a reset PIN do, Remote Desktop, and a PC without a TPM. The checks have a stand-in for it. A real lock of the screen, a real sleep, a real change from Wi-Fi to cable, and Windows ending the app for a sign-out or an update while it reconnects.
