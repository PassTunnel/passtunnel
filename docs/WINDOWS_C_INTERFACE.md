# C interface for the Windows app and service

The Windows app and its privileged service are to be written in C#. The rules they share with the other
apps (profiles, codes, the OpenVPN import and above all the OpenVPN sanitizer) stay in Swift, in `PassTunnelKit` and
`PassTunnelVPNConfig`. C# reaches them through two DLLs with a C interface (issue #386).

| DLL | For | Links | Functions |
|---|---|---|---|
| `PassTunnelServiceCore` | the service (SYSTEM) | `PassTunnelVPNConfig` | `passtunnel_sanitize` |
| `PassTunnelAppCore` | the app (the user) | `PassTunnelKit`, `PassTunnelVPNConfig`, swift-crypto | `passtunnel_call` |

Both also have `passtunnel_interface_version` and `passtunnel_free`. As on the Mac, the privileged side gets nothing but
the sanitizer: no profile or JSON parser, no files, no crypto.

From C#, use the class in [`Tests/windows/core-interface/PassTunnelCore.cs`](../Tests/windows/core-interface/PassTunnelCore.cs).
It loads a DLL, checks its version, and copies, wipes and frees the results.

## Functions

```c
int32_t passtunnel_interface_version(void);
void    passtunnel_free(uint8_t *buffer, intptr_t length);

int32_t passtunnel_sanitize(const uint8_t *config, intptr_t length, uint8_t **result, intptr_t *result_length);

int32_t passtunnel_call(const uint8_t *operation, intptr_t operation_length,
                        const uint8_t *request, intptr_t request_length,
                        uint8_t **result, intptr_t *result_length);
```

One function with JSON in and out, instead of one per operation, because the JSON of nearly every operation is already
defined and tested by `fixtures/`, and a new field or operation then changes no signature. The service passes the
config as plain text, so that nothing under SYSTEM parses JSON from outside.

- **Text** is UTF-8 with its length in bytes, without a final NUL. A NUL inside is an ordinary character.
- **Result.** With status 0, `*result` is UTF-8 JSON that belongs to the caller, who gives it back to `passtunnel_free` of
  the same DLL with the same length. With any other status it is null and 0.
- **Threads.** Any thread may call at any time. Calls share nothing and do not wait for each other. The checks
  below run with 512 KB of stack.
- **Version.** Refuse a DLL whose number is not the one the caller was written for. It is raised with every change that a
  caller has to follow. It does not tell two builds with the same interface apart.
- The DLLs cannot be unloaded.

| Status | |
|---|---|
| 0 | done; a refusal that is part of the job is in the JSON |
| 1 | null pointer or negative length |
| 2 | too large: a config over 1 MiB (in either DLL), a request over 8 MiB, a name over 16 KiB for `slugs/make`, or a `codes/compose` result that could be over 8 MiB |
| 3 | not valid UTF-8 |
| 4 | not JSON, nested deeper than 64 levels, or a field is missing or has the wrong type |
| 5 | unknown operation |
| 6 | a defect in the library |

A null pointer for the result or its length is status 1, and `passtunnel_free` does nothing with a null buffer. What the
library cannot notice is the caller's error and can end the process: an input length larger than the buffer, a wrong pointer
that is not null, and a pointer or length given to `passtunnel_free` that did not come from the same call. The C# class
leaves no room for these.

### `passtunnel_sanitize`

`OVPNSanitizer.sanitize`. Run it in the service on the config OpenVPN is about to get, whatever the app checked before.

