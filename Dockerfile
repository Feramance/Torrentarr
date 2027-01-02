# Stage 1: Build React Frontend
FROM node:22.24.0-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS frontend-build
WORKDIR /app/frontend

# Set npm timeout settings to prevent hanging
ENV NPM_CONFIG_FETCH_TIMEOUT=600000 \
    NPM_CONFIG_FETCH_RETRY=5 \
    NPM_CONFIG_FETCH_RETRY_MINTIMEOUT=20000 \
    NPM_CONFIG_FETCH_RETRY_MAXTIMEOUT=120000

# Copy package files and npm config from webui/
COPY webui/package*.json webui/.npmrc* ./

# Install dependencies with cache mount and timeout settings
RUN --mount=type=cache,target=/root/.npm \
    npm ci --prefer-offline --no-audit --loglevel=warn

# Copy frontend source
COPY webui/ ./

# Build production bundle
RUN npm run build

# Stage 2: Build .NET Backend
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS backend-build
WORKDIR /app
# Optional build-only budget; the runtime container remains unrestricted.
ARG DOTNET_PROCESSOR_COUNT

# Copy solution and project files for restore layer caching
COPY Torrentarr.slnx ./
COPY src/Torrentarr.Core/*.csproj ./src/Torrentarr.Core/
COPY src/Torrentarr.Infrastructure/*.csproj ./src/Torrentarr.Infrastructure/
COPY src/Torrentarr.Host/*.csproj ./src/Torrentarr.Host/
COPY src/Torrentarr.WebUI/*.csproj ./src/Torrentarr.WebUI/
COPY src/Torrentarr.Workers/*.csproj ./src/Torrentarr.Workers/
COPY Directory.Build.props ./
COPY Directory.Build.targets ./
COPY global.json nuget.config ./

# Restore only the Host project and its transitive dependencies
RUN dotnet restore src/Torrentarr.Host/Torrentarr.Host.csproj
# Worker ReadyToRun uses the image architecture, not the build host's architecture.
ARG TARGETARCH
RUN case "$TARGETARCH" in amd64) arch=x64 ;; arm64) arch=arm64 ;; *) exit 1 ;; esac \
    && dotnet restore src/Torrentarr.Workers/Torrentarr.Workers.csproj -r "linux-$arch" -p:SelfContained=false -p:PublishReadyToRun=true

# Copy source code
COPY src/ ./src/
COPY docs/assets/openapi.json ./docs/assets/openapi.json
# Overlay the built React app from the frontend stage
COPY --from=frontend-build /app/src/Torrentarr.Host/wwwroot ./src/Torrentarr.Host/wwwroot

# Build and publish
ARG VERSION
RUN dotnet publish src/Torrentarr.Host/Torrentarr.Host.csproj \
    -c Release \
    -o /app/publish \
    ${VERSION:+-p:InformationalVersion="$VERSION"} \
    --no-restore
RUN case "$TARGETARCH" in amd64) arch=x64 ;; arm64) arch=arm64 ;; *) exit 1 ;; esac \
    && dotnet publish src/Torrentarr.Workers/Torrentarr.Workers.csproj \
    -c Release \
    -r "linux-$arch" --self-contained false -p:PublishReadyToRun=true \
    -o /app/publish \
    ${VERSION:+-p:InformationalVersion="$VERSION"} \
    --no-restore

# Stage 3: Runtime Image
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime
ARG VERSION="7.1.0-1"
LABEL Name="Torrentarr"
LABEL Maintainer="feramance"
LABEL Version="${VERSION}"
LABEL org.opencontainers.image.source=https://github.com/feramance/torrentarr
WORKDIR /app

# The entrypoint needs root briefly to reconcile ownership of a bind-mounted
# /config directory before dropping to PUID:PGID.
USER root

# Install runtime dependencies and the privilege-drop/init helpers used by the
# PUID/PGID entrypoint.
RUN apt-get update && \
    apt-get install -y --no-install-recommends \
    curl \
    ca-certificates \
    gosu \
    tini && \
    rm -rf /var/lib/apt/lists/*

# Copy published application from build stage
COPY --from=backend-build /app/publish ./

# The entrypoint starts as root only long enough to reconcile /config, then
# drops to the requested PUID:PGID before starting the application.
COPY docker-entrypoint.sh /usr/local/bin/torrentarr-entrypoint.sh
RUN chmod 0755 /usr/local/bin/torrentarr-entrypoint.sh

# Set environment variables
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_CONTENTROOT=/app \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    TORRENTARR_CONFIG=/config/config.toml

# Expose ports
EXPOSE 6969

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=40s --retries=3 \
    CMD ["/app/Torrentarr.Host", "--healthcheck"]

# Volume mounts
VOLUME ["/config", "/data"]

# Run the Host orchestrator through the PUID/PGID-aware entrypoint.
ENTRYPOINT ["/usr/local/bin/torrentarr-entrypoint.sh"]
CMD ["/app/Torrentarr.Host"]
