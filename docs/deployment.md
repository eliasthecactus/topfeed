# Deployment

TopFeed runs as a container. There are two images, and the `deploy/` folder of the repository has a compose file for each.

!!! warning "Not yet operated in production"
    The images and the procedures on this page were tested locally with Docker on one machine. They have not been proven in long-running production use. See [Status and known limitations](status.md).

## Which image

| Image | Contains | Use it when |
| --- | --- | --- |
| `ghcr.io/eliasthecactus/topfeed-full` | The application and PostgreSQL 17 in one container, one volume `/data` | You want one container and no separate database: small installations, trying it out |
| `ghcr.io/eliasthecactus/topfeed` | The application only | You run PostgreSQL yourself or use the compose stack with its scheduled backups |

Both images:

- run as a non-root user (UID 1654)
- serve HTTPS on port 8443 and plain HTTP on port 8080
- apply database migrations at start
- exist for `linux/amd64` and `linux/arm64`

**Tags.** A release `v1.2.3` publishes both images with the tags `1.2.3`, `1.2`, `1` and `latest`. Versions `0.x` get no major tag. A pre-release such as `v1.2.3-rc.1` only gets its exact version. Pin a full version in production so that upgrades are deliberate.

!!! note "Images are published with a release"
    The images are built and published by the release workflow when a version tag is pushed (see [Development](development.md#releases)). If no release exists yet, build them yourself: `docker build -t topfeed-full:local --target full .` and `docker build -t topfeed:local .` in the repository root.

## Requirements

- Docker Engine 24 or later. For the compose files, Docker Compose v2.24 or later.
- 2 vCPU, 4 GB RAM, 20 GB disk as a starting point
- Outbound HTTPS to TOPdesk and to the sources you use, LDAPS (636) or LDAP with StartTLS (389) to your domain controllers, SMTP to your mail server. With Entra ID sign-in, also HTTPS to `login.microsoftonline.com` (the server loads the sign-in metadata and keys from there).
- No other internet access. The image ships everything the server and the web UI need (no CDN, no web fonts, no update checks), so it runs in an air-gapped network once those connections are open.
- A DNS name for the server. A TLS certificate from a certificate authority your devices trust, before you roll out agents (see [Certificates](#certificates)).

## Quick start: one container

```bash
docker run -d --name topfeed --restart unless-stopped \
  -p 443:8443 -p 127.0.0.1:8080:8080 \
  -e Tls__PublicPort=443 \
  -e Tls__Hostnames=topfeed.example.com \
  -e Agent__PublicUrl=https://topfeed.example.com \
  -v topfeed-data:/data \
  --shm-size 256m --stop-timeout 60 \
  ghcr.io/eliasthecactus/topfeed-full:latest
```

Then open `https://topfeed.example.com/` **within 5 minutes** and choose the administrator password (see [First start](#first-start-the-administrator)).

The same with compose:

```bash
cd deploy
docker compose -f docker-compose.full.yml up -d
```

`docker-compose.full.yml` reads these optional variables from the environment or a `.env` file: `TOPFEED_IMAGE`, `TOPFEED_HTTPS_PORT` (443), `TOPFEED_HTTP_PORT` (8080), `TOPFEED_HOSTNAMES`, `TOPFEED_PUBLIC_URL`, `TZ`.

!!! warning "Host folder instead of a volume"
    If you mount a folder of the host at `/data` (for example `./data/topfeed:/data`), it must belong to UID 1654, the non-root user of the container. Otherwise the container stops with "/data is not writable for uid 1654".

    ```bash
    mkdir -p ./data/topfeed
    sudo chown -R 1654:1654 ./data/topfeed
    ```

    A named volume, as in the examples, needs no such step.

What the all-in-one container does:

- Everything that must survive is in `/data`: `/data/postgres` (database), `/data/keys` (key ring), `/data/backups`.
- PostgreSQL listens only on a unix socket inside the container. It is not reachable from the network.
- If either the application or PostgreSQL ends, the container exits, so the restart policy can act.
- Give PostgreSQL more shared memory than Docker's default of 64 MB (`--shm-size 256m`) and time to shut down cleanly (`--stop-timeout 60`).

Backup in the all-in-one container:

```bash
docker exec topfeed topfeed-backup
```

This writes `topfeed-<timestamp>.dump` and `dp-keys-<timestamp>.tar.gz` to `/data/backups` and deletes files older than `BACKUP_RETENTION_DAYS` (14). Nothing schedules it for you: call it from cron on the host, and copy the files to another system.

Restore in the all-in-one container: stop the container first. The application and PostgreSQL share it, so the database cannot be restored while it runs. The image contains the restore script as `topfeed-restore` (`deploy/full/restore.sh` in the repository). It runs in a one-off container of the same image on the same volume. It starts PostgreSQL alone, restores the dump into a new database and only then puts it in place of the old one in a single transaction, so a restore that fails or is interrupted leaves the old database as it was. It refuses to run while the TopFeed container is up.

```bash
docker stop topfeed
docker run --rm -v topfeed-data:/data --entrypoint topfeed-restore \
  ghcr.io/eliasthecactus/topfeed-full:latest topfeed-<timestamp>.dump
docker start topfeed
```

Use your volume and the image version the container runs. The dump is looked up as given, then in `/data/backups`. On the volume the dump came from, the key ring is still in `/data/keys` and the dump is all you give.

Move to a new volume: the dump alone is not enough. The secrets in it (integration credentials, the HTTPS private key) can only be read with the key ring from the same backup, and a new volume has neither file. Mount the folder with both backup files and give both:

```bash
docker run --rm -v topfeed-data-new:/data -v "$PWD/backups:/restore:ro" --entrypoint topfeed-restore \
  ghcr.io/eliasthecactus/topfeed-full:latest \
  /restore/topfeed-<timestamp>.dump /restore/dp-keys-<timestamp>.tar.gz
```

The script creates the database first on an empty volume. Then start the container with the new volume. The backup files must be readable for UID 1654 (`chmod a+r`).

- Without a key ring in `/data/keys` and without a key ring archive the script stops and changes nothing. `--without-keys` before the dump restores anyway; every stored secret must then be entered again and the HTTPS certificate installed again.
- With a key ring archive, key files that are already in `/data/keys` are not deleted. They are moved to `/data/keys.before-restore-<timestamp>`; remove that folder once everything works. An archive without key files is refused.

!!! warning "PostgreSQL major versions"
    The data folder belongs to PostgreSQL 17. If a later image moves to a newer major version, it refuses to start on the old folder and tells you so. Then start the previous image, run `topfeed-backup`, and restore the dump into a fresh volume.

## Compose stack with separate PostgreSQL

```mermaid
flowchart LR
    U["Admins (browser)"] -->|"HTTPS 443"| APP
    AG["Push agents"] -->|"HTTPS 443"| APP["topfeed<br/>application"]
    APP --> DB[("db<br/>PostgreSQL 17")]
    APP --- K[("dp-keys volume<br/>key ring")]
    B["backup<br/>daily pg_dump"] --> DB
    B --- K
    B --> F["Backup folder on the host"]
    APP -->|"HTTPS / LDAPS"| EXT["TOPdesk, Graph, Falcon,<br/>Splashtop, vCenter, Azure, AD, SMTP"]
```

| Service | Image | Purpose | Data |
| --- | --- | --- | --- |
| `db` | `postgres:17` | Database, not published to the host | Volume `db-data` |
| `topfeed` | `ghcr.io/eliasthecactus/topfeed` | Application: HTTPS on host port 443, plain HTTP on `127.0.0.1:8080` | Volume `dp-keys` mounted at `/keys` |
| `backup` | `postgres:17` | Daily database dump and key ring archive | Host folder `BACKUP_DIR` |
| `caddy` | `caddy:2` | Optional reverse proxy (compose profile `proxy`) | Volumes `caddy-data`, `caddy-config` |

```bash
git clone https://github.com/eliasthecactus/topfeed.git && cd topfeed/deploy
cp .env.example .env
chmod 600 .env
```

Edit `.env`:

| Variable | Value |
| --- | --- |
| `POSTGRES_PASSWORD` | Required. A long random value, for example from `openssl rand -hex 32`. No `;`. Write a literal `$` as `$$`. |
| `TOPFEED_IMAGE` | Pin a version, for example `ghcr.io/eliasthecactus/topfeed:1.2.3`. |
| `Tls__Hostnames` | The DNS name, for the self-signed certificate. |
| `Agent__PublicUrl` | The address the agents use, for example `https://topfeed.example.com`. |

Only `POSTGRES_PASSWORD` is mandatory. Then start:

```bash
docker compose up -d
docker compose ps
curl -fsS http://127.0.0.1:8080/health/ready
```

To build the image from the source instead of pulling it, run `docker compose build` first.

## First start: the administrator

A fresh installation has no user. The first person who opens the address chooses the password of the local administrator.

1. Start the container.
2. Open `https://<server>/` within **5 minutes**. Every page leads to the setup form, which shows the time left.
3. Choose a user name (default `admin`) and a password of at least 12 characters. You are signed in right away.

If the 5 minutes pass without that, the setup page says so and no longer accepts a password. Restart the container (`docker restart topfeed`) to get a new 5 minutes. The log shows the deadline at start.

!!! danger "Start it on a network you trust"
    During the setup time, anyone who can reach the port can claim the administrator. Start a fresh installation on a trusted network and do the setup at once. The time limit exists so that a forgotten, never set up installation cannot be taken over later.

| Task | How |
| --- | --- |
| Change the password | Select your user name in the header, then "Change password". |
| Sign out | Same page. |
| Forgotten password | Start once with `LocalAdmin__Reset=true`. The account is removed and the setup form opens again. Remove the setting afterwards, or every start removes the account. |
| Other setup time | `LocalAdmin__SetupWindowMinutes` (1 to 60, default 5). |
| Create the administrator without a browser | Set `LocalAdmin__Password` (at least 12 characters), or `LocalAdmin__PasswordFile` with the path of a container secret, and optionally `LocalAdmin__Username` (default `admin`). The account is created at the first start and the setup page is not needed. The setting is ignored once an administrator exists. Change the password after the first sign-in and remove the setting. |

After 5 failed sign-ins in a row from one client address, sign-in from that address is locked for 5 minutes. Changing the password ends all sessions of the account, including your own: sign in again with the new password.

## Certificates

The application serves HTTPS itself. At the first start it creates a **self-signed certificate** and renews it by itself 30 days before it expires.

!!! warning "Replace the self-signed certificate before you roll out agents"
    Browsers show a warning for a self-signed certificate, and the push agents refuse the connection. For a test or as a stopgap the agents can skip the check (`-Insecure` / `--insecure`, see [Push agent](agent.md#untrusted-server-certificate)); the Agent deployment page adds the option to its commands while the certificate is self-signed. A device that skips the check cannot tell the real server from a false one. Install a certificate from a certificate authority your devices trust.

Everything is done on the **Certificates** page of the admin UI (Settings), without a restart:

| Way | Steps |
| --- | --- |
| Signing request | "Request a certificate" creates the private key and a CSR. Have the CSR signed by your certificate authority, then upload the issued certificate under "Upload a certificate" without a key. The private key never leaves TopFeed. |
| Existing certificate | "Upload a certificate": a `.pfx` or `.p12` file with its password, or the certificate as PEM, DER or `.p7b` (with the intermediate certificates if you have them) plus its private key as PEM. |
| Back to self-signed | "Self-signed certificate", optionally with other names. |

Good to know:

- An uploaded certificate is **not** renewed automatically. The page warns below 30 days and reports an expired certificate.
- The names in the self-signed certificate come from `Tls__Hostnames`, the host of `Agent__PublicUrl`, the machine name and `localhost`. In a container the machine name is the random container ID, so set `Tls__Hostnames`.
- The certificate and its private key are stored in the database, encrypted with the key ring. Keep and back up the key ring volume.
- Plain HTTP on port 8080 redirects to HTTPS, except `/health/*`. The redirect goes to the port in `Tls__PublicPort`. The compose files set it from `TOPFEED_PUBLIC_HTTPS_PORT`, or `TOPFEED_HTTPS_PORT` when that is not set.

### Certificate authorities for outbound connections

If TOPdesk, vCenter, a domain controller, the mail server or a TLS-inspecting proxy uses a certificate from a company certificate authority, the container does not know that authority: it does not see the certificate store of its host. Upload the root certificate under **Certificates > Trusted certificate authorities**. See [Security](security.md#trusted-certificate-authorities) for what this does and does not cover.

## Entra ID sign-in (optional)

Entra ID can be added as a second way to sign in. The sign-in page then shows "Sign in with Microsoft" below the local form.

!!! warning "Not tested"
    The Entra ID path has not been exercised against a real tenant. Verify sign-in, role assignment and sign-out in your environment.

1. Create an **app registration** in Entra ID (single tenant).
2. Add the redirect URI `https://<domain>/signin-oidc` (platform Web).
3. Set the front-channel logout URL to `https://<domain>/signout-oidc`.
4. Create a client secret, or upload a certificate.
5. Under **App roles**, create two roles for users and groups with the values `TopFeed.Admin` and `TopFeed.Viewer`.
6. In the **enterprise application**, set "Assignment required" to yes and assign users or groups to the roles.
7. Set `AzureAd__TenantId`, `AzureAd__ClientId` and the client credential in `.env` (the lines are commented out in `.env.example`) and restart.

| Role | Rights |
| --- | --- |
| `TopFeed.Viewer` | Read everything in the admin UI. |
| `TopFeed.Admin` | Everything a viewer can, plus change settings, link and unlink records, approve agents, manage keys, start runs. |

Nested groups are not resolved for app role assignments. Assign the group that contains the users directly.

To use Entra ID only, set `LocalAdmin__Enabled=false`. There is then no local administrator and no first-start setup, and the application does not start without `AzureAd__ClientId`.

### Looking at demo data

To look at the application with demo data, set these and start:

```ini
ASPNETCORE_ENVIRONMENT=Development
Seed__Demo=true
```

In Development every visitor is signed in as an admin without a password, and built-in HTTPS is off: the application listens on plain HTTP only, so open `http://127.0.0.1:8080` on the host. **Never expose such an instance to a network you do not control**, and switch back to `Production` and `Seed__Demo=false` afterwards.

## Reverse proxy (optional)

You do not need a reverse proxy: the application terminates TLS itself. Use one if you want public certificates obtained automatically, or if you already have a proxy in front of everything.

**Bundled Caddy.** With the `proxy` profile, Caddy obtains a certificate for `TOPFEED_DOMAIN` automatically and forwards to the application's plain HTTP port. Ports 80 and 443 must be reachable for the certificate challenge. Because the application itself also publishes HTTPS on 443 by default, move it away first and keep it off the network, otherwise it bypasses Caddy and any access rule in the Caddyfile:

```ini
TOPFEED_HTTPS_PORT=8443
TOPFEED_HTTPS_BIND=127.0.0.1
TOPFEED_PUBLIC_HTTPS_PORT=443
TOPFEED_DOMAIN=topfeed.example.com
ForwardedHeaders__Enabled=true
ForwardedHeaders__KnownNetworks__0=172.30.50.0/24
```

```bash
docker compose --profile proxy up -d
```

For an internal name without public DNS, use `tls internal` in `deploy/caddy/Caddyfile` or your own certificate.

**Your own proxy.** It must:

- forward to `127.0.0.1:8080` (or the address and port you configured)
- pass `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`
- allow WebSockets on `/_blazor`
- allow request bodies of 10 MB

Tell the application which proxies to trust. Either on the **Certificates** page, card "Reverse proxy" (takes effect at once, no restart), or in the configuration: `ForwardedHeaders__Enabled=true` and the proxy address in `ForwardedHeaders__KnownNetworks__0` or `ForwardedHeaders__KnownProxies__0`. Both together work too: TopFeed trusts what either names. Without trusted forwarded headers the application sees plain HTTP and the proxy's address: it redirects to HTTPS (agents do not follow redirects), and rate limits and the Agent approvals page see one address for every device.

Which address to trust is the one TopFeed sees the proxy come from:

| Where the proxy runs | Trust |
| --- | --- |
| Bundled Caddy, or another container in the TopFeed stack | The stack's subnet (`TOPFEED_SUBNET`, `172.30.50.0/24`) |
| On the Docker host, connecting to a published port (`127.0.0.1:8080`) | The gateway of the stack's network, so again `172.30.50.0/24`: Docker forwards the connection from there |
| On another machine | Its IP address, for example `10.0.10.5` |

For the first two cases the Certificates page has "Also trust the networks of this container": it trusts the networks TopFeed's container is in and shows which ones. Never trust a network other machines or users can send from (a whole office network, say): anyone there could set the headers and fake their address.

If the proxy is the only way in and you want no HTTPS in the container at all, set `Tls__Enabled=false`. The application then listens on plain HTTP only (port 8080 in the image).

### Publish only what agents need

If agents report from outside your network, publish only these paths to the outside and keep the admin UI internal:

- `/api/v1/ingest/*`: the inventory
- `/api/v1/agent/*`: registration (`enroll`), the check-in every 10 minutes (`checkin`) and the download of extensions (`extensions/<name>`)
- `/agent/*`: the agent scripts, for the install command and for agents that update themselves

Without the check-in an agent reports only on its own interval and gets no update, no "Request data now" and no extensions.

#### nginx

A complete `server` block that passes only the agent paths and answers everything else with 404, so the web interface is not reachable through this proxy:

```nginx
server {
    listen 443 ssl;
    http2 on;
    server_name topfeed.example.ch;

    ssl_certificate     /etc/nginx/certs/topfeed.crt;
    ssl_certificate_key /etc/nginx/certs/topfeed.key;

    # TopFeed accepts up to 10 MB of inventory; nginx's default (1 MB) refuses large software lists with 413.
    client_max_body_size 10m;

    # Agent API: registration, check-in, extensions, inventory
    location ~ ^/api/v1/(agent/(enroll|checkin|extensions/[A-Za-z0-9._-]+)|ingest/device)$ {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $host;
    }

    # Agent scripts: install command and self-update
    location ~ ^/agent/(windows|unix|topfeed-agent\.ps1|topfeed-agent\.sh)$ {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $host;
    }

    location / { return 404; }
}
```

Then:

1. Trust the proxy (Certificates page, "Reverse proxy"). nginx on the Docker host comes from the stack's network: tick "Also trust the networks of this container".
2. The plain HTTP port is published on `127.0.0.1` only. For nginx on another machine set `TOPFEED_BIND` to an address it can reach, and allow only nginx there in the firewall.
3. On the **Agent deployment** page add `https://topfeed.example.ch` under "Server address". Install commands then use it, and with "Also as fallback" agents installed in the office switch to it when they are away.
4. Put no sign-in page or redirect in front of these paths: agents do not follow redirects.

`X-Forwarded-For $remote_addr` replaces whatever the client sent, so nobody can pass a made-up address through nginx. The web interface stays reachable on TopFeed's own address inside your network; make sure that address is not reachable from outside.

To let some internal users reach the web interface through the same nginx, replace the 404 with an allow list and pass WebSockets:

```nginx
    location / {
        allow 10.0.10.0/24;   # admin network
        deny  all;
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade           $http_upgrade;
        proxy_set_header Connection        "upgrade";
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $remote_addr;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Host  $host;
    }
```

#### Caddy

The bundled `Caddyfile` contains a commented example that does exactly this. It tells internal clients by their address and leaves out the addresses of the stack's own network (`TOPFEED_SUBNET`): a connection that Docker forwards itself (IPv6 to the IPv4-only network of the stack, rootless Docker, Docker Desktop, a connection from the Docker host) reaches Caddy from the gateway of that network, whoever the client is. Such a client gets 403 for the admin UI instead of being taken for an internal one.

## Encrypting the key ring

Passwords and tokens of integrations and the private key of the HTTPS certificate are stored encrypted in the database. The keys for that live in the key ring: the `dp-keys` volume of the compose stack, `/data/keys` in the all-in-one image. By default the key ring itself is stored unencrypted there.

In production TopFeed writes a warning to the log at every start while the key ring is not encrypted, and another one when `DataProtection__KeyDirectory` is not set (the key ring then lies in the application folder and is lost with the container).

The simple way is a certificate file. A self-signed certificate is enough, it only has to be an RSA certificate with its key:

```bash
openssl rand -base64 32 > keyring.password
openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes -subj "/CN=TopFeed key ring" -keyout ring.key -out ring.crt
openssl pkcs12 -export -inkey ring.key -in ring.crt -out keyring.pfx -passout file:keyring.password
```

Mount `keyring.pfx` and `keyring.password` into the container, readable for UID 1654, and set:

```ini
DataProtection__CertificatePath=/run/secrets/keyring.pfx
DataProtection__CertificatePasswordFile=/run/secrets/keyring.password
```

Keys created from then on are stored encrypted; keys that are already in the key ring stay readable. Keep a copy of the PFX file and its password with the backup, but not in the same place as the key ring: without the certificate the key ring cannot be read. When the certificate is replaced, keys encrypted with the old one can no longer be read, so keep using the same file.

The other way is a certificate from the certificate store. Provide a certificate and set `DataProtection__CertificateThumbprint` (not together with `DataProtection__CertificatePath`):

1. Put the certificate as a PFX **without password** at `deploy/certs/x509stores-my/<THUMBPRINT>.pfx`.
2. Put the issuing CA certificates as PEM files into `deploy/certs/ca/`.
3. Make the files readable for UID 1654 (the application user in the container).
4. Uncomment the certificate volumes and `SSL_CERT_DIR` in `docker-compose.yml`.

With the thumbprint a self-signed certificate does not work. The certificate must chain to a CA in `deploy/certs/ca/`. The certificate authorities uploaded in the admin UI are not used for this check.

These steps are for the compose stack with the separate database.

## Backup

This section is for the compose stack. For the all-in-one container see [Quick start](#quick-start-one-container).

The `backup` service writes two files every day at `BACKUP_TIME` (02:30 by default, container time zone) into `BACKUP_DIR` (`./backups` by default):

| File | Content |
| --- | --- |
| `topfeed-<yyyyMMdd-HHmmss>.dump` | Database dump in `pg_dump` custom format |
| `dp-keys-<yyyyMMdd-HHmmss>.tar.gz` | The key ring |

Files older than `BACKUP_RETENTION_DAYS` (14) are deleted.

!!! danger "Back up both files together"
    Without the key ring, the encrypted secrets in a database dump cannot be decrypted. You would have to enter every integration password again and install the HTTPS certificate again. Copy `BACKUP_DIR` to another system, and protect it: whoever has both files has your integration credentials.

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

The restore puts the dump into a new database and only then swaps it in for the target, so a failed restore changes nothing. Stop the application first: while it is connected, the restore stops before replacing anything.

```bash
docker compose stop topfeed
docker compose run --rm --entrypoint bash backup /scripts/restore.sh topfeed-<timestamp>.dump
docker compose start topfeed
```

### Restore the key ring

```bash
docker run --rm -v topfeed_dp-keys:/keys -v "$PWD/backups:/restore:ro" postgres:17 \
  bash -c 'mkdir -p /keys/before-restore && (mv /keys/*.xml /keys/before-restore/ 2>/dev/null || true) && tar -xzf /restore/dp-keys-<timestamp>.tar.gz -C /keys && chown -R 1654:1654 /keys && chmod 700 /keys'
```

## Upgrade

Compose stack: take a backup, set the new version in `.env`, pull and restart.

```bash
docker compose run --rm backup once
# .env: TOPFEED_IMAGE=ghcr.io/eliasthecactus/topfeed:<new version>
docker compose pull topfeed
docker compose up -d topfeed
docker compose logs -f topfeed
curl -fsS http://127.0.0.1:8080/health/ready
```

All-in-one container: run `docker exec topfeed topfeed-backup`, copy the two files out of `/data/backups`, then remove the container and start it again with the new image tag and the same volume.

Database migrations are applied when the new container starts. The local administrator, the certificate and all settings are in the database and stay.

**Rollback.** Migrations are not reversed automatically. To go back, start the previous image version **and** restore the database backup you took before the upgrade.

!!! warning "One application container only"
    Never run two application containers against the same database, also not for a moment during an upgrade.

## Monitoring

| Check | Use |
| --- | --- |
| `GET /health/live` | Container liveness. Used by the image's own health check. |
| `GET /health/ready` | Database reachable and migrated. Use for the proxy or an uptime monitor. |
| `GET /api/v1/health` | Overall state of the integrations. With a monitoring key (header `X-API-Key`) it returns details. See [API reference](api.md#health). |

Logs go to the container's standard output (`docker compose logs topfeed`). Set `Serilog__MinimumLevel__Default=Debug` only for troubleshooting.

### Syslog

On the **Syslog** page (System) TopFeed sends what matters for security and operation to a syslog server or SIEM, in the format of RFC 5424:

| MSGID | What | Severity |
| --- | --- | --- |
| `audit` | Every entry of the audit log, when it is stored: changed settings and integrations, decisions on devices and alerts, approved and revoked agents, the local administrator | notice |
| `alert` | An alert raised or raised again; resolved | warning; informational |
| `log` | Errors from TopFeed's log (optionally warnings), for example a failed sync run or a source that cannot be reached | error, critical for a crash, warning |
| `test` | The test message of the page | notice |

The details are structured data with the SD-ID `topfeed@32473` (32473 is the enterprise number RFC 5612 sets aside for examples, as TopFeed has none of its own):

```
<133>1 2026-12-21T13:30:00.000000Z topfeed-01 topfeed 1 audit [topfeed@32473 user="admin" area="settings" key="rules" old="..." new="..."] admin changed settings: rules
<132>1 2026-12-21T13:45:10.120000Z topfeed-01 topfeed 1 alert [topfeed@32473 event="raised" type="Stale" key="stale:..." device="..." count="1" details="..."] NB-0045: not seen for 40 days
```

- **UDP** sends each message as one datagram of at most 2'048 bytes; nothing confirms it arrived. **TCP** and **TLS** (RFC 6587 and RFC 5425, octet counting) send messages of up to 8 KiB, notice when the server is gone and send the waiting messages later. Long values (old and new settings) are cut to fit.
- **TLS** checks the certificate of the syslog server like every other connection of TopFeed: valid for the server name and trusted by the system or by a certificate authority on the Certificates page.
- While the server cannot be reached, TopFeed tries again after 5 seconds, then less often, up to every minute. Up to 10'000 messages wait in memory; beyond that the oldest are dropped, and the page counts them. Messages that wait are lost when TopFeed restarts.
- A message is sent only for what was really stored: an audit entry of a change that failed is not sent.
- A change of the syslog settings themselves goes to the server of before and to the new one, so switching forwarding off or moving it elsewhere shows up on the server that was used until then.
- The log keeps TopFeed's own warnings about the syslog server; they are not sent to it.

## After the first start

1. Choose the administrator password (see [First start](#first-start-the-administrator)). The dashboard shows the "Dry run" pill.
2. **Certificates**: install a certificate your devices trust, and add your company certificate authority if your internal systems use one.
3. **Integrations**: add TOPdesk first, then the sources. Use "Test connection".
4. **TOPdesk mapping**: choose the templates, choose the fallback template and add [routing rules](configuration.md#template-routing) if you have more templates (for example Notebook and Desktop), and map the fields.
5. **Notifications**: mail server and recipient groups.
6. Run a sync and check the [Devices](ui.md#machines-not-linked-to-an-asset) page (tabs Needs a decision and Not in TOPdesk) and the planned changes.
7. Follow [Going live](dry-run.md#going-live).