| Key | |
|---|---|
| `output` | the config to run |
| `violations` | instead of `output`: every refused line, with `line` (0: the file as a whole), `directive` and `reason` |
| `verb` | the config's log level; missing when it sets none |
| `tls_version_min` | the arguments of the `--tls-version-min` the service must pass after the config, as the macOS helper does |
| `windows` | with `output`: what the sanitizer lets through because it means nothing on the Mac and Linux. `without_effect` has the lines of `output` that must not reach OpenVPN, `refused` is like `violations`. The service follows these itself: `pull_filters` (`action` and `text`, in the profile's order), `pulls_options` (`client` or `pull`), `ignores_pushed_routes` (`route-nopull`) and `dns_options` (the words of each `dns` and `dhcp-option`) |

It takes time in proportion to the config. The slowest 1 MiB that the checks found (`up` on every line) took 2.1 seconds on a
`windows-2025` runner and gave 18 MB of violations. So the service needs its own, lower limit on the size
of a request and on how many a user may have running.

### `passtunnel_call`

An operation is named after a file and group of `fixtures/`: `totp/code` is the group `code` of `totp.json`.
[fixtures/README.md](../fixtures/README.md) has the inputs, the outputs and the kinds of `error`. An optional input
may be missing or `null`.

`totp/code` `totp/remaining` `totp/decode_secret` `totp/base32_encode` `otpauth/parse` `codes/presets`
`codes/validate_template` `codes/compose` `ovpn-sanitizer/tokens` `ovpn-analyzer/analyze` `ovpn-inliner/inline`
`ovpn-inliner/prepare` `ovpn-inliner/strip_credentials` `ovpn-import/review` `route-entries/parse_list`
`tunnel-overlaps/find` `share-files/decode` `share-files/encode` `slugs/make` `slugs/suffixed` `slugs/is_valid` `profile-merge/merge`
`profile-json/save` `profile-json/check` `profile-fields/set` `anyconnect-servers/parse` `anyconnect-servers/problem`
`anyconnect-servers/text`

What differs from the fixtures:

- `ovpn-inliner/inline`, `ovpn-inliner/prepare` and `ovpn-import/review` take `base_dir`, the full path of the config's
  folder, instead of `files` and `binary_files`, and read the files themselves, so that the rules for which files a
  config may name stay in one place. Without `base_dir`, `prepare` and `review` embed no files.
- The reply of `ovpn-import/review` also has `windows`, with three lists of `line`, `directive` and `text`: `left_out`, the lines that stay in the
  config but that the service makes comments of, `refused`, those it refuses a config for, with a `reason`, and `outside`, the files that were read from
  outside `base_dir`, with their full path as `text`. On Windows that is the path as Windows has it: long names in place of short ones
  (`RUNNER~1`), and backslashes. Folder and file are compared like that too, so another way to write the folder does not make its files foreign. The first two come from the list that the service itself uses (`OVPNWindowsOptions`).
- On Windows, a config may name a file by a path from `base_dir`, from the root of its drive or share (`/keys/ca.crt`), or
  with a drive letter (`C:\keys\ca.crt`). Everything else is `ovpn_referenced_file`, before any file is opened: network and
  device paths however they are written, names with characters that Windows does not allow or with a space or dot at the end,
  which it would drop, and paths of more than 32,000 UTF-16 units. Otherwise a config could name a server, and opening that
  would offer it the user's Windows sign-in. A short name (`PROGRA~1`) is accepted: it names a file of the same folder. A
  device name (`COM1`) is a file name like any other.
- Symbolic links, junctions and mounted volumes are refused in the same way, for every directive, unless they are already part of
  `base_dir`. Files that OneDrive has yet to download are none of these. Type, size and content are read from the file that was
  checked. But every folder on the way is opened by its path: someone who can replace one with a link during the import can
  still lead it elsewhere.
- `base_dir` itself may be on a network share, because the user chose it. A config there can name files on that share, but
  on no other. A drive letter that the user has connected to a server works too.
- `share-files/decode` takes and `share-files/encode` gives `file` as a string, the exact text of the `.passtunnel` file.
- There are three more kinds of `error`: `file_too_large` (one file over 1 MiB, or 8 MiB for all files of a config),
  `file_error` and `invalid_file`; `detail` is the name. A config that refers to files more than 256 times is
  `ovpn_not_allowed`, with the first line over the limit.

Not here: Palo Alto GlobalProtect addresses (`globalprotect-servers.json`) and everything FortiGate and GlobalProtect need to
connect, because Windows has only OpenVPN, Cisco AnyConnect and codes. Nor what the Mac's `ProfileStore` does: which fields an
import takes from a share file, checking the config in it (`ovpn-inliner/prepare` without `base_dir`), and storing files.

## Secrets

The DLLs log nothing and keep nothing between calls. A result is wiped before it is freed. The caller wipes its request
and its copy of the result.

Not wiped: the copies that Swift strings, the JSON coder and the code itself make while a call runs. Swift gives no
way to wipe them. They are freed when the call returns, and what was in them can stay in the process's memory until it is
reused. That covers passwords, TOTP secrets and private keys in the app, and private keys in the service.

## Checks

`Tests/windows/core-interface` is a C# program that calls each DLL with

- every golden case that belongs to it. It fails when a file, a group or a case is not run;
- hostile input: null pointers for the input and the result, negative and too large lengths, invalid UTF-8, NUL,
  JSON that is malformed, huge or nested up to a million levels, paths around the limits of Windows, every field missing, of
  another type or with an extreme number, and over 100,000 changed copies of real inputs. The input ends at a page that cannot be read, so reading past it would end the process;
- on Windows, paths to a server in every spelling we know. All must be refused. A named pipe takes the place of the server and
  would notice a connection. The run first opens the paths without the library and lists those that reach the pipe: for
  these it proves that the library opens nothing, for the others (such as `\\server@SSL\share`) only that the rule for the text
  refuses them;
- calls from 8 threads at once, and enough calls to see memory grow.

`Tests/windows/run-core-interface-proof.ps1` runs it on Windows with the DLLs as they are shipped and Swift off the PATH,
and measures them (the job "C interface from C#" in the workflow "Windows"). Started by hand, the job also builds
them for ARM64. On a Mac:

```sh
PASSTUNNEL_C_INTERFACE=1 swift build -c release --product PassTunnelAppCore
dotnet run --project Tests/windows/core-interface --artifacts-path /tmp/core-interface -- \
  check fixtures "$(swift build -c release --show-bin-path)/libPassTunnelAppCore.dylib" /tmp/core-interface.log
```

The two DLLs are only in `Package.swift` on Windows or with `PASSTUNNEL_C_INTERFACE=1`.

## What has to be shipped

One file for the service and one for the app. The Swift runtime is linked into both:

```powershell
./scripts/invoke-swift-windows.ps1 build --configuration release --product PassTunnelServiceCore --static-swift-stdlib
```

So there is no Swift DLL that could be missing, of another version, or replaced next to a service that runs as SYSTEM.
Measured on `windows-2025` (x64, Swift 6.4.1, release build):

| | One file | As a zip |
|---|---|---|
| Service | 14.3 MB | 4.6 MB |
| App | 78.1 MB | 27.8 MB |

With the Swift DLLs beside them, the service would be 12 files with 15.0 MB and the app 16 with 73.2 MB (measured once). That is no longer built or
checked. The slowest call took 2.1 seconds in the service and 3.5 seconds in the app.

- **Visual C++ runtime.** Both DLLs still import `VCRUNTIME140.dll` and `MSVCP140.dll`. These are Microsoft's and not part of
  Swift; the runner has them. The installer puts them beside the DLLs ([WINDOWS_INSTALLER.md](WINDOWS_INSTALLER.md)). Everything else they import comes with
  Windows. App and service look for them only beside the DLL and in System32, not in `PATH`.
- **The service has less in it.** On Windows, `PassTunnelVPNConfig` and the service's interface use only
  `FoundationEssentials`. The job fails if the rest of Foundation or ICU gets into the service's DLL.
- **ARM64.** With `--arch aarch64` the x64 runner builds both DLLs for ARM64, with the Swift runtime linked in: 13.3 MB for the
  service and 76.6 MB for the app. The service has no more of Foundation in it than on x64. Nothing has run on an ARM64
  machine yet. `--triple aarch64-unknown-windows-msvc` does not work: Swift 6.4.1 ignored it and built x64 DLLs.
