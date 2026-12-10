# Deploying TopFeed

TopFeed runs as a single container (ASP.NET Core, .NET 10) next to a PostgreSQL 17 database. This directory holds a Docker Compose stack with:

| Service | Image | Purpose |
|---|---|---|
| `db` | `postgres:17` | Database, named volume `db-data`, not published to the host |
| `topfeed` | built from `../Dockerfile` | Admin UI, ingest API, scheduler; listens on 8080 (HTTP), Data Protection keys in volume `dp-keys` |
| `backup` | `postgres:17` | Daily `pg_dump` plus a copy of the key ring, retention 14 days (`backup/backup.sh`) |
| `caddy` (profile `proxy`) | `caddy:2` | Optional TLS reverse proxy with automatic certificates |

The spec (sections 12 to 14) defines the security and rollout requirements this setup follows: single instance, non-root container, admin UI internal only, dry run until the pilot is complete.

## 1. Requirements

- Linux host (VM) with Docker Engine 24+ and the Compose plugin v2.24+ (`docker compose version`).
- 2 vCPU, 4 GB RAM, 20 GB disk for the database and 14 days of backups (5'000 devices).
- A DNS name for the service, e.g. `topfeed.example.ch`, and a TLS certificate: either Caddy (automatic, ACME) or your existing reverse proxy.
- Egress from the host to TOPdesk, `login.microsoftonline.com` and Graph, the Falcon region host, Splashtop, the domain controllers on 636 (LDAPS), vCenter and the SMTP relay (spec 12.4).
- An Entra ID app registration for sign-in (section 5).
- Network path from the managed devices to the ingest endpoint (VPN or published through the reverse proxy, spec 15.2 question 5).

## 2. First start

```sh
git clone <repo> topfeed && cd topfeed/deploy
cp .env.example .env
chmod 600 .env
# Edit .env: POSTGRES_PASSWORD (openssl rand -hex 32), AzureAd__*, Agent__PublicUrl, TOPFEED_DOMAIN ...
docker compose build
docker compose up -d                    # app + db + backup
docker compose --profile proxy up -d    # additionally Caddy with TLS on 80/443
docker compose ps                       # topfeed and db must become "healthy"
curl -fsS http://127.0.0.1:8080/health/ready
```

What happens on start:

1. `db` starts; the app waits until `pg_isready` succeeds.
2. The app applies all pending EF Core migrations (`DatabaseInitializer`, `Database.MigrateAsync()`) before it accepts requests. There is no separate migration step. `/health/ready` answers 503 while migrations are pending or the database is unreachable.
3. The scheduler starts its first run after `Scheduler__StartDelaySeconds`. Integrations are created and configured in the admin UI, all in dry run.
4. In Production the app refuses to start without `AzureAd__ClientId` (log: `AzureAd:ClientId must be configured outside the Development environment`, exit code 134, Docker restarts it in a loop). This is intended: there is no anonymous admin outside Development.

Then sign in at `https://<domain>/` with an account that has the `TopFeed.Admin` role, create integrations, API keys (ingest and monitoring) and leave dry run on.

### Trying it without Entra ID

For a local smoke test only, set `ASPNETCORE_ENVIRONMENT=Development` and `Seed__Demo=true` in `.env` and leave `AzureAd__ClientId` empty. Everyone is then signed in as local admin and fake integrations are seeded. Never expose such an instance.

## 3. Configuration reference

All application settings are environment variables in `.env` (passed to the container with `env_file`). `:` in `appsettings.json` becomes `__`. Defaults are those of `src/TopFeed.Host/appsettings.json` and the code.

### Stack (Compose only)

| Variable | Default | Needed | Meaning |
|---|---|---|---|
| `TOPFEED_IMAGE` | `topfeed:local` | always | Image tag built by `docker compose build` (set a version tag for upgrades and rollback) |
| `TOPFEED_BIND` | `127.0.0.1` | | Host interface for the app port; keep it on localhost when a proxy runs on the host |
| `TOPFEED_HTTP_PORT` | `8080` | | Host port for the app (plain HTTP) |
| `TOPFEED_SUBNET` | `172.30.50.0/24` | | Subnet of the Compose network; must match `ForwardedHeaders__KnownNetworks__0` when Caddy is used |
| `TZ` | `Europe/Zurich` | | Time zone of db and backup (backup schedule) |
| `POSTGRES_DB` / `POSTGRES_USER` | `topfeed` | | Database and role, created on first start of an empty volume |
| `POSTGRES_PASSWORD` | none | always | Database password; no `;`, write `$` as `$$` |
| `BACKUP_DIR` | `./backups` | | Host directory for dumps (bind mount); put it on a disk that is itself backed up |
| `BACKUP_TIME` | `02:30` | | Daily backup time (container time zone) |
| `BACKUP_RETENTION_DAYS` | `14` | | Dumps and key archives older than this are deleted |
| `TOPFEED_DOMAIN` | `localhost` | proxy | Public name Caddy serves and requests a certificate for |
| `ACME_EMAIL` | empty | proxy | Contact address for Let's Encrypt |
| `PROXY_HTTP_PORT` / `PROXY_HTTPS_PORT` | `80` / `443` | proxy | Host ports of Caddy (ACME needs 80 or 443 reachable) |

### Application

| Key (env variable) | Default | When needed | Meaning |
|---|---|---|---|
| `ConnectionStrings__TopFeed` | set by Compose from `POSTGRES_*` | always | Npgsql connection string. Compose builds it; set it yourself only without Compose |
| `ASPNETCORE_ENVIRONMENT` | `Production` | always | `Development` enables the local admin without sign-in (never in production) |
| `AzureAd__Instance` | `https://login.microsoftonline.com/` | | Entra authority host |
| `AzureAd__TenantId` | empty | production | Directory (tenant) ID |
| `AzureAd__ClientId` | empty | production | Application (client) ID. If empty, the app only starts in Development |
| `AzureAd__CallbackPath` | `/signin-oidc` | | Redirect path, must match the redirect URI in Entra |
| `AzureAd__SignedOutCallbackPath` | `/signout-callback-oidc` | | Post-logout redirect path |
| `AzureAd__ClientCredentials__0__SourceType` | none | production | `ClientSecret`, or `StoreWithThumbprint` / `Path` for a certificate |
| `AzureAd__ClientCredentials__0__ClientSecret` | none | with `ClientSecret` | Client secret used to redeem the authorization code |
| `DataProtection__KeyDirectory` | `/keys` in the image | | Key ring directory (volume `dp-keys`) |
| `DataProtection__CertificateThumbprint` | empty | recommended | Encrypts the key ring with this certificate (section 7) |
| `ForwardedHeaders__Enabled` | `false` (code), `true` in `.env.example` | behind a proxy | Honour `X-Forwarded-For/-Proto/-Host` |
| `ForwardedHeaders__KnownNetworks__N` | none | behind a proxy | CIDR ranges of trusted proxies (e.g. the Compose subnet) |
| `ForwardedHeaders__KnownProxies__N` | none | alternative | Single trusted proxy IPs |
| `Agent__PublicUrl` | request URL | production | Base URL written into the agent scripts, e.g. `https://topfeed.example.ch` |
| `Scheduler__Enabled` | `true` | | Set `false` to stop scheduled runs (manual runs still work) |
| `Scheduler__IntervalMinutes` | `15` | | Tick of the scheduler; each integration additionally has its own interval |
| `Scheduler__StartDelaySeconds` | `10` | | Delay of the first run after start |
| `Ingest__PerAgentPerHour` | `10` | | Rate limit per agent (header `X-Agent-Id`, otherwise client IP) |
| `Seed__Demo` | `false` | | Seeds fake integrations in dry run when the integration table is empty |
| `Serilog__MinimumLevel__Default` | `Information` | | Log level; overrides via `Serilog__MinimumLevel__Override__<Namespace>` |
| `ASPNETCORE_HTTP_PORTS` | `8080` | | Listener port inside the container |

Everything else (integrations, credentials of the sources, TOPdesk mapping, dry run, alert channels, recipients) is configured in the admin UI and stored in the database; secrets there are encrypted with Data Protection.

## 4. TLS and reverse proxy

The container speaks plain HTTP on 8080. TLS terminates at a reverse proxy.

**Caddy (included):** set `TOPFEED_DOMAIN` and `ACME_EMAIL`, open 80 and 443, run `docker compose --profile proxy up -d`. Caddy obtains and renews the certificate itself. For a name without public DNS use `tls internal` or your own certificate in `caddy/Caddyfile`. WebSockets (Blazor Server) work without extra configuration.

**Own proxy (nginx, Traefik, F5, ...):** forward to `127.0.0.1:${TOPFEED_HTTP_PORT}`, pass `X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, allow WebSocket upgrades on `/_blazor`, allow request bodies of 10 MB (`/api/v1/ingest/device`).

**Forwarded headers:** set `ForwardedHeaders__Enabled=true` and trust only the proxy (`KnownNetworks` or `KnownProxies`). Without this, the app sees `http` as scheme, so the OpenID Connect redirect URI becomes `http://.../signin-oidc` and Entra rejects the sign-in (AADSTS50011), and the rate limit uses the proxy IP for all agents. A proxy on the Docker host reaches the container from the bridge gateway, so trust `TOPFEED_SUBNET` in both cases.

**Internal admin UI (spec 12.4):** if the ingest endpoint must be reachable from the internet, publish only `/api/v1/ingest/*`, `/api/v1/agent/enroll` and `/agent/*` there and keep the rest internal. `caddy/Caddyfile` contains a commented example.

## 5. Entra ID app registration

1. Entra admin center, **App registrations**, **New registration**. Name `TopFeed`, supported account types: *this organizational directory only*.
2. Redirect URI: platform **Web**, `https://topfeed.example.ch/signin-oidc`. Under **Authentication** add the front-channel logout URL `https://topfeed.example.ch/signout-oidc`. Implicit grant (access and ID tokens) stays off: the app uses the authorization code flow.
3. **Certificates & secrets**: create a client secret (or upload a certificate). Note the expiry date and monitor it.
4. **App roles**, create two roles, allowed member types *Users/Groups*. The **Value** must match exactly (`src/TopFeed.Host/Security/DevAuthHandler.cs`, class `Roles`):

   | Display name | Value | Access |
   |---|---|---|
   | TopFeed Admin | `TopFeed.Admin` | Everything: settings, integrations, dry run switch, API keys, manual runs |
   | TopFeed Viewer | `TopFeed.Viewer` | Read-only UI |

5. **Enterprise applications**, TopFeed, **Users and groups**, **Add user/group**: assign the admin group to `TopFeed.Admin` and the support group to `TopFeed.Viewer`. Group assignment needs Entra ID P1; otherwise assign users. Nested groups are not resolved.
6. **Enterprise applications**, TopFeed, **Properties**: *Assignment required* = Yes, so that users without a role cannot obtain a token at all.
7. Recommended: Conditional Access policy for this app (MFA, compliant device), spec 12.3.
8. Copy **Directory (tenant) ID** and **Application (client) ID** into `.env`:

   ```
   AzureAd__TenantId=<tenant id>
   AzureAd__ClientId=<client id>
   AzureAd__ClientCredentials__0__SourceType=ClientSecret
   AzureAd__ClientCredentials__0__ClientSecret=<secret>
   ```

   With a certificate instead of a secret: `AzureAd__ClientCredentials__0__SourceType=StoreWithThumbprint`, `__CertificateStorePath=CurrentUser/My`, `__CertificateThumbprint=<thumbprint>` and mount the store as in section 7.

No API permissions beyond the default `User.Read` (delegated) are needed for sign-in.

**How roles reach the authorization policies:** Entra puts assigned app roles into the `roles` claim of the ID token. Microsoft.Identity.Web 4.18 keeps `MapInboundClaims=true` on the OpenID Connect handler, so `roles` is mapped to `http://schemas.microsoft.com/ws/2008/06/identity/claims/role`, which is also the identity's role claim type. `RequireRole("TopFeed.Admin")` in `Program.cs` therefore works without extra mapping (checked by validating a token with a `roles` claim through the handler and options that `AddMicrosoftIdentityWebApp` configures: `IsInRole("TopFeed.Admin") == true`).

## 6. How agents reach the server

- Set `Agent__PublicUrl` to the URL the devices use (normally the public HTTPS name). The script endpoints write this URL into the downloaded script; without it the URL of the current request is used, which is wrong behind a proxy without forwarded headers.
- Script download (anonymous, never contains a key): `GET /agent/windows` (PowerShell, also `/agent/topfeed-agent.ps1`), `GET /agent/unix` (bash for Linux/macOS, also `/agent/topfeed-agent.sh`).
- Agents register themselves (`POST /api/v1/agent/enroll`) and are approved under Agent approvals; an API key with scope `ingest` serves as enrollment key that approves at once (mass rollout). Rate limit `Ingest__EnrollPerAddressPerHour` (default 30) per address.
- Ingest: `POST /api/v1/ingest/device` with headers `X-Agent-Id` and `X-Agent-Secret`, JSON body, optional `Content-Encoding: gzip`, max. 10 MB decompressed, rate limit `Ingest__PerAgentPerHour` per agent. Answers `202 Accepted`; processing happens in the next sync run.
- The Agent deployment page shows ready-made one-liners. An enrollment key is passed as an environment variable or argument, never in the URL.
- Every device has its own credential (agent ID and secret, revocable per device). Device certificates (mTLS) are planned for phase 2 (spec 14).

## 7. Data Protection keys

Integration secrets (TOPdesk password, Graph certificate, Falcon secret, ...) are encrypted in the database with ASP.NET Core Data Protection. The key ring lives in the volume `dp-keys` (`/keys` in the container).

- **Losing the key ring means losing all stored secrets**: the database restores fine, but every integration secret must be entered again. The backup job therefore archives `/keys` next to each dump.
- Without a certificate the key XML files are stored unencrypted. Anyone with access to the volume or the backup directory can decrypt the secrets in the database. In production, protect the keys with a certificate:
  1. Issue a certificate for key encryption from your internal PKI (RSA 3072+, key usage *Key Encipherment*, private key exportable) and export it as PFX **without** password. **A self-signed certificate does not work**: `ProtectKeysWithCertificate(thumbprint)` only finds certificates whose chain validates (`validOnly: true`), and the app then refuses to start with `A certificate with the thumbprint '...' could not be found`.
  2. On Linux the `CurrentUser\My` store of .NET is a directory of `<THUMBPRINT>.pfx` files. Put the file at `deploy/certs/x509stores-my/<THUMBPRINT>.pfx` (upper-case SHA-1 thumbprint: `openssl x509 -in cert.pem -noout -fingerprint -sha1 | cut -d= -f2 | tr -d :`). Directory mode 700, file mode 600, both owned by UID 1654 (`app` in the image).
  3. Put the issuing root (and intermediate) CA certificates as PEM into `deploy/certs/ca/` so the chain validates inside the container.
  4. Uncomment the two certificate volumes and the `SSL_CERT_DIR` line of the `topfeed` service in `docker-compose.yml` and set `DataProtection__CertificateThumbprint=<THUMBPRINT>` in `.env`.
  5. Keys created from then on are encrypted (`<encryptedSecret>` in the key XML instead of `<value>`). Existing unencrypted keys stay readable; they are replaced at their expiry (90 days). To encrypt from the start, configure the certificate before the first start. Keep a copy of the PFX in your password vault and renew it before it expires: backups of the key ring are useless without it, and an expired certificate fails the chain check at start.
- Restrict access to `BACKUP_DIR` (the archives contain the key ring) and copy backups off the host.

## 8. Backup and restore

The `backup` service runs `backup/backup.sh daemon`: every day at `BACKUP_TIME` it writes

- `BACKUP_DIR/topfeed-<yyyyMMdd-HHmmss>.dump` (`pg_dump --format=custom`, checked with `pg_restore --list`)
- `BACKUP_DIR/dp-keys-<yyyyMMdd-HHmmss>.tar.gz` (key ring)

and deletes files older than `BACKUP_RETENTION_DAYS`. Copy `BACKUP_DIR` to off-host storage (it is not replicated by this stack).

**Backup now** (e.g. before an upgrade):

```sh
docker compose run --rm backup once
ls -l backups/
```

**Test a restore** without touching the live database (do this after setup and periodically):

```sh
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump topfeed_restoretest
docker compose exec db psql -U topfeed -d topfeed_restoretest -c 'select count(*) from devices'
docker compose exec db dropdb -U topfeed topfeed_restoretest
```

**Restore the live database:**

```sh
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump
docker compose start topfeed
curl -fsS http://127.0.0.1:8080/health/ready
```

Only if the key ring was lost as well (new host, deleted volume), restore it into the `dp-keys` volume with a throwaway container (the volume name is `<project>_dp-keys`, `topfeed_dp-keys` by default):

```sh
docker compose stop topfeed
docker run --rm -v topfeed_dp-keys:/keys -v "$PWD/backups:/restore:ro" postgres:17 \
  bash -c 'rm -f /keys/*.xml && tar -xzf /restore/dp-keys-<timestamp>.tar.gz -C /keys && chown -R 1654:1654 /keys && chmod 700 /keys'
docker compose start topfeed
```

`restore.sh` drops and recreates the target database, then runs `pg_restore --no-owner --exit-on-error`. After a restore the app applies any migrations newer than the dump at start.

## 9. Upgrade and rollback

Migrations run automatically when the new version starts. EF Core migrations are forward-only in this setup, so **the rollback path is: previous image + database restore from the backup taken right before the upgrade**.

```sh
cd topfeed && git fetch && git checkout <release tag>
cd deploy
docker compose run --rm backup once                      # 1. fresh backup (note the file name)
docker tag topfeed:local topfeed:previous          # 2. keep the running image
docker compose build topfeed                          # 3. new image
docker compose up -d topfeed                          # 4. start; migrations are applied
docker compose logs -f topfeed                        #    watch "Applying migration ..." and errors
curl -fsS http://127.0.0.1:8080/health/ready             # 5. must be {"status":"Healthy"}
```

Better: set `TOPFEED_IMAGE=topfeed:<version>` per release instead of re-using `local`.

**Rollback:**

```sh
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<pre-upgrade timestamp>.dump
TOPFEED_IMAGE=topfeed:previous docker compose up -d topfeed   # or set it in .env
```

Data that arrived between the upgrade and the rollback (agent payloads, runs) is lost; agents resend on their next schedule and pull sources are full snapshots (spec 12.5), so a later run catches up. An older image never starts against a newer schema without the restore: it would see unknown migrations and may fail.

Do not run two app containers at the same time (spec 12.5). The PostgreSQL advisory lock only protects the scheduler; two instances would still apply migrations concurrently during an upgrade.

PostgreSQL major upgrades (17 to 18): dump with `backup once`, start a new `db` volume with the new image, restore with `restore.sh`.

## 10. Monitoring

| Endpoint | Auth | Use |
|---|---|---|
| `GET /health/live` | none | Process alive. Used by the Docker `HEALTHCHECK` of the image |
| `GET /health/ready` | none | Database reachable and no pending migrations; 503 otherwise. Use for the load balancer / uptime check |
| `GET /api/v1/health` | none: only `{"status": ...}`; with `X-API-Key` of scope `monitoring`: details | Sync health: `Healthy`, `Degraded` (an enabled integration has not succeeded within twice its interval) or `Unhealthy` (an integration failed 3 times in a row). Details: last run, per integration last success, record count, errors, dry run flag; ingest backlog, dirty devices, open match candidates, open alerts |

Example for the monitoring system (create the key on the API keys page, scope `monitoring`):

```sh
curl -fsS -H "X-API-Key: tf_xxxxxxxx_..." https://topfeed.example.ch/api/v1/health
```

Alert on: `/health/ready` not 200 for 5 minutes; `/api/v1/health` status not `Healthy` for 1 hour; `ingestBacklog` growing; no new file in `BACKUP_DIR` for 26 hours; TOPdesk application password and Entra client secret expiry. Logs go to stdout (Serilog), read them with `docker compose logs topfeed` or ship them with the Docker logging driver of your choice.

## 11. Production checklist

- [ ] `.env` filled, `chmod 600`, not in git; `POSTGRES_PASSWORD` random; `ASPNETCORE_ENVIRONMENT=Production`; `Seed__Demo=false`.
- [ ] Entra app registration with both app roles, groups assigned, *Assignment required* on, Conditional Access; sign-in tested with an admin and a viewer account (viewer cannot change settings).
- [ ] TLS in place; `ForwardedHeaders__Enabled=true` with only the proxy trusted; sign-in redirect uses `https`.
- [ ] Admin UI reachable only internally; only `/api/v1/ingest/*`, `/api/v1/agent/enroll` and `/agent/*` published if agents come from outside.
- [ ] `Agent__PublicUrl` set and `/agent/windows` shows that URL in the script.
- [ ] Data Protection key ring protected by certificate; PFX stored in the vault.
- [ ] Backup service running; first manual backup done; **restore tested** into a scratch database; `BACKUP_DIR` copied off-host.
- [ ] Monitoring on `/health/ready` and `/api/v1/health` with a monitoring key; backup freshness monitored.
- [ ] Egress allow-list per spec 12.4; source credentials least privilege per spec 12.2 (read-only, TOPdesk dedicated operator).
- [ ] **Global dry run stays on** and every integration stays in dry run until the phase 0 exit criterion is met (matching samples labelled, blocklists tuned, planned actions reviewed on the Dry run page). Switch to live per integration and write type only in phase 1 (spec 14).
- [ ] M0 spike items confirmed (assumed APIs marked `Unverified` in the code, spec 15.2).
- [ ] Only one app container runs; host patching and Docker image updates (`docker compose pull db backup caddy`) scheduled.
