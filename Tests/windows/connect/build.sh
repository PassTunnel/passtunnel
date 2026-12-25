#!/bin/sh
# In the image of the Dockerfile beside this: the program with the sanitizers, and the fuzzers. The result is in /build.
set -eu
source=/repo/windows/PassTunnel.Connect tests=/repo/Tests/windows/connect
flags="-std=gnu11 -g -O1 -Wall -Wextra -Werror -fno-omit-frame-pointer -I/build -I$source"
clang $flags -fsanitize=address,undefined -o /build/passtunnel-connect "$source"/connect.c "$source"/input.c "$source"/settings.c "$source"/text.c "$tests"/system-linux.c \
	/build/libopenconnect.a $(pkg-config --libs gnutls p11-kit-1 libtasn1 libxml-2.0 zlib nettle hogweed gmp) -lm -lpthread
if [ -e "$tests/fuzz.c" ]; then
	clang $flags -fsanitize=fuzzer,address,undefined -fno-sanitize-recover=all -o /build/fuzz "$tests"/fuzz.c "$source"/input.c "$source"/settings.c "$source"/text.c
fi
