# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
# Base images are pinned by digest; Dependabot proposes new digests weekly.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:8e275ae10c1e25bad09a33afd15ae38a96fb8c7b7183b3a158a35d58e4dd46da AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/Clearr/Clearr.csproj src/Clearr/
COPY src/Clearr.Core/Clearr.Core.csproj src/Clearr.Core/
RUN dotnet restore src/Clearr/Clearr.csproj
COPY src/Clearr/ src/Clearr/
COPY src/Clearr.Core/ src/Clearr.Core/
ARG VERSION=0.2.0
RUN dotnet publish src/Clearr/Clearr.csproj -c Release -o /app -p:UseAppHost=false -p:Version=$VERSION

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine@sha256:9dd98219c969bce690111b002347724bbcb903c4604ec3bd09b452ed640b816a
# su-exec drops from root to PUID:PGID; tzdata makes TZ work for the daily run time.
# apk upgrade: the base image can lag behind Alpine's security fixes (the image scan fails on fixable ones).
# hadolint ignore=DL3017,DL3018
RUN apk upgrade --no-cache && apk add --no-cache su-exec tzdata
WORKDIR /app
COPY --from=build /app .
COPY --chmod=755 docker/entrypoint.sh /entrypoint.sh
COPY --chmod=755 docker/healthcheck.sh /healthcheck.sh
# PUID/PGID: the user Clearr runs as and owns /config with (linuxserver.io convention).
# ASPNETCORE_HTTP_PORTS: the .NET image's default (8080) is cleared; Clearr opens its own ports (CLEARR_PORT, HTTPS in Settings).
ENV CLEARR_PORT=8585 \
    ASPNETCORE_HTTP_PORTS= \
    CLEARR_CONFIG_DIR=/config \
    TZ=Etc/UTC \
    PUID=1000 \
    PGID=1000 \
    HOME=/tmp \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
VOLUME /config
EXPOSE 8585 8586
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 CMD ["/healthcheck.sh"]
LABEL org.opencontainers.image.title="Clearr" \
      org.opencontainers.image.description="Clears shows, seasons and movies through Sonarr/Radarr once everyone who started them in Jellyfin has finished." \
      org.opencontainers.image.source="https://github.com/samuelcomplex/clearr" \
      org.opencontainers.image.licenses="GPL-3.0-or-later"
ENTRYPOINT ["/entrypoint.sh"]
