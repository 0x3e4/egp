# syntax=docker/dockerfile:1
#
# Build context is the EwsGraphProxy/ folder (next to this file), e.g.:
#   docker build -t ewsgraphproxy .
# See README.md "Docker" section for required volumes/env vars at runtime.

FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src

# Restore first, based only on the project files, so this layer stays cached
# across rebuilds that only touch .cs files.
COPY EwsGraphProxy.sln NuGet.config Directory.Build.props ./
COPY src/EwsGraphProxy.Core/EwsGraphProxy.Core.csproj src/EwsGraphProxy.Core/
COPY src/EwsGraphProxy.Graph/EwsGraphProxy.Graph.csproj src/EwsGraphProxy.Graph/
COPY src/EwsGraphProxy.Soap/EwsGraphProxy.Soap.csproj src/EwsGraphProxy.Soap/
COPY src/EwsGraphProxy.Host/EwsGraphProxy.Host.csproj src/EwsGraphProxy.Host/
RUN dotnet restore src/EwsGraphProxy.Host/EwsGraphProxy.Host.csproj

# fetch-ews-schemas.ps1 writes the EWS WSDL/XSDs into src/EwsGraphProxy.Host/Schemas/
# before this build ever runs (see README step 5); they must exist on disk here,
# `dotnet publish` copies them into the image per the csproj's CopyToPublishDirectory.
COPY src src
RUN dotnet publish src/EwsGraphProxy.Host/EwsGraphProxy.Host.csproj \
    -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS runtime

# curl backs the HEALTHCHECK below; the base runtime image ships without it.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

# useradd/groupadd (package "passwd") are always present on Debian, unlike the
# adduser/addgroup wrapper scripts, which the aspnet runtime image doesn't ship.
RUN groupadd --gid 5678 ewsproxy \
    && useradd --uid 5678 --gid 5678 --shell /usr/sbin/nologin --no-create-home ewsproxy

WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir -p /app/data /app/logs && chown -R ewsproxy:ewsproxy /app

USER ewsproxy

# Non-privileged ports so the container never needs to run as root to bind them.
# Map host 443 -> container 8443 at the `docker run -p`/compose level.
# Kestrel needs a TLS cert before it will bind the HTTPS endpoint at all; mount one
# and point Tls__PfxPath/Tls__PfxPassword at it (see README "Docker" section).
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    Kestrel__Endpoints__Http__Url=http://0.0.0.0:8080 \
    Kestrel__Endpoints__Https__Url=https://0.0.0.0:8443 \
    Proxy__Persistence__ConnectionString="Data Source=/app/data/ewsproxy.db"

EXPOSE 8080 8443
VOLUME ["/app/data", "/app/logs"]

# Probes the plain-HTTP endpoint so the healthcheck itself never depends on the TLS
# cert being configured.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "EwsGraphProxy.Host.dll"]
