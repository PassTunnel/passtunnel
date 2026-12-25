# PassTunnel app for Windows

What the app in `windows/PassTunnel.App` stores, how it connects, and what it cannot do yet (issue #396). It ships as a beta.
Its installer is in [WINDOWS_INSTALLER.md](WINDOWS_INSTALLER.md). [APP.md](APP.md) is the spec for the Mac. Here is what is different, or decided anew for Windows.

| Folder | |
|---|---|
| `windows/PassTunnel.App/Views`, `State` | the views, and what they show. They know nothing of files, Windows or the service |
| `windows/PassTunnel.App/Live` | what happens behind them: profiles, codes, connecting |
| `windows/PassTunnel.App/Windows` | the calls to Windows: DPAPI, clipboard, notification area, registry |
| `Tests/windows/app`, `app-pictures`, `app-start` | the checks |

It is C#/.NET with Avalonia, and has three parts beside it:

- `PassTunnelAppCore.dll`, built from the Mac app's Swift code ([WINDOWS_C_INTERFACE.md](WINDOWS_C_INTERFACE.md)). It reads `.ovpn` files,
  decides what a profile may contain, makes the codes and puts password and code together. The app has no rules of its own for any of this.
- `connect\passtunnel-connect.exe`, which signs in to Cisco AnyConnect servers with the rights of the user ([below](#cisco-anyconnect)).
- The service, which connects ([WINDOWS_PRIVILEGED_SERVICE.md](WINDOWS_PRIVILEGED_SERVICE.md)). The app has no administrator rights, and
  its user has to be in the group `PassTunnel Users`. If that is not so, or the service is missing or stopped, a page says it at the start.
  Somebody who is added can connect at once. Everything but connecting works without the service, too.

The app itself uses the network for one thing: once a day it asks GitHub whether there is a newer version, if the setting is on, reads what the newest one has signed, and downloads a newer one, by itself or when the user clicks "Update"
([Updates](WINDOWS_INSTALLER.md#updates)). It talks to `api.github.com` and, for that file and a download, to `*.githubusercontent.com`. Everything else goes through the service's pipe, which is on this PC, except the sign-in to a Cisco AnyConnect server.

## Process model

- One app for each user. A second start shows the window of the first and ends.
- The icon in the notification area is the one for "connected" while at least one connection works. One that is interrupted does not count, and the text says so: "1 connected, 1 interrupted".
- Closing the window keeps the app in the notification area. Quit there ends it, after a question if any connection is up. It names them all, and they end too. If there is another one when the user answers, the app asks again.
- For an update that installs itself the app ends while its window is closed and nobody is connected, and comes back as the icon alone ([By itself](WINDOWS_INSTALLER.md#by-itself)).
- If the app ends in another way, the connections stay. The next start finds all of them.
- A connection ends when its user signs out of Windows, or is removed from the group. Locking the screen or switching to another user does not end it.
- "Start with Windows" is an entry of this user in the registry (`Run`), without a window at the start.

## Command line

`passtunnel` says what the app would show, also while the window is closed. The installer puts it on the PATH ([how](WINDOWS_INSTALLER.md#the-command-on-the-path)),
so it is there in every terminal that is opened afterwards.

```text
passtunnel list   [--json]
passtunnel status [--json]
passtunnel update [--check] [-y|--yes] [--json]
```

`list` and `status` only read. They start no app, do not touch one that runs, and decrypt nothing: no password, code, secret, key or configuration is in what they print,
and neither are the words of a server, which can say anything.

The JSON has the names and the meaning of the Mac's ([CLI-JSON.md](CLI-JSON.md)), with fewer fields, because the app for Windows can do less. It is a list in the order of the sidebar,
empty without profiles. Without `--json` the same is there for people.

- **`list`** needs no service: `auto_reconnect`, `id`, `name`, `type` (`openvpn`, `anyconnect` or `code`), `username`, `password_mode`, `otp_mode`. A saved password is called `keychain` here too.
- **`status`** asks the service once, about all connections, and gives up after 10 seconds. Any number of profiles can have the state `connected`: `auto_reconnect`, `id`, `name`, `type`, `state`, and while connected `ip`, `since` and `duration_seconds`.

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
`unstable`, `in_use`, `not_lost`, `no_use`, `unwanted` or `codes_in_doubt`. This comes from the app and not from the service, so the command only believes it while that app runs, and never against the service.

If the last try failed, there is a `failure` as on the Mac, with `at`, `credentials_sent` and one of the kinds `auth_rejected`, `unreachable`, `timeout`, `cancelled` and `failed`. `error` is the
service's fixed word for it here, not a sentence.

A sign-in to a Cisco AnyConnect server goes on in the app, before the service has anything of it. So the app writes it into `sign-ins.json`, and the command shows it: `state` is `connecting` as long as
that app runs, and a sign-in that failed is a `failure` until the service has something newer. It also has the kinds `configuration`, `host_not_found`, `sso_required` and `host_scan_required`, a client certificate
that the server wants being `configuration`, and `server_cert` with the key that the server showed. `credentials_sent` is true if the password or a code went out, or may have. It is always true once the service had the session: the sign-in came before it.

| Exit code | |
|---|---|
| 0 | it worked, whether something is connected or not |
| 1 | the profiles could not be read (`file_error`). Single files that are damaged are left out, with a word about it on stderr |
| 2 | another command or option (`invalid_argument`) |
| 5 | there is no service (`helper_not_installed`), or it does not run, does not answer, or refuses this user (`helper_unavailable`). Also if one of its connections is of a profile that is not here: better no answer than a wrong "disconnected" |

**The window and the command cannot disagree**: both ask the service which profiles are connected and since when (`Live/TunnelStatus.cs`). The window asks every two seconds while
connected. It also shows how long connecting took and, when nothing is connected, how the last connection ended.

### Updating

`passtunnel update` does what the button "Update" in the settings does, with the same checks ([Updates](WINDOWS_INSTALLER.md#updates)). Its JSON, errors and exit codes are the Mac's
([UpdateReport](CLI-JSON.md#updatereport)). What is different here:

- **It ends before the installer does**, because it is one of the files that are replaced: with `"status" : "installing"` and the exit code 10. How it went, the next `passtunnel update --check` says in `last_update`,
  also beside `error` when GitHub does not answer.
  Its `exit_code` is [the installer's](WINDOWS_INSTALLER.md#for-administrators). While the files are being exchanged the command can be missing for a moment, so a script waits before it asks, and asks again.
- **Windows asks nothing**, unless the service cannot do it. The app of this user closes for it when nothing is being typed there, and opens again.
- **It ends all VPN connections on this PC**, also those of another user, so it asks first. `--yes` answers that question and no other. This user's own connections are compared by their names once more before anything ends: if one has begun since the download was done, it does not end, and the update stops.
  Of another user nobody learns how many there are, or that there is one more. And once an administrator has agreed to the question of Windows, the setup ends whatever there is by then. Without a terminal and without `--yes` it is `input_required`, and nothing is changed. What Windows asks, only a person can answer.
- **Without a desktop** of this user, over SSH for example, it is `update_unavailable`, and nothing is downloaded. `--check` works there.
- Betas are included if the settings of the app say so. If they are turned off while a beta is downloaded, it is not installed: `cancelled`, with the exit code 4.

## What it stores

Everything is in `%LOCALAPPDATA%\PassTunnel`, which does not go to other PCs with a roaming profile:

| File | |
|---|---|
| `profiles\<id>.json` | one profile or account, with the fields of the Mac app's `profile.json` in it. The config, with its private key, the password and the code secret are encrypted. Name, server, user name and settings are not |
| `used-codes` | which codes were sent, encrypted |
| `session.json` | for an app that starts again while connected, for each connection: its name, when the sign-in was sent, whether the user asked for the end, and how often in a row it did not hold. For Cisco AnyConnect also whom it is with (server, port, groups, user name, key), and whether the profile was changed since. Which ones there are, the service says |
| `networks.json` | the address, networks and DNS that the last connection of each profile had, for [the question about an overlap](#several-at-once). What was left out the last time, beside another VPN for example, is kept from before. Gone with the profile, and when it gets another file |
| `reconnect.json` | while lost connections are made again, and after that was given up: for each profile which try, when, why. For the command alone. The app deletes it at its start |
| `sign-ins.json` | the sign-ins to Cisco AnyConnect servers that go on or failed: when, the kind of the failure, whether the password or a code was sent, the server's key. For the command alone. What it has of a profile goes when that is deleted. If it cannot be deleted, no new profile gets the name (`<id>`) of the old one. As long as the file cannot be read, no AnyConnect profile can be added |
| `settings.json` | the settings |
| `update` | a folder with the download of an update, until it is installed or not wanted any more |
| `attempts.json` | which update did not work or was handed to the service, how often it failed or closed the app for nothing, and when it may be tried again |
| `updates.json` | when it was last asked whether there is a newer version, which, whether it can be installed from the app, and whether there was none |
| `running` | open while the app runs, always empty |

- **Encrypted** means with DPAPI, for this user on this PC. Another user cannot read it, and neither can a copy on another PC. Another
  program of the same user can: Windows has no boundary there.
- A file is written beside the old one and then takes its place, so it is always the old one or the new one.
- **What is asked at each connect is not stored.** If the user chooses that for a password or a code secret that was saved, Save writes the file without it.
- Files of 0.9.2 open as they are. The other way round, 0.9.2 names an account, and a profile that asks for something, as damaged and leaves it alone. Such a
  profile has `"version": 2` for that: 0.9.2 would send its password without the code. All other files keep version 1.
- "Reconnect automatically" is the Mac's field `auto_reconnect` in the profile. A file without it is off. 0.9.5 and older read files with it, keep it and do nothing with it, so they stay at version 1.
- **A damaged profile** is left as it is, and named in the sidebar. The others work. It counts as damage too if a profile with codes has no
  code secret, because the app would send the password alone.
- If Windows cannot decrypt a profile, for example after an administrator has set a new Windows password, it stays in the list, and the app asks for its file and secrets again. A code
  secret can also be removed in the editor.
- Secrets are never in a log or an error. In memory they are overwritten after use where .NET allows it. What is typed into a
  field is a .NET string, which cannot be. The app asks Windows to leave its memory out of crash reports.

## Adding a profile

The review page shows what the library found in the `.ovpn` file, before anything is stored: servers, certificates, and the lines left out, also those
that only the service leaves out on Windows. The files the profile names are taken into it.

A profile can name **files outside its own folder**. One from somebody else could take any file of the user that way, and send it to its server. The page
shows their full paths, and the profile can only be added once the user allows it. The app has read these files by then, but has stored and sent nothing.

A code secret alone makes codes as nearly every server has them: 6 digits, 30 seconds, SHA-1. An `otpauth://` link, also one in a QR code, brings its own settings. Under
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

## Password and code in one field

There are four formats to choose from. The Mac takes any other as well (`otp_template`, for example `{password}#{otp}`). Such a one is shown as "password#code (custom)", last in the list, for OpenVPN and Cisco AnyConnect. It is used as it is, and stays until the user chooses another. It cannot be made here.
A template that is empty or wrong counts as "Append", as in the library.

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

## Accounts

An account is a name with a user name, a password, a one-time code, or any of them, and no VPN (type `code` in the library). "New account…" is on the page
"Add a VPN". It is in the same list, with a person in the place of the status, and shows its code. It never connects and has no switch in the notification
area. Each part has a button to copy it, the user name too, and all go [the same way as a code](#clipboard).

## Cisco AnyConnect

A profile has the fields of the Mac's ([ARCHITECTURE.md](ARCHITECTURE.md), "Cisco AnyConnect backend"), and the library checks them with the Mac's rules (`profile-json/check`,
`anyconnect-servers/*`). It is made in a form, or from a shared file. An app before this version names it as damaged and leaves it alone.

**Connecting has two parts.** The app starts `passtunnel-connect.exe signin` ([the contract](WINDOWS_CONNECT_PROGRAM.md)) with none of the user's environment variables, and gives it server, user name and password. What comes of it is a session with a cookie, which the
app gives the service. The service starts the tunnel, and never has the password.

- **The order of a connect**: the user answers what there is to answer, the app looks whether it can work, the connections that end for it end, the program starts, and the app looks again right before anything is written to the program: before the password, and before each code. Nothing waits between
  that look and the writing. It takes 8 s at most, because the program waits 10 s for its lines.
- **What a look is about**: whether the service is there, and whether something is in the way: another AnyConnect connection, an overlap, four connections already, or no adapter for AnyConnect (`anyConnectProblem`). So no code is spent on a connect that cannot work, and nothing ends for one.
  A connection of this profile that is there already is taken as it is. Connections that are still being made count as well, and the other way round: while a sign-in goes on, of which the service knows nothing, the app does not give the last of the four places to a connection of OpenVPN, also when the service does not answer. A connection that only looks itself, and may give up, is not counted by one that signs in. If the adapter is missing because of another program's older driver (`other_driver`), the page names the driver and has two steps: update that program, and if that is not enough, its adapter's driver in the Device Manager. After each one PassTunnel has to be installed again. A service that does not say it is asked all the same, and then it comes out after the sign-in.
  What another program does after the last look stays open: its connection can take the place while the server looks at the sign-in. Then the service says so, and the sign-in was for nothing.
- **What ends for it** is what the user has agreed to: that very connection, by its name. If the profile has another one by then, it stays, nothing is sent, and the app asks again. The tries to make another connection again are only given up when the look has passed. If that is one of AnyConnect too, a try that has sent nothing is put off meanwhile. One that has sent something goes on, and is ended when the look has passed.
- **A code** is made or asked for when the server asks for it, unless the profile sends it with the password. A code is written down as used right before it is written to the program, each one by itself. It is only taken back if the program says that no code was sent, or if the program had ended before this one could be written.
  If the program ends without a word, it was sent. If the code has got old while it was written down, it is taken back too, and the next one is used. Another question in the same sign-in gets another code, never the same one.
  The program waits 5 minutes for a code. If this one was used, and the next one comes later than that (a period can have 10 minutes), the app waits for it before it starts the program.
- **An unclear question** is one of which the program says that it cannot tell a question for a code from a refusal (`clear` is false): many servers answer a wrong password, or a wrong code, with nothing but the same question. The app sends nothing by itself then. It shows the words of the server, and the user decides whether a code
  goes. So it is for each question after two codes that the app has sent by itself, if the program does not say how clear it is. A sign-in can have ten questions, and each one is a decision of its own. When a lost connection is made again nobody is asked, and the sign-in ends. Without a code to give, the page says that
  the password may have been wrong, or that the server wants a code, and not which of them.
- **The program is started first.** The answer with the password, and the code in it, is made up when the program has said `started` and just before it is written. If the user has given up by then, nothing is written and no code is used. If the code has been used, or is about to end where the app waits for a fresh one, the app
  starts the program again with the next code: three times at most, and by itself that is one of [its tries](#a-lost-connection). A question or a session from a program that has not said `started`, or was told nothing yet, does not count.
- **The user is asked for a code** in a dialog, which opens the window. A form that is open stays: the question comes after it. Closing the question ends the sign-in. If nobody answers for 5 minutes, the program ends it, and the page says that there was no code in time, not that the server did not answer.
- **A sign-in belongs to what the profile was when it began**: server, port, user group, group, user name and key. The profile can be changed meanwhile, and the form says that this counts from the next connect. The questions for password and code name the server and the user that they are for, and what was typed goes nowhere else. The page names the server of the
  connection until it is over, also after a restart of the app. What of "What the server receives" was changed since is marked as that of the next connect, and the networks of a server or group that the profile no longer has are not remembered for it. A key to trust, or a group, from that sign-in is only saved if
  all of these are still the same in the profile, and not offered any more if they are not.
- If the service was busy, or could not reach the server, and says that it did not send the cookie, the app gives it the same session again: up to 5 times, 2 seconds apart. Once the cookie was sent, only a new sign-in helps.
- **What was sent** is the password or a code: the page, "Copy details" and the command go by what the program says of both, and not by how the sign-in ended. The program connects more than once, so a certificate that is not trusted, or no answer, can also come in the middle.
- **A certificate that Windows cannot confirm** ends the sign-in before anything of the user is sent to a server with this key. That does not make it a false server, and the app does not say so: many leave out a certificate in between, which nobody fetches here. The page shows the key of the server, and "Trust this server…" asks once more and saves the key in the profile. From then on only this key counts. If the server
  shows another one, the page says so, and offers the new key in the same way. Nothing is ever trusted without the user. A revoked certificate cannot be trusted.
- **Groups**: if the server wants one and the profile has none, or one that is not there any more, the user chooses from the list of the server. It is saved in the profile.
- **What the server says**, its banner too, stands on the page as its words. It is left out if the password or a code is in it. What it says at the end of a connection is only shown if the app can compare it with a saved password, and only on the page: it can repeat a code that the app no longer knows. So it is not in the activity, a notification or "Copy details".
- **One at a time.** A second AnyConnect connection is offered as "Switch to", before anything is sent. OpenVPN connections can be beside it, with [the usual question](#several-at-once).
- **A lost connection** is made again as described [below](#a-lost-connection), with a new sign-in and a new code: when the server was lost, no longer knows the session or has changed its settings, or the program of the service ended. Not when the server has ended it, also because its time
  was up, when its key changed, or when it refused anything. After a try that has sent the password or a code there is no other one. That also holds if the network goes, or the PC goes to sleep, before a code that the server has asked for: that code is not sent. While the service itself still tries to reach the server, the page says that the connection is interrupted, and there is no notification that it is connected if the app finds it like that.
- **Names of servers** are looked at more strictly than on the Mac when a profile is saved, as the program and Windows do: the last part cannot be a number, and each part has 1 to 63 letters, digits, `-` or `_`, with no `-` at either end. One that an older version has saved is refused at the connect, with the way to the profile.
- **Shared files** (`.passtunnel`) are the Mac's, in both directions. User name, password, code secret and client certificate are never in them. Those of OpenVPN and other types are refused, with a word about what to do.

Not in this version: single sign-on, a client certificate and a host scan. The app says so if the server asks for one of them; for the client certificate it says "probably", because a server that refuses for another reason can look the same. The settings of a Mac for its own DNS and routes and for a client certificate stay in the profile,
do nothing here, and the form says that.

## A code is used once

A server takes each one-time code once, and some lock an account after a few that are wrong. So:

- **Before** a code goes to the service, the app writes down that it was used. If it cannot, it does not connect.
- Whether a code was really sent is what the service says (`signInSent`). Only if it says no, the code can be used again. No answer counts as sent.
- If the code of this moment was used, the app waits for the next one, also after a restart. "Wait for a fresh code" makes it wait as well when the
  code is about to end.
- This belongs to the code secret and not to the profile, because two profiles for one account have the same codes.
- It also belongs to the period. A secret has other codes with another one, so after a wrong period was put right nobody waits for a code that was never sent.
- Codes of the last three days are kept, and at least 32, in case the clock is set back. If `used-codes` cannot be read, every
  code up to that moment counts as used, and that is stored too. The clock may have been ahead before, so for three days no code is sent without the user.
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
a profile that asks for its password or code: what was typed is not kept. The rules are in `Live/Reconnector.cs`.

**No account may get locked by it.** That comes before everything else:

- Only a connection that was up is followed, and only if it got lost: the server or OpenVPN is gone, the address changed, something took away the routes, DNS or the filter, or the service ended or started
  again. Not if somebody ended it, the user signed out, or the server asked for a new sign-in.
- Right before it sends anything, also after a wait for a code, a try asks the service once more. If another program has signed in with this profile since the connection was lost, the app stops, whatever became of it.
  While it waits it stops as soon as any reply of the service has such an end.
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

**Each try begins with what the service has.** If this profile is connected, another program did that: the app shows the connection, and does not make it again when it drops. Those of other profiles stay as they are; only if one of them [rules this one out](#several-at-once) the app stops. Unlike a click on Connect, a try never ends a connection. If a try gets no reply,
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

- FortiGate and Palo Alto GlobalProtect. It has OpenVPN, Cisco AnyConnect and codes only.
- For Cisco AnyConnect: single sign-on, a client certificate, a host scan, two connections at once, and a Mac's settings for own DNS and routes.
- Connect by itself at the start. A lost connection it can [make again](#a-lost-connection).
- Make a connection again when the server asks for a new sign-in. The service's answer does not tell a server that only wants a new code from one that has refused the old session.
- Start a new profile from a QR code, as the Mac app does. It is read where a VPN or an account asks for its code secret.
- Keep the list of what happened to a profile. It is empty after a restart of the app.
- Share files (`.passtunnel`) of anything but Cisco AnyConnect, profile groups, a check whether the clock is right, a question before a secret is used (Windows Hello), asking for the user name.
- What the service cannot do, IPv6 in the tunnel among it ([Limits](WINDOWS_PRIVILEGED_SERVICE.md#limits-and-open-points)).

## Checks

| Where | What |
|---|---|
| `Tests/windows/app` with the library | the logic, with a made-up clock, service, program for the sign-in and clipboard. Runs on a Mac too |
| the same with `windows` | the real DPAPI, clipboard, screen, pipe and single instance |
| the same with `whole` | the app without its window and the real service: a standard user imports a profile, connects with a code, uses a page and a name behind the server, starts the app again, connects with the next code and quits. Then it loses the connection and makes it again: `openvpn.exe` is killed, a route is taken away, the server goes silent, the process is held for 40 seconds, which is the closest a runner comes to sleep, and at the end the PC gets another gateway while the app waits. Each sign-in has a code of its own, and after Cancel none follows. With two connections at once: one ends, or loses its server and comes back by itself, while the other goes on; `status --json` has both, a new app finds both, and quitting ends both. Two in one network, and two with all traffic: the service refuses the second, and the next time the app knows it before it asks for anything. A user outside the group, and one whose service is stopped, get the right page |
| `whole` with `anyconnect` | the same against ocserv, with the real `passtunnel-connect.exe`: a server that nobody trusts yet, its key after a yes, a code made when the server asks, one that is typed, a list of groups, beside OpenVPN, the question instead of a second one, the program of the tunnel is killed and the app signs in again with the next code, another key than the trusted one, a wrong password and a wrong code. Afterwards no cookie, password or secret is in a file or in the activity |
| `Tests/windows/app-pictures` | every view in light and dark, with example data, and what can be dropped on them |
| `Tests/windows/app-start` | the real window, for a new user and with a stored profile, in light and dark |

```sh
PASSTUNNEL_C_INTERFACE=1 swift build -c release --product PassTunnelAppCore
dotnet run --project Tests/windows/app -- LIBRARY
dotnet run --project Tests/windows/app-pictures -- FOLDER
```

The rest runs on GitHub: `whole` in the workflows "Windows OpenVPN tunnel" and "Windows AnyConnect tunnel", because it needs a server, and everything else in "Windows".
**Not tried:** a real sleep, a real change from Wi-Fi to cable, and Windows ending the app for a sign-out or an update while it reconnects. With AnyConnect also: a server of Cisco itself, and a profile that a Mac has shared and Windows connects with.
