# Linux/amd64 build toolchain for deployments using the alternative runtime.
# Renew the pins together using the version from global.json. Read the URL and
# SHA-512 for linux-x64 from Microsoft's release metadata; then build and run
# dotnet restore --locked-mode. Run the following from the repository root:
# curl -fsSL https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json |
#   jq -er --arg v "$(jq -r .sdk.version global.json)" '[.releases[] | .sdks[]? | select(.version==$v) | .files[] | select(.rid=="linux-x64")] | unique_by(.url,.hash) | if length == 1 then (.[0] | .url, .hash) else error("SDK archive is missing or ambiguous") end'
FROM node:22.22.0-bookworm-slim@sha256:dd9d21971ec4395903fa6143c2b9267d048ae01ca6d3ea96f16cb30df6187d94 AS bootstrap
COPY global.json /tmp/global.json
# Ubuntu's minimal base has no public CA bundle yet. Bootstrap its signed
# HTTPS package repository with the pinned Node image's Mozilla roots.
RUN node -e "if (require('/tmp/global.json').sdk.version !== '10.0.203') throw Error('Update the SDK archive pin for global.json'); require('fs').writeFileSync('/mozilla.pem', require('tls').rootCertificates.join('\n') + '\n')"

FROM ubuntu:24.04@sha256:261d8cb462e9e7dba34577fd5e443220b1d9cc650157958bbab4523a5c5124e2 AS sdk
ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=true
RUN --mount=type=bind,from=bootstrap,source=/mozilla.pem,target=/tmp/mozilla.pem \
    --mount=type=secret,id=build-ca,mode=0444 \
    set -eu; \
    test "$(dpkg --print-architecture)" = amd64; \
    bootstrap_ca=/tmp/mozilla.pem; \
    download_ca=/etc/ssl/certs/ca-certificates.crt; \
    if test -f /run/secrets/build-ca; then bootstrap_ca=/run/secrets/build-ca; download_ca="$bootstrap_ca"; fi; \
    sed -i 's|http://|https://|g' /etc/apt/sources.list.d/ubuntu.sources; \
    apt-get -o "Acquire::https::CaInfo=$bootstrap_ca" update; \
    DEBIAN_FRONTEND=noninteractive apt-get -o "Acquire::https::CaInfo=$bootstrap_ca" install -y --no-install-recommends \
        ca-certificates curl libgcc-s1 libgssapi-krb5-2 libicu74 libssl3t64 libstdc++6 tzdata zlib1g; \
    rm -rf /var/lib/apt/lists/*; \
    curl --fail --show-error --silent --location --proto '=https' --proto-redir '=https' --retry 3 \
        --cacert "$download_ca" --output /tmp/sdk.tar.gz \
        https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.203/dotnet-sdk-10.0.203-linux-x64.tar.gz; \
    echo 'fdc36a27285b6f39b625814454f4dd3e76f2259c1279d0317d7fa297514bba607de323290d42caf67f62b9081ab26b6edb079e00f2b8c709c5826d3349a451d9  /tmp/sdk.tar.gz' | sha512sum --check --strict; \
    mkdir -p "$DOTNET_ROOT"; \
    tar -xzf /tmp/sdk.tar.gz -C "$DOTNET_ROOT"; \
    rm /tmp/sdk.tar.gz; \
    ln -s "$DOTNET_ROOT/dotnet" /usr/bin/dotnet; \
    test "$(dotnet --version)" = 10.0.203
WORKDIR /src
