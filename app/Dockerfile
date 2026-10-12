# Riparr — Blazor Server disc ripper, with MakeMKV baked in.
#
# Build context is the `app/` directory:
#   docker build -t riparr -f app/Dockerfile app
#
# Target linux/amd64 only — MakeMKV ships arch-specific binaries:
#   docker buildx build --platform linux/amd64 -t riparr -f app/Dockerfile app
#
# Runtime expects an optical drive passed through (`--device=/dev/sr0`) and an output volume
# mapped to /output. See app/unraid/riparr.xml for the Unraid Community-Apps template.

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
RUN dotnet publish src/Riparr.Web/Riparr.Web.csproj -c Release -o /app/publish --no-restore

# ---------------------------------------------------------------------------
# Stage 2 — compile MakeMKV (oss + bin) on the SAME base as the runtime so the
# binary's shared-lib versions (libssl/libexpat/libavcodec) match what apt
# installs in the final stage. Follows the jlesage/makemkv precedent.
#
# LICENSING: makemkv-bin is proprietary; its EULA does not grant redistribution rights, so an image
# built from this file DOES contain MakeMKV and is not, strictly, ours to redistribute. We follow the
# widely-used jlesage/makemkv precedent (bake in + publish, tolerated in practice by MakeMKV). No
# registration key is baked in — users supply their own via MAKEMKV_KEY, defaulting to the public beta.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS makemkv
ARG MAKEMKV_VERSION=1.18.4
WORKDIR /tmp/makemkv
RUN apt-get update && apt-get install -y --no-install-recommends \
        build-essential pkg-config wget ca-certificates \
        libc6-dev libssl-dev libexpat1-dev libavcodec-dev zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*
RUN wget -q "https://www.makemkv.com/download/makemkv-oss-${MAKEMKV_VERSION}.tar.gz" \
    && wget -q "https://www.makemkv.com/download/makemkv-bin-${MAKEMKV_VERSION}.tar.gz" \
    && tar xzf "makemkv-oss-${MAKEMKV_VERSION}.tar.gz" \
    && tar xzf "makemkv-bin-${MAKEMKV_VERSION}.tar.gz"
# Headless: build makemkvcon only (no Qt GUI).
RUN cd "makemkv-oss-${MAKEMKV_VERSION}" \
    && ./configure --disable-gui --prefix=/usr \
    && make -j"$(nproc)" \
    && make install
# The bin package is prebuilt — `make install` just stages it; pre-accept the EULA so it's non-interactive.
RUN cd "makemkv-bin-${MAKEMKV_VERSION}" \
    && mkdir -p tmp && echo "accepted" > tmp/eula_accepted \
    && make install

# ---------------------------------------------------------------------------
# Stage 3 — runtime.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.title="Riparr" \
      org.opencontainers.image.description="Blazor Server optical-disc ripper with DiscDB naming + MakeMKV"

# Runtime deps: MakeMKV's shared libs (ssl/expat/avcodec), eject(1) for the drive-eject fallback,
# gosu for PUID/PGID privilege drop, curl for the MAKEMKV_KEY=BETA key fetch (see entrypoint),
# ca-certificates for DiscDB/Amazon HTTPS, ffmpeg (+ffprobe) for contact sheets of identify rips.
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates libssl3 libexpat1 libavcodec-extra gosu eject curl ffmpeg \
    && rm -rf /var/lib/apt/lists/*

# Bring in the compiled MakeMKV (binary + proprietary libs + data).
COPY --from=makemkv /usr/bin/makemkvcon /usr/bin/makemkvcon
COPY --from=makemkv /usr/lib/libmakemkv.so* /usr/lib/
COPY --from=makemkv /usr/lib/libdriveio.so* /usr/lib/
COPY --from=makemkv /usr/share/MakeMKV /usr/share/MakeMKV
RUN ldconfig

WORKDIR /app
COPY --from=build /app/publish ./

# Config via env (overrides appsettings.json).
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    Riparr__MakeMkv__ExecutablePath=/usr/bin/makemkvcon \
    Riparr__Output__MoviesPath=/movies \
    Riparr__Output__SeriesPath=/tv \
    Riparr__Output__IdentifyPath=/identify \
    MAKEMKV_KEY=BETA \
    PUID=99 \
    PGID=100 \
    UMASK=022

EXPOSE 8080
VOLUME /movies /tv /identify

COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
