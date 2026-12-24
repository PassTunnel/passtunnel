# PassTunnel's MCP server, `passtunnel mcp` on stdin and stdout, in a container: for MCP directories
# that build and introspect servers from a Dockerfile (docs/LINUX.md, Distribution).
#
#   docker build -t passtunnel .
#   docker run -i --rm passtunnel
#
# It starts without profiles or a secret store and answers `initialize` and `tools/list`. Inside a
# container it can only manage that container's own VPN connections, and only with a passtunneld
# running there: to manage this computer's VPN, install PassTunnel on it instead. A development build
# (version 0.0.0-dev); the release builds are scripts/build-app.sh (macOS) and
# scripts/build-linux.sh.

# swift:6.4.1-noble, the image of the Linux CI jobs, pinned by the digest of its multi-arch index.
FROM swift:6.4.4-noble@sha256:bebbd782deedca01bba833c13bc9c59fdedfe021d6ef297d257e2ea316998a64 AS build
WORKDIR /src
COPY . .
RUN scripts/swift-retry.sh swift build -c release --static-swift-stdlib --product passtunnel \
    && install -D -m 0755 "$(swift build -c release --static-swift-stdlib --show-bin-path)/passtunnel" /out/passtunnel \
    && strip --strip-debug /out/passtunnel

# ubuntu:24.04, the release the build image is based on (the same glibc and libstdc++), pinned by the
# digest of its multi-arch index. It follows the build image's release and is changed by hand together
# with it: Dependabot only updates the digest (.github/dependabot.yml). The Swift runtime is linked
# into the binary.
FROM ubuntu:24.04@sha256:168a88cc61bdd95c8f871e3903d4e0a525e340c2b28a70dadd6d1503ecc7c391
RUN apt-get update && apt-get install -y --no-install-recommends openssl \
    && rm -rf /var/lib/apt/lists/*
RUN groupadd --gid 10001 mcp \
    && useradd --uid 10001 --gid 10001 --create-home --shell /usr/sbin/nologin mcp
COPY --from=build /out/passtunnel /usr/local/bin/passtunnel
USER 10001:10001
WORKDIR /home/mcp
ENTRYPOINT ["passtunnel", "mcp"]
