FROM node:22.22.0-bookworm-slim@sha256:dd9d21971ec4395903fa6143c2b9267d048ae01ca6d3ea96f16cb30df6187d94 AS frontend
WORKDIR /src/web
COPY web/package.json web/pnpm-lock.yaml ./
RUN --mount=type=secret,id=build-ca \
    if [ -s /run/secrets/build-ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/build-ca; fi \
    && npm install -g "$(node -p 'require("./package.json").packageManager')" \
    && pnpm install --frozen-lockfile
COPY web/ ./
COPY tools/generate-permissions.ps1 /src/tools/generate-permissions.ps1
RUN pnpm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.203-noble@sha256:8a90a473da5205a16979de99d2fc20975e922c68304f5c79d564e666dc3982fc AS build-sdk

FROM build-sdk AS source
WORKDIR /src

FROM source AS server-build
RUN --mount=type=bind,target=/src,rw \
    --mount=type=cache,id=sqlobserver-nuget,target=/root/.nuget/packages,sharing=locked \
    --mount=type=secret,id=build-ca,target=/etc/ssl/certs/ca-certificates.crt,mode=0444 \
    dotnet restore src/SqlObserver.Server --locked-mode && dotnet publish src/SqlObserver.Server -c Release --no-restore -o /out/server /p:UseAppHost=false

FROM source AS migration-build
RUN --mount=type=bind,target=/src,rw \
    --mount=type=cache,id=sqlobserver-nuget,target=/root/.nuget/packages,sharing=locked \
    --mount=type=secret,id=build-ca,target=/etc/ssl/certs/ca-certificates.crt,mode=0444 \
    dotnet restore src/SqlObserver.Cli --locked-mode && dotnet publish src/SqlObserver.Cli -c Release --no-restore -o /out/migrate /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-azurelinux3.0@sha256:89570e7bfd580a74dd99b72498f01fc1a7a56f815b51eba57f2444a0e3b7d9fc AS microsoft-runtime
RUN --mount=type=bind,source=deploy/docker/update-azurelinux.sh,target=/tmp/update-azurelinux.sh,readonly \
    --mount=type=secret,id=build-ca,mode=0444 \
    /bin/sh /tmp/update-azurelinux.sh

# Preserve the signed RPM inventory and copy the installed runtime after package erasure.
# The Photon Bake profile supplies its own complete runtime through this named context.
FROM scratch AS runtime-base
COPY --from=microsoft-runtime / /
ENV PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
    APP_UID=1654 ASPNETCORE_HTTP_PORTS=8080 DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_VERSION=10.0.15 ASPNET_VERSION=10.0.15

FROM runtime-base AS migrate
WORKDIR /app
COPY --from=migration-build /out/migrate/ ./
RUN chmod -R a+rX /app
USER $APP_UID
ENTRYPOINT ["dotnet","SqlObserver.Cli.dll","migrate"]

FROM runtime-base AS server-runtime

FROM server-runtime AS server
WORKDIR /app
RUN install -d -o 1654 -g 1654 -m 0700 /var/lib/sqlobserver/keys
COPY --from=server-build /out/server/ ./
COPY --from=frontend /src/web/dist/ ./dashboard/
ENV SqlObserver__EnableContainerProbes=true SqlObserver__WebRootPath=/app/dashboard SqlObserver__RequireCurrentSchema=true Logging__Console__FormatterName=json
RUN chmod -R a+rX /app
USER $APP_UID
EXPOSE 8443
ENTRYPOINT ["dotnet","SqlObserver.Server.dll"]
