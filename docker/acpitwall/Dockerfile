# syntax=docker/dockerfile:1

# Carrier image of this distribution: it only holds a self-contained linux-x64 build of AssettoServer under
# /opt/assettoserver and, as its default command, copies it into the volume mounted at /target (see seed.sh).
# the consuming application mounts that volume read-only and runs /opt/assettoserver/current/AssettoServer. The image never runs the
# server itself. Build from the repository root:
#   docker build -f docker/acpitwall/Dockerfile --build-arg VERSION=1.0.0 --build-arg REVISION=$(git rev-parse HEAD) \
#     -t ghcr.io/wernersbacher/acpitwall-assettoserver:v1.0.0 .
# dev/release.ps1 does that for a release, from a clean checkout of the tag.
#
ARG WITH_CA='if [ -s /run/secrets/ca_cert ]; then cat /etc/ssl/certs/ca-certificates.crt /run/secrets/ca_cert > /tmp/ca.pem; export SSL_CERT_FILE=/tmp/ca.pem; fi'

# ---------------------------------------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG WITH_CA
# Version without the leading "v" (SemVer, e.g. 1.0.0); it is passed to MinVer explicitly, so the binary reports it
# no matter which tags the build context has (see README, "the consuming application distribution").
ARG VERSION=0.0.0-dev
# Steward bridge protocol (StewardAdjudicationBridge.Protocol); passed in for the label, the build checks it.
ARG PROTOCOL=1

WORKDIR /src
COPY . ./

RUN --mount=type=secret,id=ca_cert,required=false --mount=type=tmpfs,target=/tmp \
    --mount=type=cache,target=/root/.nuget/packages,sharing=locked \
    eval "$WITH_CA" && \
    V="${VERSION#v}" && \
    rm -rf out-linux-x64 && \
    dotnet publish AssettoServer.slnx -r linux-x64 -c Release -p:MinVerVersionOverride="$V" && \
    mkdir -p /opt/assettoserver && cp -R out-linux-x64/. /opt/assettoserver/ && \
    echo "v$V" > /opt/assettoserver/VERSION && \
    sed -n 's/.*const string Protocol = "\([0-9][0-9]*\)".*/\1/p' AssettoServer/Server/StewardAdjudicationBridge.cs \
        > /opt/assettoserver/ACPITWALL_PROTOCOL && \
    { test "$(cat /opt/assettoserver/ACPITWALL_PROTOCOL)" = "$PROTOCOL" || \
      { echo "Steward protocol in the source differs from --build-arg PROTOCOL=$PROTOCOL" >&2; exit 1; }; } && \
    chmod -R a+rX,go-w /opt/assettoserver && chmod 0755 /opt/assettoserver/AssettoServer

# ---------------------------------------------------------------------------------------------------------------------
FROM busybox:1.37.0-musl
ARG VERSION=0.0.0-dev
ARG REVISION=unknown
ARG PROTOCOL=1

LABEL org.opencontainers.image.title="AssettoServer carrier image" \
      org.opencontainers.image.description="AssettoServer build of this distribution; seeds itself into /target" \
      org.opencontainers.image.source="https://github.com/wernersbacher/ACServer" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      io.acpitwall.steward-protocol="${PROTOCOL}"

COPY --from=build /opt/assettoserver/ /opt/assettoserver/
COPY --chmod=0755 docker/acpitwall/seed.sh /usr/local/bin/seed

# A fresh named volume mounted at /target takes over this directory's owner, so the seed can run as 1001.
RUN mkdir /target && chown 1001:1001 /target
USER 1001:1001
CMD ["/usr/local/bin/seed"]
