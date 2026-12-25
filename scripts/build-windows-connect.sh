#!/bin/bash
# Builds passtunnel-connect.exe (docs/WINDOWS_CONNECT_PROGRAM.md) and the libraries it needs for Windows on x86-64, on any computer with Docker:
#
#   scripts/build-windows-connect.sh OUT [DOWNLOADS]
#
# makes in the empty folder OUT:
#   connect/     the program and its DLLs, all that belongs in the installation
#   licenses/    the license of each part
#   source/      the source of each part as it was downloaded, and this script, which the LGPL wants to be offered in the same place
#   SHA256SUMS   of connect/
#
# Everything has a pinned version and hash, and the compiler is Ubuntu's of one day, so that a second build gives the same files.
# The LGPL libraries are DLLs of their own: anyone can put in a changed one.
set -euo pipefail

if [ "${1:-}" != --inside ]; then
    repo=$(cd "$(dirname "$0")/.." && pwd)
    mkdir -p "$1" && out=$(cd "$1" && pwd)
    downloads=${2:-$out/source}
    mkdir -p "$downloads" && downloads=$(cd "$downloads" && pwd)
    [ -z "$(find "$out" -mindepth 1 -maxdepth 1 ! -name source)" ] || { echo "not empty: $out" >&2; exit 1; }
    exec docker run --rm -v "$repo:/repo:ro" -v "$out:/out" -v "$downloads:/downloads" -e DEBIAN_FRONTEND=noninteractive \
        ubuntu@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09 bash -ec '
            apt-get update -qq -o Acquire::Retries=5
            apt-get install -y -qq -o Acquire::Retries=5 --no-install-recommends ca-certificates >/dev/null
            apt-get update -qq -o Acquire::Retries=5 --snapshot 20261220T000000Z
            apt-get install -y -qq -o Acquire::Retries=5 --no-install-recommends --snapshot 20261220T000000Z \
                gcc-mingw-w64-x86-64-win32 gcc libc6-dev make m4 pkg-config curl xz-utils file python3 >/dev/null
            dpkg-query -W gcc-mingw-w64-x86-64-win32 binutils-mingw-w64-x86-64 mingw-w64-x86-64-dev
            exec /repo/scripts/build-windows-connect.sh --inside'
fi

downloads=/downloads out=/out work=/build prefix=/build/prefix target=x86_64-w64-mingw32
export SOURCE_DATE_EPOCH=1700000000 LC_ALL=C TZ=UTC
export CFLAGS="-O2 -g0 -ffile-prefix-map=$work=. -fstack-protector-strong -D_FORTIFY_SOURCE=2 -DLIBXML_STATIC"
export CPPFLAGS="-I$prefix/include" LDFLAGS="-L$prefix/lib -static-libgcc -Wl,--no-insert-timestamp -Wl,--dynamicbase -Wl,--nxcompat -Wl,--high-entropy-va"
# The check of the stack is in every DLL. gmp would offer its own to the others.
LDFLAGS="$LDFLAGS -Wl,--exclude-libs,libssp.a"
export PKG_CONFIG_LIBDIR=$prefix/lib/pkgconfig
mkdir -p "$work/src" "$out/connect" "$out/licenses" "$out/source"

fetch() { # url sha256
    local file; file=$downloads/$(basename "$1")
    [ -f "$file" ] || curl -fsSL --proto '=https' --retry 5 --retry-all-errors --max-time 300 -o "$file" "$1"
    echo "$2  $file" | sha256sum -c - >/dev/null || { rm -f "$file"; echo "wrong hash: $1" >&2; exit 1; }
    tar -xf "$file" -C "$work/src"
    [ "$file" -ef "$out/source/$(basename "$1")" ] || cp "$file" "$out/source/"
}
# The versions of the Mac where it has them (release.env), with the hashes of Homebrew's formulas.
fetch https://ftp.gnu.org/gnu/gmp/gmp-6.3.0.tar.xz a3c2b80201b89e68616f4ad30bc66aee4927c3ce50e33929ca819d5c43538898
fetch https://ftp.gnu.org/gnu/nettle/nettle-4.0.tar.gz 3addbc00da01846b232fb3bc453538ea5468da43033f21bb345cb1e9073f5094
fetch https://github.com/madler/zlib/releases/download/v1.4/zlib-1.4.tar.gz 02dd159783677a749c04adbdd02b55b8a2bcc7e054f51b76b549199a916ad584
fetch https://ftp.gnu.org/gnu/libtasn1/libtasn1-4.21.0.tar.gz 1d8a444a223cc5464240777346e125de51d8e6abf0b8bac742ac84609167dc87
fetch https://www.gnupg.org/ftp/gcrypt/gnutls/v3.8/gnutls-3.8.14.tar.xz 7e2d258071f5db9620aa7ff34259331d004f7beafa3eb18560cfaf60acfbf02a
fetch https://download.gnome.org/sources/libxml2/2.15/libxml2-2.15.4.tar.xz 98087fd181d9070724f3fbc65c7377db03038eb92bd882374daff44940138821
fetch https://www.infradead.org/openconnect/download/openconnect-9.21.tar.gz 5b32369467db6e5f317aa1ed12cfcbb81ed00bdbc765450b6bfcbdc300944a58

