# A client machine for tunnel-test.sh (Tests/ocserv/README.md). TEST ONLY. One stage for each base image,
# chosen with `docker build --target client-ubuntu|client-debian` (run-tunnel-tests.sh): both name their
# image literally, by tag and by the digest of its multi-arch index, so that scanners and Dependabot see
# the pin (the root Dockerfile's and Tests/ocserv/Dockerfile's images, which stay the same release).
# EXTRA adds the DNS backend's packages (openresolv, or systemd with systemd-resolved, which then runs
# as the container's init); install-client-packages.sh is shared by both stages.

FROM ubuntu:24.04@sha256:562111b88caa79c71391c0c4d3c2114a7d5c35915c20561fd893cb1e07929e6b AS client-ubuntu
ARG EXTRA=""
COPY install-client-packages.sh /tmp/install-client-packages.sh
RUN sh /tmp/install-client-packages.sh ${EXTRA} && rm /tmp/install-client-packages.sh

FROM debian:trixie-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 AS client-debian
ARG EXTRA=""
COPY install-client-packages.sh /tmp/install-client-packages.sh
RUN sh /tmp/install-client-packages.sh ${EXTRA} && rm /tmp/install-client-packages.sh
