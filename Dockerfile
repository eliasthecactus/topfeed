# syntax=docker/dockerfile:1
# TopFeed images. Build context: repository root (the host embeds the agent scripts and docs/).
#
#   docker build -t topfeed:local .                       standard image: the app, bring your own PostgreSQL
#   docker build -t topfeed-full:local --target full .    all-in-one image: the app and PostgreSQL in one container
#   docker build -t topfeed-proxy:local --target proxy .  integration proxy for a network TopFeed does not reach, no database
#
# Published by .github/workflows/release.yml as ghcr.io/<owner>/topfeed, topfeed-full and topfeed-proxy.

ARG DOTNET_VERSION=10.0

# ---------- build ----------
# Runs on the build machine's architecture and cross-compiles, so multi-arch builds do not compile under emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS source
ARG TARGETARCH
ARG VERSION=0.0.0-dev
WORKDIR /src

# Restore layer: only project files and shared build props, so code changes do not invalidate the package cache.
COPY Directory.Build.props ./
COPY src/TopFeed.Core/TopFeed.Core.csproj src/TopFeed.Core/
COPY src/TopFeed.Sources/TopFeed.Sources.csproj src/TopFeed.Sources/
COPY src/TopFeed.Web/TopFeed.Web.csproj src/TopFeed.Web/
COPY src/TopFeed.Infrastructure/TopFeed.Infrastructure.csproj src/TopFeed.Infrastructure/
COPY src/TopFeed.Host/TopFeed.Host.csproj src/TopFeed.Host/
COPY src/TopFeed.Proxy/TopFeed.Proxy.csproj src/TopFeed.Proxy/
RUN --mount=type=cache,id=topfeed-nuget,target=/root/.nuget/packages \
    dotnet restore src/TopFeed.Host/TopFeed.Host.csproj -a "$TARGETARCH" \
    && dotnet restore src/TopFeed.Proxy/TopFeed.Proxy.csproj -a "$TARGETARCH"

COPY src/ src/

FROM source AS build-proxy
RUN --mount=type=cache,id=topfeed-nuget,target=/root/.nuget/packages \
    dotnet publish src/TopFeed.Proxy/TopFeed.Proxy.csproj -c Release --no-restore -a "$TARGETARCH" \
        -o /app/publish /p:UseAppHost=false /p:Version="${VERSION}"

FROM source AS build
COPY agent/ agent/
COPY docs/ docs/
RUN --mount=type=cache,id=topfeed-nuget,target=/root/.nuget/packages \
    dotnet publish src/TopFeed.Host/TopFeed.Host.csproj -c Release --no-restore -a "$TARGETARCH" \
        -o /app/publish /p:UseAppHost=false /p:Version="${VERSION}"

# ---------- common runtime base ----------
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS base
WORKDIR /app

# The app listens on 8443 (HTTPS, certificate managed in the admin UI) and 8080 (HTTP: health checks, reverse proxy).
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true

# tini: init process as PID 1 (signal forwarding, zombie reaping, clean exit on a fatal startup error).
# libgssapi-krb5-2: Npgsql probes GSSAPI on connect (logs "Cannot load library libgssapi_krb5.so.2" without it)
#   and Kerberos authentication needs it.
RUN apt-get update \
    && apt-get install -y --no-install-recommends tini libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*

EXPOSE 8080 8443

# No curl in the base image: a plain HTTP/1.0 request over bash /dev/tcp.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health/live HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -n1 <&3 | grep -q ' 200 '"]

# ---------- all-in-one image: app + PostgreSQL ----------
FROM base AS full
ARG PG_MAJOR=17
ENV PG_MAJOR=${PG_MAJOR} \
    PATH=/usr/lib/postgresql/${PG_MAJOR}/bin:$PATH \
    TOPFEED_DATA=/data \
    ConnectionStrings__TopFeed="Host=/var/run/topfeed;Database=topfeed;Username=app"

# PostgreSQL from the PostgreSQL project's apt repository. No default cluster: the entrypoint creates it in /data.
# Everything (database files, key ring) lives in the one volume /data, owned by the non-root app user.
RUN apt-get update \
    && apt-get install -y --no-install-recommends postgresql-common ca-certificates \
    && sed -ri 's/^#?create_main_cluster.*/create_main_cluster = false/' /etc/postgresql-common/createcluster.conf \
    && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y \
    && apt-get install -y --no-install-recommends "postgresql-${PG_MAJOR}" \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data /var/run/topfeed \
    && chown "$APP_UID":"$APP_UID" /data /var/run/topfeed && chmod 700 /data /var/run/topfeed
VOLUME ["/data"]

COPY --chmod=755 deploy/full/entrypoint.sh /usr/local/bin/topfeed-full
COPY --chmod=755 deploy/full/backup.sh /usr/local/bin/topfeed-backup
COPY --chmod=755 deploy/full/restore.sh /usr/local/bin/topfeed-restore
COPY --from=build --chown=root:root /app/publish ./

USER $APP_UID
STOPSIGNAL SIGTERM
ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/topfeed-full"]

# ---------- integration proxy ----------
FROM base AS proxy
ENV Data__Directory=/data

# Settings, encrypted credentials, certificate and key ring. The inventory it reads is never written to disk.
RUN mkdir -p /data && chown "$APP_UID":"$APP_UID" /data && chmod 700 /data
VOLUME ["/data"]

COPY --from=build-proxy --chown=root:root /app/publish ./

USER $APP_UID
ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "TopFeed.Proxy.dll"]

# ---------- standard image: app only (default target) ----------
FROM base AS runtime
ARG PG_MAJOR=17
ENV DataProtection__KeyDirectory=/keys \
    PATH=/usr/lib/postgresql/${PG_MAJOR}/bin:$PATH

# pg_dump for the backup before a database upgrade (Backup__Directory). It must not be older than the server.
RUN apt-get update \
    && apt-get install -y --no-install-recommends postgresql-common ca-certificates \
    && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y \
    && apt-get install -y --no-install-recommends "postgresql-client-${PG_MAJOR}" \
    && rm -rf /var/lib/apt/lists/*

# Data Protection key ring lives outside the image. The directory is owned by the non-root app user so a fresh
# named volume inherits the ownership.
# /backups is only used when Backup__Directory names it; it is here so a volume mounted there has the right owner.
RUN mkdir -p /keys /backups && chown "$APP_UID":"$APP_UID" /keys /backups && chmod 700 /keys /backups
VOLUME ["/keys"]

COPY --from=build --chown=root:root /app/publish ./

USER $APP_UID
ENTRYPOINT ["/usr/bin/tini", "--", "dotnet", "TopFeed.Host.dll"]