# Then the linker takes the static one, and no libssp-0.dll is needed.
rm -f /usr/lib/gcc/$target/*/libssp.dll.a

step() { # name, and a command
    local name=$1 start=$SECONDS; shift
    "$@" >"$work/$name.log" 2>&1 || { tail -60 "$work/$name.log"; echo "$name failed" >&2; exit 1; }
    echo "$name: $((SECONDS - start)) s"
}
library() { # name, folder, and options of configure
    local name=$1; cd "$work/src/$2"; shift 2
    step "$name-configure" ./configure --host=$target --prefix=$prefix --libdir=$prefix/lib "$@"
    step "$name-make" make -j"$(nproc)"
    step "$name-install" make install
}
shared='--enable-shared --disable-static'
# --enable-fat: chooses by the computer's processor, not by the one that builds.
CC_FOR_BUILD=gcc library gmp gmp-6.3.0 $shared --enable-fat
library nettle nettle-4.0 $shared --enable-fat --disable-documentation --disable-openssl
library libtasn1 libtasn1-4.21.0 $shared --disable-doc
# No file with settings: its folder would be C:\etc, where every user can put one.
library gnutls gnutls-3.8.14 $shared --with-included-unistring --with-system-priority-file= --without-p11-kit --without-idn --without-zlib --without-brotli \
    --without-zstd --without-tpm --without-tpm2 --disable-doc --disable-tools --disable-tests --disable-cxx --disable-nls --disable-libdane
# These two are not LGPL, and go into libopenconnect. Of libxml2 only what reads and writes a document.
library libxml2 libxml2-2.15.4 --disable-shared --enable-static --with-minimum --with-output --with-html
cd "$work/src/zlib-1.4"
step zlib make -f win32/Makefile.gcc PREFIX=$target- LOC="$CFLAGS" BINARY_PATH=$prefix/bin INCLUDE_PATH=$prefix/include LIBRARY_PATH=$prefix/lib libz.a install

cd "$work/src/openconnect-9.21"
# HPKE is for a sign-in in a browser, and with it the cookie would have a private key in it.
sed -i 's/hpke=yes/hpke=/' configure
# libtool would not put static libraries into a DLL by itself.
export lt_cv_deplibs_check_method=pass_all
# The script is never run, but configure wants a name.
step openconnect-configure ./configure --host=$target --prefix=$prefix $shared --disable-nls --disable-docs --with-gnutls --without-openssl \
    --without-libpskc --without-stoken --without-libpcsclite --without-libproxy --without-lz4 --without-gssapi --without-java --with-vpnc-script=none.js
step openconnect-make make -j"$(nproc)" libopenconnect.la

source=/repo/windows/PassTunnel.Connect
$target-windres "$source/connect.rc" "$work/connect-rc.o"
$target-gcc -std=gnu11 $CFLAGS -D__USE_MINGW_ANSI_STDIO=1 -ffile-prefix-map=$source=. -Wall -Wextra -Werror -I"$source" -I. -o "$out/connect/passtunnel-connect.exe" \
    "$source"/{connect,input,settings,text,system-windows}.c "$work/connect-rc.o" $LDFLAGS .libs/libopenconnect.dll.a -lcrypt32 -lws2_32
cp .libs/libopenconnect-5.dll $prefix/bin/lib{gmp,nettle,hogweed,tasn1,gnutls}-*.dll "$out/connect/"
$target-strip "$out"/connect/*

copy() { cp "$work/src/$1/$2" "$out/licenses/$3.txt"; } # folder, file, name
copy openconnect-9.21 COPYING.LGPL libopenconnect-LGPL-2.1
copy gnutls-3.8.14 COPYING.LESSERv2 GnuTLS-LGPL-2.1
copy nettle-4.0 COPYING.LESSERv3 Nettle-and-GMP-LGPL-3.0
copy nettle-4.0 COPYINGv3 GPL-3.0-that-LGPL-3.0-refers-to
copy libtasn1-4.21.0 COPYING.LESSERv2 libtasn1-LGPL-2.1
copy libxml2-2.15.4 Copyright libxml2-MIT
copy zlib-1.4 LICENSE zlib
cp "$0" "$out/source/"
cp /usr/share/doc/mingw-w64-x86-64-dev/copyright "$out/licenses/mingw-w64-runtime.txt"
cp /usr/share/doc/gcc-mingw-w64-x86-64-win32/copyright "$out/licenses/GCC-runtime.txt"

cd "$out/connect"
needs() { $target-objdump -p "$1" | sed -n 's/^.*DLL Name: //p' | sort -fu; }
for file in *; do
    echo "$file $(stat -c %s "$file") bytes, needs $(needs "$file" | tr '\n' ' ')"
    # Ours, or Windows'. Anything else is missing on the user's computer.
    for name in $(needs "$file"); do
        [ -e "$name" ] || grep -qixF "$name" <<<$'ADVAPI32.dll\nbcrypt.dll\nCRYPT32.dll\nIPHLPAPI.DLL\nKERNEL32.dll\nmsvcrt.dll\nncrypt.dll\nole32.dll\nSecur32.dll\nSHELL32.dll\nUSER32.dll\nWS2_32.dll' \
            || { echo "$file needs $name" >&2; exit 1; }
    done
done
sha256sum * | tee ../SHA256SUMS
