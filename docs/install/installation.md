# Installation

TopFeed runs as a container. There are two images, and the `deploy/` folder of the repository has a compose file for each.

> [!WARNING]
> **Not yet operated in production**
>
> The images and the procedures in this section were tested locally with Docker on one machine. They have not been proven in long-running production use. See [Status and known limitations](../status.md).

## Which image

| Image | Contains | Use it when |
| --- | --- | --- |
| `ghcr.io/eliasthecactus/topfeed-full` | The application and PostgreSQL 17 in one container, one volume `/data` | You want one container and no separate database: small installations, trying it out |
| `ghcr.io/eliasthecactus/topfeed` | The application only | You run PostgreSQL yourself or use the compose stack with its scheduled backups |

A third image, `ghcr.io/eliasthecactus/topfeed-proxy`, is the [integration proxy](../admin/integration-proxies.md) for a network that TopFeed does not reach. It runs in that network and needs no database.

Both images of TopFeed:

- run as a non-root user (UID 1654)
- serve HTTPS on port 8443 and plain HTTP on port 8080
- apply database migrations at start
- exist for `linux/amd64` and `linux/arm64`

**Tags.** A release `v1.2.3` publishes all images with the tags `1.2.3`, `1.2`, `1` and `latest`. Versions `0.x` get no major tag. A pre-release such as `v1.2.3-rc.1` only gets its exact version. Pin a full version in production so that upgrades are deliberate.

> [!NOTE]
> **Images are published with a release**
>
> The images are built and published by the release workflow when a version tag is pushed (see [Releases](../developers/releases.md)). If no release exists yet, build them yourself: `docker build -t topfeed-full:local --target full .` and `docker build -t topfeed:local .` in the repository root.

## Requirements

- Docker Engine 24 or later. For the compose files, Docker Compose v2.24 or later.
- 2 vCPU, 4 GB RAM, 20 GB disk as a starting point
- Outbound HTTPS to TOPdesk and to the sources you use, LDAPS (636) or LDAP with StartTLS (389) to your domain controllers, SMTP to your mail server. With Entra ID sign-in, also HTTPS to `login.microsoftonline.com` (the server loads the sign-in metadata and keys from there), and to `graph.microsoft.com` if you search people and groups there.
- No other internet access. The image ships everything the server and the web UI need (no CDN, no web fonts, no update checks), so it runs in an air-gapped network once those connections are open.
- A DNS name for the server. A TLS certificate from a certificate authority your devices trust, before you roll out agents (see [Certificates](./https.md)).

## Quick start: one container

```bash
docker run -d --name topfeed --restart unless-stopped \
  -p 443:8443 -p 127.0.0.1:8080:8080 \
  -e TZ=Europe/Zurich \
  -e Tls__PublicPort=443 \
  -e Tls__Hostnames=topfeed.example.com \
  -e Agent__PublicUrl=https://topfeed.example.com \
  -v topfeed-data:/data \
  --shm-size 256m --stop-timeout 60 \
  ghcr.io/eliasthecactus/topfeed-full:latest
```

Set `TZ` to your time zone. Without it the times on the pages are in UTC.

Then open `https://topfeed.example.com/` **within 5 minutes** and choose the administrator password (see [First start](./first-sign-in.md#first-start-the-administrator)).

The same with compose:

```bash
cd deploy
docker compose -f docker-compose.full.yml up -d
```

`docker-compose.full.yml` reads these optional variables from the environment or a `.env` file: `TOPFEED_IMAGE`, `TOPFEED_HTTPS_PORT` (443), `TOPFEED_HTTP_PORT` (8080), `TOPFEED_HOSTNAMES`, `TOPFEED_PUBLIC_URL`, `TZ`.

> [!WARNING]
> **Host folder instead of a volume**
>
> If you mount a folder of the host at `/data` (for example `./data/topfeed:/data`), it must belong to UID 1654, the non-root user of the container. Otherwise the container stops with "/data is not writable for uid 1654".
>
> ```bash
> mkdir -p ./data/topfeed
> sudo chown -R 1654:1654 ./data/topfeed
> ```
>
> A named volume, as in the examples, needs no such step.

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

> [!WARNING]
> **PostgreSQL major versions**
>
> The data folder belongs to PostgreSQL 17. If a later image moves to a newer major version, it refuses to start on the old folder and tells you so. Then start the previous image, run `topfeed-backup`, and restore the dump into a fresh volume.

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
| `TZ` | Your time zone, for example `Europe/Zurich`. |
| `Tls__Hostnames` | The DNS name, for the self-signed certificate. |
| `Agent__PublicUrl` | The address the agents use, for example `https://topfeed.example.com`. |

Only `POSTGRES_PASSWORD` is mandatory. Then start:

```bash
docker compose up -d
docker compose ps
curl -fsS http://127.0.0.1:8080/health/ready
```

To build the image from the source instead of pulling it, run `docker compose build` first.

## After the first start

1. Choose the administrator password (see [First start](./first-sign-in.md#first-start-the-administrator)). The dashboard shows the "Dry run" pill.
2. **Certificates**: install a certificate your devices trust, and add your company certificate authority if your internal systems use one.
3. **Integrations**: add TOPdesk first, then the sources. Use "Test connection".
4. **TOPdesk mapping**: choose the templates, choose the fallback template and add [routing rules](../admin/template-routing.md) if you have more templates (for example Notebook and Desktop), and map the fields.
5. **Notifications**: mail server and recipient groups.
6. Run a sync and check the [Devices](../guide/devices.md#machines-not-linked-to-an-asset) page (tabs Needs a decision and Not in TOPdesk) and the planned changes.
7. Follow [Going live](../guide/dry-run.md#going-live).
