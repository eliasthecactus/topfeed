# Deployment

TopFeed ships as a Docker Compose stack in the `deploy/` folder of the repository.

!!! warning "Not yet operated in production"
    The stack and the procedures on this page come from `deploy/README.md` and the compose file. They have not been proven in long-running production use, and the Entra ID sign-in has not been exercised. See [Status and known limitations](status.md).

## The stack

```mermaid
flowchart LR
    U["Admins (browser)"] --> P
    AG["Push agents"] --> P
    P["Reverse proxy<br/>TLS (Caddy or your own)"] -->|"HTTP 8080"| APP["topfeed<br/>application"]
    APP --> DB[("db<br/>PostgreSQL 17")]
    APP --- K[("dp-keys volume<br/>key ring")]
    B["backup<br/>daily pg_dump"] --> DB
    B --- K
    B --> F["Backup folder on the host"]
    APP -->|"HTTPS / LDAPS"| EXT["TOPdesk, Graph, Falcon,<br/>Splashtop, vCenter, AD, SMTP"]
```

| Service | Image | Purpose | Data |
| --- | --- | --- | --- |
| `db` | `postgres:17` | Database | Volume `db-data` |
| `topfeed` | Built from the repository `Dockerfile` (default tag `topfeed:local`) | Application, plain HTTP on port 8080 | Volume `dp-keys` mounted at `/keys` |
| `backup` | `postgres:17` | Daily database dump and key ring archive | Host folder `BACKUP_DIR` |
| `caddy` | `caddy:2` | Optional TLS reverse proxy (compose profile `proxy`) | Volumes `caddy-data`, `caddy-config` |

The application container runs as a non-root user, applies database migrations at start and listens on plain HTTP. TLS is the job of the reverse proxy.

## Requirements

- Docker Engine 24 or later with Docker Compose v2.24 or later
- 2 vCPU, 4 GB RAM, 20 GB disk as a starting point
- Outbound HTTPS to TOPdesk and to the sources you use, LDAPS to your domain controllers, SMTP to your mail server
- A DNS name and a TLS certificate for the server
- An Entra ID tenant for sign-in

## First start

```bash
git clone <repo> topfeed && cd topfeed/deploy
cp .env.example .env
chmod 600 .env
```

Edit `.env`. At least:

| Variable | Value |
| --- | --- |
| `POSTGRES_PASSWORD` | A long random value, for example from `openssl rand -hex 32`. No `;`. Write a literal `$` as `$$`. |
| `AzureAd__TenantId`, `AzureAd__ClientId`, `AzureAd__ClientCredentials__0__ClientSecret` | From your app registration, see below. |
| `TOPFEED_DOMAIN` | The DNS name, for example `topfeed.example.com`. |
| `Agent__PublicUrl` | The address the agents use, for example `https://topfeed.example.com`. |

Then build and start:

```bash
docker compose build
docker compose up -d
```

With the bundled Caddy proxy:

```bash
docker compose --profile proxy up -d
```

Check:

```bash
docker compose ps
curl -fsS http://127.0.0.1:8080/health/ready
```

!!! note "Entra ID is mandatory outside Development"
    In the Production environment the application refuses to start without `AzureAd__ClientId`. The log shows `AzureAd:ClientId must be configured outside the Development environment`.

### Smoke test without Entra ID

To look at the application with demo data before the app registration exists, set these in `.env` and start the stack:

```ini
ASPNETCORE_ENVIRONMENT=Development
Seed__Demo=true
```

In Development every visitor is signed in as a local admin. **Never expose such an instance to a network you do not control**, and switch back to `Production` and `Seed__Demo=false` afterwards.

## Entra ID sign-in

1. Create an **app registration** in Entra ID (single tenant).
2. Add the redirect URI `https://<domain>/signin-oidc` (platform Web).
3. Set the front-channel logout URL to `https://<domain>/signout-oidc`.
4. Create a client secret, or upload a certificate.
5. Under **App roles**, create two roles for users and groups with the values `TopFeed.Admin` and `TopFeed.Viewer`.
6. In the **enterprise application**, set "Assignment required" to yes and assign users or groups to the roles.

| Role | Rights |
| --- | --- |
| `TopFeed.Viewer` | Read everything in the admin UI. |
| `TopFeed.Admin` | Everything a viewer can, plus change settings, link and unlink records, approve agents, manage keys, start runs. |

Nested groups are not resolved for app role assignments. Assign the group that contains the users directly.

## Reverse proxy

The application port is bound to `127.0.0.1` by default. Put a TLS-terminating proxy in front of it.

**Bundled Caddy.** With the `proxy` profile, Caddy obtains a certificate for `TOPFEED_DOMAIN` automatically. Ports 80 and 443 must be reachable for the certificate challenge. For an internal name without public DNS, use `tls internal` in `deploy/caddy/Caddyfile` or your own certificate.

