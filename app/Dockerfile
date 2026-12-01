# Riparr — Blazor Server disc ripper. MakeMKV is NOT in the image; it's compiled on first start.
#
# Build context is the `app/` directory:
#   docker build -t riparr -f app/Dockerfile app
#
# Target linux/amd64 only — MakeMKV ships arch-specific binaries:
#   docker buildx build --platform linux/amd64 -t riparr -f app/Dockerfile app
#
# Runtime expects an optical drive passed through (`--device=/dev/sr0`), the library volumes, a /config
# volume and MAKEMKV_ACCEPT_EULA=yes. See app/unraid/riparr.xml for the Unraid Community-Apps template.

# ---------------------------------------------------------------------------
# Stage 1 — publish the .NET app.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first (cached unless project files change). Only the Web graph (→ Core, Infrastructure)
# is needed for the image; Cli/Tests are excluded.
COPY Directory.Build.props ./
COPY src/Riparr.Core/Riparr.Core.csproj src/Riparr.Core/
COPY src/Riparr.Infrastructure/Riparr.Infrastructure.csproj src/Riparr.Infrastructure/
COPY src/Riparr.Web/Riparr.Web.csproj src/Riparr.Web/
RUN dotnet restore src/Riparr.Web/Riparr.Web.csproj

COPY src/ src/
# The release tag's version (docker.yml passes it); empty keeps <Version> from the project file.
ARG RIPARR_VERSION=
RUN dotnet publish src/Riparr.Web/Riparr.Web.csproj -c Release -o /app/publish --no-restore \
    ${RIPARR_VERSION:+-p:Version=$RIPARR_VERSION}

# ---------------------------------------------------------------------------
# Stage 2 — runtime.
#
# LICENSING: makemkv-bin is proprietary and its EULA does not grant redistribution rights, so this image
# ships no MakeMKV. On first start the entrypoint downloads MakeMKV from makemkv.com and compiles it into
# /config/makemkv, once the user has accepted the EULA with MAKEMKV_ACCEPT_EULA=yes (the same approach as
# BluForge and Engram). The image therefore carries the toolchain and -dev headers MakeMKV builds against.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.title="Riparr" \
      org.opencontainers.image.description="Blazor Server optical-disc ripper with DiscDB naming + MakeMKV"

# Runtime deps: MakeMKV's shared libs (ssl/expat/avcodec), eject(1) for the drive-eject fallback,
# gosu for PUID/PGID privilege drop, curl for the MakeMKV download and the MAKEMKV_KEY=BETA key
# fetch (see entrypoint), ca-certificates for HTTPS, ffmpeg (+ffprobe) for contact sheets of
# identify rips. Second line: what makemkv-oss needs to compile headless on first start.
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates libssl3 libexpat1 libavcodec-extra gosu eject curl ffmpeg \
        build-essential pkg-config libc6-dev libssl-dev libexpat1-dev libavcodec-dev zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*

# The MakeMKV version the entrypoint installs by default, and its tarballs' checksums. Older releases
# stay downloadable from makemkv.com's /download/old/, so this pin keeps working; the weekly
# makemkv-update workflow proposes bumps to this line and makemkv.sha256 together. A user picks another
# version with MAKEMKV_VERSION at run time (blank = this pin), and the next start installs it.
ARG MAKEMKV_VERSION=2.0.0
ENV MAKEMKV_PINNED_VERSION=${MAKEMKV_VERSION}
COPY makemkv.sha256 /usr/local/share/riparr/makemkv.sha256

WORKDIR /app
COPY --from=build /app/publish ./

# Config via env (overrides appsettings.json).
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    Riparr__DataPath=/config/data \
    Riparr__MakeMkv__ExecutablePath=/usr/bin/makemkvcon \
    Riparr__Output__MoviesPath=/movies \
    Riparr__Output__SeriesPath=/tv \
    Riparr__Output__IdentifyPath=/identify \
    MAKEMKV_VERSION=${MAKEMKV_VERSION} \
    MAKEMKV_ACCEPT_EULA= \
    MAKEMKV_KEY= \
    PUID=99 \
    PGID=100 \
    UMASK=022

EXPOSE 8080
VOLUME /config /movies /tv /identify

COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
