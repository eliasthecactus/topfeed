# Deploying TopFeed

The full guide is on the documentation site: <https://eliasthecactus.github.io/topfeed/install/installation>. This file is the reference for the files in this directory.

There are two images, both for `linux/amd64` and `linux/arm64`, both non-root (UID 1654), both serving HTTPS on 8443 and plain HTTP on 8080:

| Image | Contains | Compose file |
|---|---|---|
| `ghcr.io/eliasthecactus/topfeed` | The application; bring your own PostgreSQL | `docker-compose.yml` |
| `ghcr.io/eliasthecactus/topfeed-full` | The application and PostgreSQL 17 in one container, one volume `/data` | `docker-compose.full.yml` |

They are published by `.github/workflows/release.yml` when a version tag is pushed (tags `1.2.3`, `1.2`, `latest`; `1` from version 1.0). To build them yourself, in the repository root: `docker build -t topfeed:local .` and `docker build -t topfeed-full:local --target full .`, then set `TOPFEED_IMAGE`.

`docker-compose.yml` holds:

| Service | Image | Purpose |
|---|---|---|
| `db` | `postgres:17` | Database, named volume `db-data`, not published to the host |
| `topfeed` | `ghcr.io/eliasthecactus/topfeed` | Admin UI, ingest API, scheduler; HTTPS on host port 443, plain HTTP on `127.0.0.1:8080`, Data Protection keys in volume `dp-keys` |
| `backup` | `postgres:17` | Daily `pg_dump` plus a copy of the key ring, retention 14 days (`backup/backup.sh`) |
| `caddy` (profile `proxy`) | `caddy:2` | Optional reverse proxy with automatic public certificates |

The spec (sections 12 to 14) defines the security and rollout requirements this setup follows: single instance, non-root container, admin UI internal only, dry run until the pilot is complete.

## 1. Requirements

