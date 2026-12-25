# Third-party notices (Windows)

PassTunnel's own source code is released under the MIT License (`LICENSE.txt`). This file and the full license texts are in the folder
`licenses` of an installed PassTunnel. `scripts/build-windows-installer.ps1` adds the versions of the build at the end.

## Separate programs

PassTunnel's service starts OpenVPN as a program of its own. It is not linked into PassTunnel's code and is distributed beside it (mere
aggregation). All files are the unchanged ones of OpenVPN's official releases for Windows, with OpenVPN's or Microsoft's signature.

| Component | Files | License | License text |
|---|---|---|---|
| [OpenVPN](https://openvpn.net) | `openvpn\openvpn.exe`, `openvpn\tapctl.exe` | GPL-2.0, with OpenSSL linking exception | `OpenVPN-COPYING.txt`, `OpenVPN-COPYRIGHT.GPL.txt` |
| [LZO](https://www.oberhumer.com/opensource/lzo/) | in `openvpn.exe` | GPL-2.0 | `OpenVPN-COPYRIGHT.GPL.txt` |
| [LZ4](https://lz4.org) | in `openvpn.exe` | BSD-2-Clause | `lz4-LICENSE.txt` |
| [OpenSSL](https://www.openssl.org) | `openvpn\libcrypto-3-x64.dll`, `openvpn\libssl-3-x64.dll` | Apache-2.0 | `OpenSSL-LICENSE.txt` |
| [pkcs11-helper](https://github.com/OpenSC/pkcs11-helper) | `openvpn\libpkcs11-helper-1.dll` | BSD-3-Clause or GPL-2.0 (dual) | `pkcs11-helper-COPYING.BSD.txt` |
| [ovpn-dco-win](https://github.com/OpenVPN/ovpn-dco-win) | `driver\win10`, `driver\win11` | MIT | `ovpn-dco-win-COPYRIGHT.MIT.txt` |
| [tap-windows6](https://github.com/OpenVPN/tap-windows6) | `driver\tap` | GPL-2.0 | `tap-windows6-COPYING.txt`, `tap-windows6-COPYRIGHT.GPL.txt` |

## The program for Cisco AnyConnect

`connect\passtunnel-connect.exe` is PassTunnel's own (MIT). It uses these libraries. Those under the LGPL are DLLs beside it, built by `scripts/build-windows-connect.sh`
from the source as it is published; the script switches off HPKE in openconnect's `configure`. You may replace each by a version of your own with the same name
and interface.

| Component | Files | License | License text |
|---|---|---|---|
| [libopenconnect](https://www.infradead.org/openconnect/) | `connect\libopenconnect-5.dll` | LGPL-2.1 | `libopenconnect-LGPL-2.1.txt` |
| [GnuTLS](https://www.gnutls.org), with libunistring in it | `connect\libgnutls-30.dll` | LGPL-2.1-or-later; libunistring LGPL-3.0-or-later or GPL-2.0-or-later | `GnuTLS-LGPL-2.1.txt`, `Nettle-and-GMP-LGPL-3.0.txt` |
| [Nettle](https://www.lysator.liu.se/~nisse/nettle/) | `connect\libnettle-9.dll`, `connect\libhogweed-7.dll` | LGPL-3.0-or-later or GPL-2.0-or-later | `Nettle-and-GMP-LGPL-3.0.txt`, `GPL-3.0-that-LGPL-3.0-refers-to.txt` |
| [GMP](https://gmplib.org) | `connect\libgmp-10.dll` | LGPL-3.0-or-later or GPL-2.0-or-later | the same |
| [GNU Libtasn1](https://www.gnu.org/software/libtasn1/) | `connect\libtasn1-6.dll` | LGPL-2.1-or-later | `libtasn1-LGPL-2.1.txt` |
| [libxml2](https://gitlab.gnome.org/GNOME/libxml2) | in `libopenconnect-5.dll` | MIT | `libxml2-MIT.txt` |
| [zlib](https://zlib.net) | in `libopenconnect-5.dll` | Zlib | `zlib.txt` |
| [MinGW-w64](https://www.mingw-w64.org) runtime | in all of them | ZPL-2.1 and other permissive terms | `mingw-w64-runtime.txt` |
| [GCC](https://gcc.gnu.org) runtime | in all of them | GPL-3.0 with the GCC Runtime Library Exception | `GCC-runtime.txt` |

**Source code.** `PassTunnel-X.Y.Z-Windows-third-party-source.zip` is published in the same place as the installer. It has the source of OpenVPN, LZO, LZ4,
pkcs11-helper, ovpn-dco-win, tap-windows6, NSIS and the libraries of the program for Cisco AnyConnect at the versions used, and the scripts OpenVPN's package, the libraries
in it and the program for Cisco AnyConnect are built with.

## Parts of PassTunnel's programs

| Component | License | License text |
|---|---|---|
| [.NET](https://github.com/dotnet/runtime) | MIT, with the third-party terms in its notices | `dotnet-LICENSE.txt`, `dotnet-THIRD-PARTY-NOTICES.txt` |
| [Avalonia](https://github.com/AvaloniaUI/Avalonia) | MIT, with the terms of the code it has from others in its notices | `Avalonia-LICENSE.txt`, `Avalonia-NOTICE.txt` |
| [MicroCom](https://github.com/kekekeks/MicroCom) | MIT | `MicroCom-LICENSE.txt` |
| [ANGLE](https://chromium.googlesource.com/angle/angle), as built for Avalonia | BSD-3-Clause | `ANGLE-LICENSE.txt` |
| [SkiaSharp](https://github.com/mono/SkiaSharp) with Skia | MIT, with the third-party terms in its notices | `SkiaSharp-LICENSE.txt`, `SkiaSharp-THIRD-PARTY-NOTICES.txt` |
| [HarfBuzzSharp](https://github.com/mono/SkiaSharp) with HarfBuzz | MIT, with the third-party terms in its notices | `HarfBuzzSharp-LICENSE.txt`, `HarfBuzzSharp-THIRD-PARTY-NOTICES.txt` |
| [ZXing.Net](https://github.com/micjahn/ZXing.Net), a port of [ZXing](https://github.com/zxing/zxing) | Apache-2.0 | `ZXing.Net-LICENSE.txt` |
| [Swift](https://github.com/swiftlang/swift) standard library and runtime, Dispatch, Foundation | Apache-2.0 with the Runtime Library Exception | `Swift-LICENSE.txt` |
| [ICU](https://github.com/swiftlang/swift-foundation-icu), used by Foundation | Unicode-3.0, with the third-party terms in its license file | `ICU-LICENSE.txt` |
| [swift-crypto](https://github.com/apple/swift-crypto) with BoringSSL and fiat-crypto | Apache-2.0 | `swift-crypto-LICENSE.txt`, `swift-crypto-NOTICE.txt` |
| Microsoft Visual C++ runtime: `vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll` | [Microsoft's terms](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files), which allow to distribute them with a program | none needed |
| [NSIS](https://nsis.sourceforge.io), in the installer and uninstaller: its start file and the plug-ins System, nsDialogs and nsExec, built by PassTunnel for 64 bits from NSIS's unchanged source | zlib/libpng; its LZMA module CPL-1.0, with an exception for what is made with it | `NSIS-COPYING.txt` |

## Trademarks

OpenVPN is a registered trademark of OpenVPN Inc. PassTunnel is an independent project and is not affiliated with or endorsed by it.
