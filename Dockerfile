# syntax=docker/dockerfile:1
# TopFeed host image. Build context: repository root (the host embeds ../../agent/*.ps1|*.sh).
#   docker build -t topfeed:local .

ARG DOTNET_VERSION=10.0

# ---------- build ----------
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src

# Restore layer: only project files and shared build props, so code changes do not invalidate the package cache.
COPY Directory.Build.props ./
COPY src/TopFeed.Core/TopFeed.Core.csproj src/TopFeed.Core/
COPY src/TopFeed.Infrastructure/TopFeed.Infrastructure.csproj src/TopFeed.Infrastructure/
COPY src/TopFeed.Host/TopFeed.Host.csproj src/TopFeed.Host/
RUN --mount=type=cache,id=topfeed-nuget,target=/root/.nuget/packages \
    dotnet restore src/TopFeed.Host/TopFeed.Host.csproj

COPY src/ src/
COPY agent/ agent/
RUN --mount=type=cache,id=topfeed-nuget,target=/root/.nuget/packages \
    dotnet publish src/TopFeed.Host/TopFeed.Host.csproj -c Release --no-restore \
        -o /app/publish /p:UseAppHost=false

# ---------- runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DataProtection__KeyDirectory=/keys

# tini: init process as PID 1. Without it a fatal startup error (e.g. missing AzureAd:ClientId) makes dotnet
#   abort(); PID 1 ignores the SIGABRT and the process spins at 100 % CPU instead of exiting.
# libgssapi-krb5-2: Npgsql probes GSSAPI on connect (logs "Cannot load library libgssapi_krb5.so.2" without it)
#   and Kerberos authentication needs it.
# Data Protection key ring lives outside the image. The directory is owned by the non-root app user so a fresh
# named volume inherits the ownership.
RUN apt-get update \
    && apt-get install -y --no-install-recommends tini libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /keys && chown "$APP_UID":"$APP_UID" /keys && chmod 700 /keys
VOLUME ["/keys"]

COPY --from=build --chown=root:root /app/publish ./

USER $APP_UID
EXPOSE 8080

# No curl in the base image: a plain HTTP/1.0 request over bash /dev/tcp.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health/live HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -n1 <&3 | grep -q ' 200 '"]

ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "TopFeed.Host.dll"]
