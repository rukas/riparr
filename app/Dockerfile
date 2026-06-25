# Ripper — Blazor Server disc ripper, with MakeMKV baked in.
#
# Build context is the `app/` directory:
#   docker build -t ripper -f app/Dockerfile app
#
# Target linux/amd64 only — MakeMKV ships arch-specific binaries:
#   docker buildx build --platform linux/amd64 -t ripper -f app/Dockerfile app
#
# Runtime expects an optical drive passed through (`--device=/dev/sr0`) and an output volume
# mapped to /output. See app/unraid/ripper.xml for the Unraid Community-Apps template.

# ---------------------------------------------------------------------------
# Stage 1 — publish the .NET app.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first (cached unless project files change). Only the Web graph (→ Core, Infrastructure)
# is needed for the image; Cli/Tests are excluded.
COPY Directory.Build.props ./
COPY src/Ripper.Core/Ripper.Core.csproj src/Ripper.Core/
COPY src/Ripper.Infrastructure/Ripper.Infrastructure.csproj src/Ripper.Infrastructure/
COPY src/Ripper.Web/Ripper.Web.csproj src/Ripper.Web/
RUN dotnet restore src/Ripper.Web/Ripper.Web.csproj

COPY src/ src/
RUN dotnet publish src/Ripper.Web/Ripper.Web.csproj -c Release -o /app/publish --no-restore

# ---------------------------------------------------------------------------
# Stage 2 — compile MakeMKV (oss + bin) on the SAME base as the runtime so the
# binary's shared-lib versions (libssl/libexpat/libavcodec) match what apt
# installs in the final stage. Follows the jlesage/makemkv precedent.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS makemkv
ARG MAKEMKV_VERSION=1.18.1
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
LABEL org.opencontainers.image.title="Ripper" \
      org.opencontainers.image.description="Blazor Server optical-disc ripper with DiscDB naming + MakeMKV"

# Runtime deps: MakeMKV's shared libs (ssl/expat/avcodec), eject(1) for the drive-eject fallback,
# gosu for PUID/PGID privilege drop, ca-certificates for DiscDB/Amazon HTTPS.
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates libssl3 libexpat1 libavcodec-extra gosu eject \
    && rm -rf /var/lib/apt/lists/*

# Bring in the compiled MakeMKV (binary + proprietary libs + data).
COPY --from=makemkv /usr/bin/makemkvcon /usr/bin/makemkvcon
COPY --from=makemkv /usr/lib/libmakemkv.so* /usr/lib/
COPY --from=makemkv /usr/lib/libdriveio.so* /usr/lib/
COPY --from=makemkv /usr/share/MakeMKV /usr/share/MakeMKV
RUN ldconfig

WORKDIR /app
COPY --from=build /app/publish ./

# Config via env (overrides appsettings.json). See app/PLAN.md Phase 4.
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    Ripper__MakeMkv__ExecutablePath=/usr/bin/makemkvcon \
    Ripper__Output__BasePath=/output \
    PUID=99 \
    PGID=100 \
    UMASK=022

EXPOSE 8080
VOLUME /output

COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod +x /usr/local/bin/docker-entrypoint.sh
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