- Linux host (VM) with Docker Engine 24+ and the Compose plugin v2.24+ (`docker compose version`).
- 2 vCPU, 4 GB RAM, 20 GB disk for the database and 14 days of backups (5'000 devices).
- A DNS name for the service, e.g. `topfeed.example.ch`, and a TLS certificate from a certificate authority the devices trust. The application starts with a self-signed certificate; you replace it in the admin UI (section 4).
- Egress from the host only to the systems you connect: TOPdesk, `login.microsoftonline.com` and Graph (Intune, and Entra ID sign-in), the Falcon region host, Splashtop, the domain controllers on 636 (LDAPS), vCenter and the SMTP relay (spec 12.4). Nothing else: the image ships all files the server and the web UI need (no CDN, web fonts or update checks), so it runs in an air-gapped network.
- Network path from the managed devices to the ingest endpoint (VPN or published, spec 15.2 question 5).
- Optional: an Entra ID app registration as a second way to sign in (section 5).

## 2. First start

Compose stack with separate PostgreSQL:

```sh
git clone https://github.com/eliasthecactus/topfeed.git && cd topfeed/deploy
cp .env.example .env
chmod 600 .env
# Edit .env: POSTGRES_PASSWORD (openssl rand -hex 32) is the only mandatory value.
# Recommended: TOPFEED_IMAGE with a fixed version, Tls__Hostnames, Agent__PublicUrl.
docker compose up -d                    # app + db + backup
docker compose ps                       # topfeed and db must become "healthy"
curl -fsS http://127.0.0.1:8080/health/ready
```

All-in-one container:

```sh
docker compose -f docker-compose.full.yml up -d
```

What happens on start:

1. `db` starts; the app waits until `pg_isready` succeeds. In the all-in-one image the entrypoint (`full/entrypoint.sh`) creates the database cluster in `/data/postgres` on the first start and runs PostgreSQL on a unix socket inside the container.
2. The app applies all pending EF Core migrations (`DatabaseInitializer`, `Database.MigrateAsync()`) before it accepts requests. There is no separate migration step. `/health/ready` answers 503 while migrations are pending or the database is unreachable.
3. The app creates a self-signed HTTPS certificate if none is stored.
4. **No administrator exists yet.** Open `https://<host>/` within 5 minutes (`LocalAdmin__SetupWindowMinutes`) and choose the user name and password (at least 12 characters). The log shows the deadline. After it, the setup page refuses and the container must be restarted (`docker compose restart topfeed`) to open it again. Anyone who reaches the port in that time can claim the administrator, so do this on a trusted network right after the start.
5. The scheduler starts after `Scheduler__StartDelaySeconds`. While no TOPdesk integration is enabled, scheduled runs are skipped. Integrations are created and configured in the admin UI, all in dry run.

Then install a real certificate (section 4), create integrations and API keys, and leave dry run on.

Forgotten administrator password: start once with `LocalAdmin__Reset=true`, choose a new password in the setup form, remove the setting again.

Unattended installation: set `LocalAdmin__Password` (or `LocalAdmin__PasswordFile`) and the administrator is created at the first start, without step 4. Change the password after the first sign-in and remove the setting.

### Demo data without sign-in

For a local look only, set `ASPNETCORE_ENVIRONMENT=Development` and `Seed__Demo=true` in `.env`. Everyone is then an admin without a password, fake integrations are seeded, and built-in HTTPS is off (use `http://127.0.0.1:8080`). Never expose such an instance.

### The all-in-one image

- Volume `/data`: `/data/postgres`, `/data/keys`, `/data/backups`. A bind-mounted directory must be owned by UID 1654.
- PostgreSQL is not reachable from the network. There is no database password: only the container's own user can connect through the socket.
- If the application or PostgreSQL ends, the container exits and the restart policy acts.
- `shm_size: 256mb` and `stop_grace_period: 60s` are set in `docker-compose.full.yml`; with `docker run` use `--shm-size 256m --stop-timeout 60`.
- Backup: `docker compose -f docker-compose.full.yml exec topfeed topfeed-backup` writes a dump and the key ring to `/data/backups` and removes files older than `BACKUP_RETENTION_DAYS` (14). It is not scheduled: call it from cron on the host and copy the files away.
- Restore: offline, with the container stopped. Application and PostgreSQL run in the same container, so there is no way to stop only the application; never run `pg_restore --clean` against the running container. `topfeed-restore` (the script `full/restore.sh`, part of the image) runs in a one-off container of the same image on the same volume, starts PostgreSQL alone, restores the dump into a new database and only then puts it in place of the old one in a single transaction (a failed or interrupted restore leaves the old database as it was). It refuses to run while the TopFeed container is up.

  ```sh
  docker compose -f docker-compose.full.yml stop topfeed
  docker compose -f docker-compose.full.yml run --rm --no-deps \
    --entrypoint topfeed-restore topfeed topfeed-<timestamp>.dump
  docker compose -f docker-compose.full.yml start topfeed
  curl -fsS http://127.0.0.1:8080/health/ready
  ```

  File names are looked up as given, then in `/data/backups`. On the volume the dump came from the key ring is still in `/data/keys`, so the dump is all you give. With `docker run` instead of Compose: `docker stop topfeed`, then `docker run --rm -v <volume>:/data --entrypoint topfeed-restore <image> <dump>`, then `docker start topfeed`. An image built before the script was part of it does not have `topfeed-restore`: mount the script instead (`-v "$PWD/full/restore.sh:/restore.sh:ro" --entrypoint bash <image> /restore.sh <dump>`). Take a backup of the current state before you restore over it.

  Moving to a new volume needs the dump **and** the key ring archive of the same backup: without the key ring none of the stored secrets can be decrypted. A new volume has neither file, so mount the folder that holds them (readable for UID 1654) and give both paths:

  ```sh
  docker run --rm -v <new volume>:/data -v "$PWD/backups:/restore:ro" --entrypoint topfeed-restore <image> \
    /restore/topfeed-<timestamp>.dump /restore/dp-keys-<timestamp>.tar.gz
  ```

  The script creates the database cluster on the empty volume. It stops without changing anything when `/data/keys` has no key ring and no archive was given; `--without-keys` before the dump restores anyway (enter every secret again afterwards). Key files already in `/data/keys` are never deleted: with an archive they are moved to `/data/keys.before-restore-<timestamp>`. An archive without key files is refused.
- A later image with a newer PostgreSQL major version refuses to start on the old data directory. Take a backup with the previous image and restore into a fresh volume.

## 3. Configuration reference

All application settings are environment variables in `.env` (passed to the container with `env_file`). `:` in `appsettings.json` becomes `__`. Defaults are those of `src/TopFeed.Host/appsettings.json` and the code.

### Stack (Compose only)

| Variable | Default | Needed | Meaning |
|---|---|---|---|
| `TOPFEED_IMAGE` | `ghcr.io/eliasthecactus/topfeed:latest` | | Image; set a fixed version for upgrades and rollback |
| `TOPFEED_HTTPS_PORT` | `443` | | Host port for HTTPS; also passed to the app as `Tls__PublicPort` unless `TOPFEED_PUBLIC_HTTPS_PORT` is set. Move it off 443 when the Caddy profile is used |
| `TOPFEED_PUBLIC_HTTPS_PORT` | `TOPFEED_HTTPS_PORT` | with Caddy | HTTPS port users see (443 with Caddy); passed to the app as `Tls__PublicPort` |
| `TOPFEED_HTTPS_BIND` | `0.0.0.0` | | Host interface for the HTTPS port |
| `TOPFEED_BIND` | `127.0.0.1` | | Host interface for the plain HTTP port; keep it on localhost |
| `TOPFEED_HTTP_PORT` | `8080` | | Host port for plain HTTP (health checks, a proxy on the host) |
| `TOPFEED_SUBNET` | `172.30.50.0/24` | | Subnet of the Compose network; must match `ForwardedHeaders__KnownNetworks__0` when Caddy is used |
| `TZ` | `Europe/Zurich` | | Time zone of db and backup (backup schedule) |
| `POSTGRES_DB` / `POSTGRES_USER` | `topfeed` | | Database and role, created on first start of an empty volume |
| `POSTGRES_PASSWORD` | none | always | Database password; no `;`, write `$` as `$$` |
| `BACKUP_DIR` | `./backups` | | Host directory for dumps (bind mount); put it on a disk that is itself backed up |
| `BACKUP_TIME` | `02:30` | | Daily backup time (container time zone) |
| `BACKUP_RETENTION_DAYS` | `14` | | Dumps and key archives older than this are deleted |
| `TOPFEED_DOMAIN` | `localhost` | proxy | Public name Caddy serves and requests a certificate for |
| `ACME_EMAIL` | empty | proxy | Contact address for Let's Encrypt; used once the `email` block at the top of `caddy/Caddyfile` is uncommented |
| `PROXY_HTTP_PORT` / `PROXY_HTTPS_PORT` | `80` / `443` | proxy | Host ports of Caddy (ACME needs 80 or 443 reachable) |

### Application

| Key (env variable) | Default | When needed | Meaning |
|---|---|---|---|
| `ConnectionStrings__TopFeed` | set by Compose from `POSTGRES_*` | always | Npgsql connection string. Compose builds it; set it yourself only without Compose |
| `ASPNETCORE_ENVIRONMENT` | `Production` | always | `Development` makes every visitor an admin without sign-in and switches built-in HTTPS off (never in production) |
| `LocalAdmin__Enabled` | `true` | | Local administrator and first-start setup. `false` = Entra ID only (then `AzureAd__ClientId` is required) |
| `LocalAdmin__SetupWindowMinutes` | `5` | | Minutes after start in which the administrator can be created (1 to 60) |
| `LocalAdmin__Reset` | `false` | forgotten password | `true` removes the local administrator at start; remove the setting afterwards |
| `LocalAdmin__Password` | empty | unattended setup | Creates the administrator at start (at least 12 characters). Only while none exists; never replaces a changed password |
| `LocalAdmin__PasswordFile` | empty | unattended setup | File with the password (container secret), used when `LocalAdmin__Password` is empty |
| `LocalAdmin__Username` | `admin` | | User name for the administrator created from the configuration |
| `Tls__Enabled` | `true` outside Development | | Built-in HTTPS. `false` = plain HTTP only, behind your own TLS proxy |
| `Tls__HttpsPort` / `Tls__HttpPort` | `8443` / `8080` | | Listener ports inside the container |
| `Tls__PublicPort` | set by Compose from `TOPFEED_PUBLIC_HTTPS_PORT`, else `TOPFEED_HTTPS_PORT` | | HTTPS port clients use; target of the redirect from plain HTTP |
| `Tls__Hostnames` | empty | recommended | Names for the self-signed certificate, comma-separated |
| `AzureAd__Instance` | `https://login.microsoftonline.com/` | | Entra authority host |
| `AzureAd__TenantId` | empty | with Entra ID | Directory (tenant) ID |
| `AzureAd__ClientId` | empty | with Entra ID | Application (client) ID. Setting it adds Entra ID sign-in |
| `AzureAd__CallbackPath` | `/signin-oidc` | | Redirect path, must match the redirect URI in Entra |
| `AzureAd__SignedOutCallbackPath` | `/signout-callback-oidc` | | Post-logout redirect path |
| `AzureAd__ClientCredentials__0__SourceType` | none | with Entra ID | `ClientSecret`, or `StoreWithThumbprint` / `Path` for a certificate |
| `AzureAd__ClientCredentials__0__ClientSecret` | none | with `ClientSecret` | Client secret used to redeem the authorization code |
| `DataProtection__KeyDirectory` | `/keys` in the image | | Key ring directory (volume `dp-keys`) |
| `DataProtection__CertificatePath` | empty | recommended | PFX (PKCS#12) file with an RSA certificate and its key that encrypts the key ring at rest. Works with a self-signed certificate (section 7) |
| `DataProtection__CertificatePassword` | empty | | Password of that PFX file |
| `DataProtection__CertificatePasswordFile` | empty | | Path of a file with the password (container secret). Used when `DataProtection__CertificatePassword` is empty. A line break at the end is ignored |
| `DataProtection__CertificateThumbprint` | empty | alternative | Encrypts the key ring with this certificate from the certificate store; it must chain to a trusted CA. Not together with `DataProtection__CertificatePath` (section 7) |
| `ForwardedHeaders__Enabled` | `false` | behind a proxy | Honour `X-Forwarded-For/-Proto/-Host` |
| `ForwardedHeaders__KnownNetworks__N` | none | behind a proxy | CIDR ranges of trusted proxies (e.g. the Compose subnet) |
| `ForwardedHeaders__KnownProxies__N` | none | alternative | Single trusted proxy IPs |
| `Agent__PublicUrl` | empty | production | Base URL written into the agent scripts, e.g. `https://topfeed.example.ch`. Without it the address of the request is used, but only when its host name is known (`localhost`, the machine name, `Tls__Hostnames`, a name in the server certificate, an address on the Agent deployment page); otherwise the script carries no address and needs `-Server` / `--server` |
| `Scheduler__Enabled` | `true` | | Set `false` to stop scheduled runs (manual runs still work) |
| `Scheduler__IntervalMinutes` | `15` | | Tick of the scheduler; each integration additionally has its own interval |
| `Scheduler__StartDelaySeconds` | `10` | | Delay of the first run after start |
| `Ingest__PerAgentPerHour` | `10` | | Inventory reports per agent and hour. Counted per enrolled agent after its ID and secret were checked; the `X-Agent-Id` header alone opens no window |
| `Ingest__PerAddressPerHour` | `1000` | | Rate limit per client address on the ingest paths, before the credential is checked (holds requests without a valid credential) |
| `Seed__Demo` | `false` | | Seeds fake integrations in dry run when the integration table is empty |
| `Serilog__MinimumLevel__Default` | `Information` | | Log level; overrides via `Serilog__MinimumLevel__Override__<Namespace>` |
| `ASPNETCORE_HTTP_PORTS` | `8080` | | Listener port inside the container, only used when built-in HTTPS is off |

Everything else (integrations, credentials of the sources, TOPdesk mapping, dry run, alert channels, recipients, the HTTPS certificate, trusted certificate authorities, the administrator password) is configured in the admin UI and stored in the database; secrets there are encrypted with Data Protection.

## 4. TLS, certificates and reverse proxy

The container serves HTTPS itself on 8443 (host port `TOPFEED_HTTPS_PORT`, default 443). Plain HTTP on 8080 redirects to HTTPS, except `/health/*`.

**Certificate.** At the first start the app creates a self-signed certificate (RSA 2048, 397 days) and renews it 30 days before expiry. Browsers warn about it and **push agents refuse it** unless they are started with `--insecure` (Windows: `-Insecure`), which skips the check and is meant for tests only. Replace it on the admin UI page **Certificates** before the agent rollout:

- "Request a certificate" creates the key and a CSR; have it signed and upload the result, or
- "Upload a certificate": `.pfx`/`.p12` with password, or PEM/DER/`.p7b` certificate plus PEM key.

The change applies without a restart. Uploaded certificates are not renewed automatically. Certificate and key are stored in the database, encrypted with the key ring (section 7).

**Company certificate authorities.** If TOPdesk, vCenter, the domain controllers, the SMTP relay or a TLS-inspecting proxy use certificates from an internal PKI, upload the root certificate on the same page under "Trusted certificate authorities". Host names are still checked. This does not apply to the database connection and to `DataProtection__CertificateThumbprint`; those use the system store (`SSL_CERT_DIR`, see the commented lines in `docker-compose.yml`).

**Reverse proxy (optional).** Only needed for automatic public certificates or an existing proxy.

*Caddy (included):* set `TOPFEED_HTTPS_PORT=8443` (Caddy needs 443), `TOPFEED_HTTPS_BIND=127.0.0.1` (otherwise the app's own HTTPS port stays reachable from outside and bypasses Caddy and its access rules), `TOPFEED_PUBLIC_HTTPS_PORT=443` (the port users see), `TOPFEED_DOMAIN`, `ACME_EMAIL` (and uncomment the `email` block in `caddy/Caddyfile`), `ForwardedHeaders__Enabled=true` and `ForwardedHeaders__KnownNetworks__0=<TOPFEED_SUBNET>`, open 80 and 443, run `docker compose --profile proxy up -d`. Caddy obtains and renews the certificate itself and forwards to the app's plain HTTP port. For a name without public DNS use `tls internal` or your own certificate in `caddy/Caddyfile`. WebSockets (Blazor Server) work without extra configuration.

*Own proxy (nginx, Traefik, F5, ...):* forward to `127.0.0.1:${TOPFEED_HTTP_PORT}`, pass `X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, allow WebSocket upgrades on `/_blazor`, allow request bodies of 10 MB (`/api/v1/ingest/device`).

*Forwarded headers:* set `ForwardedHeaders__Enabled=true` and trust only the proxy (`KnownNetworks` or `KnownProxies`). Without this, the app sees `http` as scheme and redirects to HTTPS, the OpenID Connect redirect URI becomes `http://.../signin-oidc` and Entra rejects the sign-in (AADSTS50011), and the rate limit uses the proxy IP for all agents. A proxy on the Docker host reaches the container from the bridge gateway, so trust `TOPFEED_SUBNET` in both cases.

**Internal admin UI (spec 12.4):** if the ingest endpoint must be reachable from the internet, publish only `/api/v1/ingest/*`, `/api/v1/agent/*` and `/agent/*` there and keep the rest internal. `/api/v1/agent/*` is the registration (`enroll`), the check-in every 10 minutes (`checkin`) and the download of extensions (`extensions/<name>`); `/agent/*` are the agent scripts, which installed agents also fetch to update themselves. Without the check-in an agent reports only on its own interval and gets no update, no "Request data now" and no extensions. `caddy/Caddyfile` contains a commented example. In it, clients count as internal by their address, and the addresses of the Compose network (`TOPFEED_SUBNET`) are excluded on purpose: a connection Docker forwards itself (IPv6 to the IPv4-only Compose network, rootless Docker, Docker Desktop, a connection from the Docker host) reaches Caddy from the network's gateway, whoever the client is, and must not open the admin UI. Such clients get 403 there; give the Compose network IPv6 or reach the admin UI over IPv4 if that affects you.

## 5. Entra ID app registration (optional)

Entra ID is a second way to sign in next to the local administrator; the sign-in page then shows "Sign in with Microsoft". With `LocalAdmin__Enabled=false` it is the only way. **This path has not been tested against a real tenant**, and the sign-in code changed when the local administrator was added. Test it with an admin and a viewer account before you rely on it.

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

- Set `Agent__PublicUrl` to the URL the devices use (normally the public HTTPS name). The script endpoints write this URL into the downloaded script. Without it the address of the current request is used, but only when its host name is one the server is known under (`localhost`, the machine name, a name from `Tls__Hostnames`, a name in the server certificate, or the host of an address on the Agent deployment page). Under any other name the script carries no address and asks for `-Server` / `--server`; the commands on the Agent deployment page always pass it.
- Script download (anonymous, never contains a key): `GET /agent/windows` (PowerShell, also `/agent/topfeed-agent.ps1`), `GET /agent/unix` (bash for Linux/macOS, also `/agent/topfeed-agent.sh`).
- Agents register themselves (`POST /api/v1/agent/enroll`) and are approved under Agent approvals; an API key with scope `ingest` serves as enrollment key that approves at once (mass rollout). Rate limit `Ingest__EnrollPerAddressPerHour` (default 30) per address.
- Ingest: `POST /api/v1/ingest/device` with headers `X-Agent-Id` and `X-Agent-Secret`, JSON body, optional `Content-Encoding: gzip`, max. 10 MB decompressed, rate limit `Ingest__PerAgentPerHour` per agent. Answers `202 Accepted`; processing happens in the next sync run.
- The Agent deployment page shows ready-made one-liners. An enrollment key is passed as an environment variable or argument, never in the URL.
- Every device has its own credential (agent ID and secret, revocable per device). Device certificates (mTLS) are planned for phase 2 (spec 14).

## 7. Data Protection keys

Integration secrets (TOPdesk password, Graph certificate, Falcon secret, ...) and the private key of the HTTPS certificate are encrypted in the database with ASP.NET Core Data Protection. The key ring lives in the volume `dp-keys` (`/keys` in the container; `/data/keys` in the all-in-one image).

- **Losing the key ring means losing all stored secrets**: the database restores fine, but every integration secret must be entered again and the HTTPS certificate must be installed again (the app starts with a new self-signed one). The backup job therefore archives `/keys` next to each dump.
- Without a certificate the key XML files are stored unencrypted. Anyone with access to the volume or the backup directory can decrypt the secrets in the database. In production, protect the keys with a certificate:
  The simple way is a PFX file, which also works with a self-signed certificate: mount it into the container and set `DataProtection__CertificatePath` and `DataProtection__CertificatePasswordFile` (or `DataProtection__CertificatePassword`). See "Encrypting the key ring" in `docs/deployment.md`. The other way is a certificate from the certificate store (`DataProtection__CertificateThumbprint`, not together with `DataProtection__CertificatePath`):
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
  bash -c 'mkdir -p /keys/before-restore && (mv /keys/*.xml /keys/before-restore/ 2>/dev/null || true) && tar -xzf /restore/dp-keys-<timestamp>.tar.gz -C /keys && chown -R 1654:1654 /keys && chmod 700 /keys'
docker compose start topfeed
```

`restore.sh` restores the dump into a new database (`pg_restore --no-owner --exit-on-error`) and only then puts it in place of the target, in one transaction: a failed restore leaves the target as it was. It stops without changing anything while TopFeed is still connected to the target. After a restore the app applies any migrations newer than the dump at start.

## 9. Upgrade and rollback

Migrations run automatically when the new version starts. When there are any, TopFeed first saves the database as `topfeed-<timestamp>-before-upgrade.dump` in the volume `upgrade-backups` (`/upgrade-backups` in the `backup` container, `/data/backups` in the all-in-one image) and keeps the three newest. If that fails, the upgrade does not start and the database stays as it is. The backup below is still worth making: it also contains the key ring and lies in `BACKUP_DIR`. EF Core migrations are forward-only in this setup, so **the rollback path is: previous image + database restore from the backup taken right before the upgrade**.

```sh
cd deploy
docker compose run --rm backup once                      # 1. fresh backup (note the file name)
# 2. in .env: TOPFEED_IMAGE=ghcr.io/eliasthecactus/topfeed:<new version> (note the old one)
docker compose pull topfeed                              # 3. new image
docker compose up -d topfeed                             # 4. start; migrations are applied
docker compose logs -f topfeed                           #    watch "Applying migration ..." and errors
curl -fsS http://127.0.0.1:8080/health/ready             # 5. must be {"status":"Healthy"}
```

Always run a fixed version in `TOPFEED_IMAGE`, not `latest`, so the previous version is known.

**Rollback:**

```sh
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<pre-upgrade timestamp>.dump
# or the one TopFeed made: /upgrade-backups/topfeed-<timestamp>-before-upgrade.dump
# in .env: TOPFEED_IMAGE back to the previous version
docker compose up -d topfeed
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

Alert on: `/health/ready` not 200 for 5 minutes; `/api/v1/health` status not `Healthy` for 1 hour; `ingestBacklog` growing; no new file in `BACKUP_DIR` for 26 hours; TOPdesk application password, the HTTPS certificate if it was uploaded (it is not renewed automatically) and, if used, the Entra client secret expiry. Logs go to stdout (Serilog), read them with `docker compose logs topfeed` or ship them with the Docker logging driver of your choice.

## 11. Production checklist

- [ ] `.env` filled, `chmod 600`, not in git; `POSTGRES_PASSWORD` random; `ASPNETCORE_ENVIRONMENT=Production`; `Seed__Demo=false`.
- [ ] Local administrator created right after the first start, with a long password stored in the vault.
- [ ] HTTPS certificate from a certificate authority the devices trust installed on the Certificates page; its expiry is in your calendar or monitoring.
- [ ] Company certificate authority uploaded if internal systems need it; every integration's "Test connection" succeeds.
- [ ] If Entra ID is used: app registration with both app roles, groups assigned, *Assignment required* on, Conditional Access; sign-in tested with an admin and a viewer account (viewer cannot change settings).
- [ ] If a reverse proxy is used: `ForwardedHeaders__Enabled=true` with only the proxy trusted; sign-in redirect uses `https`.
- [ ] Admin UI reachable only internally; only `/api/v1/ingest/*`, `/api/v1/agent/*` and `/agent/*` published if agents come from outside.
- [ ] `Agent__PublicUrl` set and `/agent/windows` shows that URL in the script.
- [ ] Data Protection key ring protected by certificate; PFX stored in the vault.
- [ ] Backup service running; first manual backup done; **restore tested** into a scratch database; `BACKUP_DIR` copied off-host.
- [ ] Monitoring on `/health/ready` and `/api/v1/health` with a monitoring key; backup freshness monitored.
- [ ] Egress allowed only to the connected systems (spec 12.4); no general internet access needed. Source credentials least privilege per spec 12.2 (read-only, TOPdesk dedicated operator).
- [ ] **Global dry run stays on** and every integration stays in dry run until the phase 0 exit criterion is met (matching samples labelled, blocklists tuned, planned actions reviewed on the Dry run page). Switch to live per integration and write type only in phase 1 (spec 14).
- [ ] M0 spike items confirmed (assumed APIs marked `Unverified` in the code, spec 15.2).
- [ ] Only one app container runs; host patching and Docker image updates (`docker compose pull db backup caddy`) scheduled.
