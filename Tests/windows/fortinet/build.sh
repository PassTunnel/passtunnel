#!/bin/bash
# Builds openconnect for Windows (x86-64) from pinned source: one DLL with everything it needs, openconnect.exe and the trial's host.exe.
#
#   build.sh DOWNLOADS OUT
#
# Runs in the container that build-in-container.sh starts, on x86-64 or ARM Linux. The versions are those of the Mac (scripts/release.env), the
# hashes those of Homebrew's formulas for them.
set -euo pipefail
downloads=$1 out=$2
here=$(cd "$(dirname "$0")" && pwd)
target=x86_64-w64-mingw32
work=/build prefix=/build/prefix
export SOURCE_DATE_EPOCH=1700000000 LC_ALL=C TZ=UTC
export CFLAGS="-O2 -g0 -ffile-prefix-map=$work=. -fstack-protector-strong -D_FORTIFY_SOURCE=2 -DLIBXML_STATIC"
export CPPFLAGS="-I$prefix/include" LDFLAGS="-L$prefix/lib -static-libgcc -Wl,--no-insert-timestamp -Wl,--dynamicbase -Wl,--nxcompat -Wl,--high-entropy-va"
export PKG_CONFIG_LIBDIR=$prefix/lib/pkgconfig PKG_CONFIG="pkg-config --static"
mkdir -p "$work" "$downloads" "$out"

fetch() { # url sha256
    local file; file=$downloads/$(basename "$1")
    [ -f "$file" ] || curl -fsSL --proto '=https' --retry 5 --retry-all-errors --max-time 300 -o "$file" "$1"
    echo "$2  $file" | sha256sum -c - >/dev/null || { rm -f "$file"; echo "wrong hash: $1" >&2; exit 1; }
    mkdir -p "$work/src"
    tar -xf "$file" -C "$work/src"
}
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
    local name=$1 folder=$work/src/$2; shift 2
    cd "$folder"
    step "$name-configure" ./configure --host=$target --prefix=$prefix --libdir=$prefix/lib --disable-shared --enable-static "$@"
    step "$name-make" make -j"$(nproc)"
    step "$name-install" make install
}
# --enable-fat: chooses by the computer's processor, not by the one that builds.
CC_FOR_BUILD=gcc library gmp gmp-6.3.0 --enable-fat --with-pic
library nettle nettle-4.0 --enable-fat --disable-documentation --disable-openssl
library libtasn1 libtasn1-4.21.0 --disable-doc
library gnutls gnutls-3.8.14 --with-included-unistring --without-p11-kit --without-idn --without-zlib --without-brotli \
    --without-zstd --without-tpm --without-tpm2 --disable-doc --disable-tools --disable-tests --disable-cxx --disable-nls --disable-libdane
# The header takes for granted that GnuTLS is a DLL.
sed -i 's/__declspec(dllimport)//' "$prefix/include/gnutls/gnutls.h"
library libxml2 libxml2-2.15.4 --without-python --without-iconv --without-zlib --without-modules --without-threads

cd "$work/src/zlib-1.4"
step zlib make -f win32/Makefile.gcc PREFIX=$target- LOC="$CFLAGS" BINARY_PATH=$prefix/bin INCLUDE_PATH=$prefix/include LIBRARY_PATH=$prefix/lib libz.a install

cd "$work/src/openconnect-9.21"
# libtool would not put static libraries into a DLL by itself.
export lt_cv_deplibs_check_method=pass_all
# The script is never run, but configure wants a name.
step openconnect-configure ./configure --host=$target --prefix=$prefix --enable-shared --disable-static --disable-nls --disable-docs --with-gnutls --without-openssl \
    --without-libpskc --without-stoken --without-libpcsclite --without-libproxy --without-lz4 --without-gssapi --without-java --with-vpnc-script=none.js
step openconnect-make make -j"$(nproc)" libopenconnect.la openconnect.exe
cp .libs/openconnect.exe .libs/libopenconnect-5.dll "$out/"
$target-gcc $CFLAGS -Wall -Wextra -Werror -municode -I. -o "$out/host.exe" "$here/host.c" $LDFLAGS .libs/libopenconnect.dll.a -lcrypt32 -lws2_32
$target-strip "$out"/*.exe "$out"/*.dll
cd "$out"
for file in *.exe *.dll; do
    echo "$file $(stat -c %s "$file") bytes, needs $($target-objdump -p "$file" | sed -n 's/^.*DLL Name: //p' | sort -f | tr '\n' ' ')"
done
sha256sum *.exe *.dll | tee SHA256SUMS
