#!/bin/bash
# Runs build.sh in Ubuntu 24.04 with its packages as they were on one day, so that the same files come out later.
#
#   build-in-container.sh DOWNLOADS OUT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$1" "$2"
image=ubuntu@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09
docker run --rm -v "$here:/work:ro" -v "$(cd "$1" && pwd):/downloads" -v "$(cd "$2" && pwd):/out" -e DEBIAN_FRONTEND=noninteractive "$image" bash -ec '
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends ca-certificates >/dev/null 2>&1
    apt-get update -qq --snapshot 20261220T000000Z
    apt-get install -y -qq --no-install-recommends --snapshot 20261220T000000Z \
        gcc-mingw-w64-x86-64-win32 gcc libc6-dev make m4 pkg-config curl xz-utils file python3 >/dev/null
    dpkg-query -W gcc-mingw-w64-x86-64-win32 binutils-mingw-w64-x86-64 mingw-w64-x86-64-dev
    /work/build.sh /downloads /out'