**Your own proxy.** It must:

- forward to `127.0.0.1:8080` (or the address and port you configured)
- pass `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`
- allow WebSockets on `/_blazor`
- allow request bodies of 10 MB

Tell the application which proxies to trust: `ForwardedHeaders__Enabled=true` and the proxy address in `ForwardedHeaders__KnownNetworks__0` or `ForwardedHeaders__KnownProxies__0`. With the bundled Caddy the network is the stack's own subnet (`TOPFEED_SUBNET`, `172.30.50.0/24`). Keep both values in sync.

### Publish only what agents need

If agents report from outside your network, publish only these paths to the outside and keep the admin UI internal:

- `/api/v1/ingest/*`
- `/api/v1/agent/enroll`
- `/agent/*`

The bundled `Caddyfile` contains a commented example that does exactly this.

## Encrypting the key ring

Passwords and tokens of integrations are stored encrypted in the database. The keys for that live in the key ring on the `dp-keys` volume. By default the key ring itself is stored unencrypted on that volume.

To encrypt it at rest, provide a certificate and set `DataProtection__CertificateThumbprint`:

1. Put the certificate as a PFX **without password** at `deploy/certs/x509stores-my/<THUMBPRINT>.pfx`.
2. Put the issuing CA certificates as PEM files into `deploy/certs/ca/`.
3. Make the files readable for UID 1654 (the application user in the container).
4. Uncomment the certificate volumes and `SSL_CERT_DIR` in `docker-compose.yml`.

A self-signed certificate does not work. The certificate must chain to a CA in `deploy/certs/ca/`.

## Backup

The `backup` service writes two files every day at `BACKUP_TIME` (02:30 by default, container time zone) into `BACKUP_DIR` (`./backups` by default):

| File | Content |
| --- | --- |
| `topfeed-<yyyyMMdd-HHmmss>.dump` | Database dump in `pg_dump` custom format |
| `dp-keys-<yyyyMMdd-HHmmss>.tar.gz` | The key ring |

Files older than `BACKUP_RETENTION_DAYS` (14) are deleted.

!!! danger "Back up both files together"
    Without the key ring, the encrypted secrets in a database dump cannot be decrypted. You would have to enter every integration password again. Copy `BACKUP_DIR` to another system, and protect it: whoever has both files has your integration credentials.

Run a backup now:

```bash
docker compose run --rm backup once
```

### Test a restore

Restore into a separate database, check, and drop it:

```bash
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump topfeed_restoretest
docker compose exec db psql -U topfeed -d topfeed_restoretest -c 'select count(*) from devices'
docker compose exec db dropdb -U topfeed topfeed_restoretest
```

### Restore the live database

The restore drops and recreates the target database. Stop the application first.

```bash
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump
docker compose start topfeed
```

### Restore the key ring

```bash
docker run --rm -v topfeed_dp-keys:/keys -v "$PWD/backups:/restore:ro" postgres:17 \
  bash -c 'rm -f /keys/*.xml && tar -xzf /restore/dp-keys-<timestamp>.tar.gz -C /keys && chown -R 1654:1654 /keys && chmod 700 /keys'
```

## Upgrade

```bash
git fetch && git checkout <release tag>
docker compose run --rm backup once
docker tag topfeed:local topfeed:previous
docker compose build topfeed
docker compose up -d topfeed
docker compose logs -f topfeed
curl -fsS http://127.0.0.1:8080/health/ready
```

Database migrations are applied when the new container starts.

**Rollback.** Migrations are not reversed automatically. To go back, start the previous image (`TOPFEED_IMAGE=topfeed:previous`) **and** restore the database backup you took before the upgrade.

!!! warning "One application container only"
    Never run two application containers against the same database, also not for a moment during an upgrade.

## Monitoring

| Check | Use |
| --- | --- |
| `GET /health/live` | Container liveness. Used by the image's own health check. |
| `GET /health/ready` | Database reachable and migrated. Use for the proxy or an uptime monitor. |
| `GET /api/v1/health` | Overall state of the integrations. With a monitoring key (header `X-API-Key`) it returns details. See [API reference](api.md#health). |

Logs go to the container's standard output (`docker compose logs topfeed`). Set `Serilog__MinimumLevel__Default=Debug` only for troubleshooting.

## After the first start

1. Sign in. The dashboard shows the "Dry run" pill.
2. **Integrations**: add TOPdesk first, then the sources. Use "Test connection".
3. **TOPdesk mapping**: choose the templates and map the fields.
4. **Notifications**: mail server and recipient groups.
5. Run a sync and review [Candidates and conflicts](matching.md#candidates-and-conflicts), Unknown devices and the planned changes.
6. Follow [Going live](dry-run.md#going-live).
