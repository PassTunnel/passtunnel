# The program and its library for Linux, with the sanitizers of the compiler: docs/WINDOWS_CONNECT_PROGRAM.md, "Tests".
FROM ubuntu@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09
RUN apt-get update -qq -o Acquire::Retries=5 && apt-get install -y -qq -o Acquire::Retries=5 ca-certificates && apt-get update -qq -o Acquire::Retries=5 --snapshot 20261220T000000Z \
	&& apt-get install -y -qq -o Acquire::Retries=5 --no-install-recommends --snapshot 20261220T000000Z clang libclang-rt-18-dev llvm make pkg-config curl xz-utils file \
	libgnutls28-dev libxml2-dev zlib1g-dev nettle-dev libgmp-dev iproute2 iptables iputils-ping python3 openssl
ARG OPENCONNECT_VERSION=9.21
ARG OPENCONNECT_SHA256=5b32369467db6e5f317aa1ed12cfcbb81ed00bdbc765450b6bfcbdc300944a58
RUN mkdir /build && cd /build \
	&& curl -fsSL --retry 5 --retry-all-errors -o openconnect.tar.gz https://www.infradead.org/openconnect/download/openconnect-$OPENCONNECT_VERSION.tar.gz \
	&& echo "$OPENCONNECT_SHA256  openconnect.tar.gz" | sha256sum -c && tar xf openconnect.tar.gz && cd openconnect-$OPENCONNECT_VERSION \
	&& sed -i 's/hpke=yes/hpke=/' configure \
	&& CC=clang CFLAGS="-g -O1 -fno-omit-frame-pointer -fsanitize=address,undefined" ./configure --with-gnutls --with-vpnc-script=/bin/true --disable-nls --enable-static --disable-shared \
		--without-libproxy --without-stoken --without-libpcsclite --without-libpskc --without-gssapi --without-lz4 --disable-docs >/dev/null \
	&& make -j"$(nproc)" libopenconnect.la >/dev/null 2>&1 && cp .libs/libopenconnect.a openconnect.h /build
