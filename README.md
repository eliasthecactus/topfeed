# TopFeed

**One consistent hardware and software inventory in TOPdesk, merged from every system that knows your devices.**

[![Docs](https://github.com/eliasthecactus/topfeed/actions/workflows/docs.yml/badge.svg)](https://eliasthecactus.github.io/topfeed/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

TopFeed is a middleware between your device sources and TOPdesk asset management. It collects inventory from a push agent, Active Directory, Intune, CrowdStrike Falcon, VMware vCenter and [more connectors](#connectors), works out which records belong to the same device, merges their values field by field, and keeps the TOPdesk assets up to date. Whatever it cannot decide safely, it hands to a human instead of guessing.

![TopFeed dashboard with demo data](docs/assets/dashboard.png)

> [!WARNING]
> **Young software.** TopFeed has been used in one real environment, with TOPdesk, Intune, Active Directory, CrowdStrike, vCenter, a Splashtop On-Prem gateway and the push agent, and worked there. SentinelOne, Tenable OT Security, Azure, the Splashtop cloud and the Lenovo warranty lookup have only been tested with sample data. Keep dry run on until you have reviewed the planned changes. [Status and known limitations](https://eliasthecactus.github.io/topfeed/status/) says what was tested and what was not.

## What it does

- **Matches** source records to TOPdesk assets by serial number, hardware identity, MAC address and hostname, in that order of trust. Weak evidence becomes a candidate for review, never a silent link.
- **Merges** field values with a priority per field, staleness timeouts per source, and protection for values a human changed in TOPdesk.
- **Tracks software** as one TOPdesk asset per product and version, with the list of devices that have it installed.
- **Raises alerts** for unknown devices, matching conflicts, hardware changes, failing integrations and more, by e-mail or as TOPdesk incidents. It compares the TOPdesk status (in use, inactive, retired) with what the sources show and reports every mismatch. It changes the status itself only when you switch that on.
- **Shows where a device lives.** An optional grid on each hardware asset lists the systems the device is in, with details and links.
- **Feeds your reports.** Excel and Power BI load the inventory, alerts and trends over a read-only address and refresh them with one click.
- **Answers questions.** One search box (Ctrl+K) finds devices, users, addresses, software and alerts. AI assistants can read the inventory over MCP when an admin allows it: read-only, off by default.
- **Reaches into other networks.** An integration proxy in the OT network, for example, reads the systems there and passes on push agents. Only the proxy opens connections, and the credentials stay with it.
- **Runs dry by default.** In dry run nothing is written and nothing is sent. Every change it would make is recorded so you can review it first.
- **Explains itself.** For every value and every link you can see which source it came from, when, and why.

## How it works

```mermaid
flowchart LR
    subgraph Sources
        A[Push agent]
        B[Active Directory]
        C[Intune]
        D[CrowdStrike Falcon]
        E[vCenter]
        F[& more]
    end
    Sources --> M[Match records to devices]
    M --> G[Merge fields and software]
    G --> T[(TOPdesk assets)]
    M --> R[Machines to review: likely matches, conflicts, unknown devices]
    G --> N[Alerts and notifications]
    T -. read current state .-> M
```

One sync cycle reads TOPdesk, pulls the sources, processes agent reports, matches, merges, writes back, updates software and evaluates alerts. It runs every 15 minutes by default.

## Connectors

| Connector | Direction | What it adds |
|---|---|---|
| Push agent (Windows, Linux, macOS) | Push | Hardware, operating system, installed software, security state |
| Microsoft Intune | Pull | Managed devices, primary user, compliance, installed apps |
| CrowdStrike Falcon | Pull | Sensor inventory, hardware identifiers, installed applications |
| SentinelOne | Pull | Agents with hardware identifiers, installed applications |
| Tenable OT Security | Pull | Controllers, network devices and other equipment of industrial networks |
| VMware vCenter | Pull | Virtual machines and hosts, and which VM runs on which host |
| Microsoft Azure | Pull | Virtual machines with size, region, subscription, tags and power state |
| Active Directory | Pull | Computer accounts, hostname, last logon, disabled state |
| Splashtop | Pull | Online state and hardware details of remote support clients |
| Lenovo | Pull | Warranty of Lenovo devices, by serial number |
| TOPdesk | Target | Hardware assets, software assets, optional incidents for alerts |

More connectors will follow. Details for each one are in [Sources](https://eliasthecactus.github.io/topfeed/sources/overview).

## The push agent

Two scripts, PowerShell for Windows and bash for Linux and macOS. No API key is needed: a device registers itself with a secret it generates, and an administrator approves it in the admin UI. An optional enrollment key approves devices at once for mass rollout.

```powershell
# Windows
irm https://topfeed.example.com/agent/windows | iex
```

```sh
# Linux and macOS
curl -fsSL https://topfeed.example.com/agent/unix | sudo bash -s -- --install
```

An approval covers one machine. If an approved agent later reports a different serial number or hardware UUID, it goes back to approval.

## Run it

TopFeed comes as one of two container images, and there is a third for other networks. All serve HTTPS themselves and run as a non-root user.

| Image | Contains |
|---|---|
| `ghcr.io/eliasthecactus/topfeed-full` | TopFeed and PostgreSQL in one container, one volume |
| `ghcr.io/eliasthecactus/topfeed` | TopFeed only, for your own PostgreSQL or the compose stack in `deploy/` |
| `ghcr.io/eliasthecactus/topfeed-proxy` | The [integration proxy](https://eliasthecactus.github.io/topfeed/admin/integration-proxies) for a network TopFeed does not reach. Optional. |

The images are published with each [release](https://github.com/eliasthecactus/topfeed/releases) (tags `1.2.3`, `1.2`, `latest`; `1` from version 1.0). To build one yourself: `docker build -t topfeed-full:local --target full .`

### Docker Compose, everything in one container

Save as `docker-compose.yml` and run `docker compose up -d`:

```yaml
services:
  topfeed:
    container_name: topfeed
    image: ghcr.io/eliasthecactus/topfeed-full:latest
    restart: unless-stopped
    ports:
      - "443:8443"
    environment:
      TZ: Europe/Zurich                            # your time zone; without it the pages show UTC
      Tls__PublicPort: "443"
      Tls__Hostnames: topfeed.example.com          # names for the self-signed certificate
      Agent__PublicUrl: https://topfeed.example.com # address the agents use
    volumes:
      - data:/data            # database, key ring, backups
    shm_size: 256mb
    stop_grace_period: 60s

volumes:
  data:
```

To keep the data in a folder on the host instead of a Docker volume, replace `data:/data` with a path such as `./data/topfeed:/data` and remove the `volumes:` block at the end. The container runs as a non-root user (UID 1654), so the folder must belong to that user, otherwise the container stops with "/data is not writable":

```sh
mkdir -p ./data/topfeed
sudo chown -R 1654:1654 ./data/topfeed
```

### Docker Compose, with a separate PostgreSQL

```yaml
services:
  topfeed:
    container_name: topfeed
    image: ghcr.io/eliasthecactus/topfeed:latest
    restart: unless-stopped
    depends_on:
      db:
        condition: service_healthy
    ports:
      - "443:8443"
    environment:
      TZ: Europe/Zurich             # your time zone; without it the pages show UTC
      ConnectionStrings__TopFeed: "Host=db;Database=topfeed;Username=topfeed;Password=change-me"
      Tls__PublicPort: "443"
      Tls__Hostnames: topfeed.example.com
      Agent__PublicUrl: https://topfeed.example.com
      Backup__Directory: /backups   # the database is saved here before an upgrade changes it
    volumes:
      - keys:/keys            # key ring: needed to read the stored secrets, back it up
      - upgrade-backups:/backups

  db:
    image: postgres:17
    restart: unless-stopped
    environment:
      POSTGRES_DB: topfeed
      POSTGRES_USER: topfeed
      POSTGRES_PASSWORD: change-me   # same value as in the connection string above
    volumes:
      - db:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U topfeed -d topfeed"]
      interval: 10s
      retries: 10

volumes:
  keys:
  upgrade-backups:
  db:
```

The same applies here to a host folder mounted at `/keys` or `/backups`: it must belong to UID 1654.

The stack in [`deploy/`](deploy/) is the same with daily backups and an optional reverse proxy.

### Plain docker run

```sh
docker run -d --name topfeed --restart unless-stopped \
  -p 443:8443 -e Tls__PublicPort=443 \
  -e TZ=Europe/Zurich \
  -e Tls__Hostnames=topfeed.example.com \
  -v topfeed-data:/data --shm-size 256m \
  ghcr.io/eliasthecactus/topfeed-full:latest
```

Set `TZ` to your time zone, for example `Europe/Berlin`. Without it the times on the pages are in UTC.

### After the start

1. Open `https://<server>/` **within 5 minutes** and choose the administrator password. After 5 minutes the setup closes and the container must be restarted. This keeps a forgotten installation from being claimed later. Start it on a network you trust. For an unattended installation set `LocalAdmin__Password` (or `LocalAdmin__PasswordFile`) instead; it creates the administrator at the first start.
2. The server starts with a self-signed certificate that it renews itself. Under **Settings > Certificates** you create a signing request or upload your own certificate. Push agents only accept a certificate their device trusts, so do this before you roll them out. For a test they can skip the check with `--insecure` (Windows: `-Insecure`). When an uploaded certificate is about to expire, the administrators get an alert by e-mail or TOPdesk incident.
3. If TOPdesk or other internal systems use certificates from a company certificate authority, upload that authority on the same page.
4. Add the TOPdesk integration and the sources. Everything starts in dry run.

Who else may sign in is set up on the page Sign-in: local users who only look things up, and people and groups of Active Directory or Entra ID, each with a role. See [Sign-in](https://eliasthecactus.github.io/topfeed/admin/sign-in).

## Try it locally from source

You need the .NET 10 SDK and Docker. Everything runs with generated demo devices and in dry run.

```sh
docker run -d --name topfeed-pg -e POSTGRES_USER=topfeed -e POSTGRES_PASSWORD=topfeed-dev \
  -e POSTGRES_DB=topfeed -p 5433:5432 postgres:17
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5080 \
  dotnet run --project src/TopFeed.Host --no-launch-profile
```

Open <http://localhost:5080>. In Development the host applies the database migrations, creates one demo integration per source and signs you in as an administrator without a password. The first sync starts after 10 seconds.

## Documentation

The documentation is built into the web app (**Documentation** in the menu) and is also at **<https://eliasthecactus.github.io/topfeed/>**:

| Topic | Page |
|---|---|
| The sync cycle, step by step | [Concepts](https://eliasthecactus.github.io/topfeed/guide/sync-cycle) |
| How records are matched to devices | [Matching](https://eliasthecactus.github.io/topfeed/guide/matching) |
| Which source wins for which field | [Merging](https://eliasthecactus.github.io/topfeed/guide/merging) |
| Agent install, registration and approval | [Push agent](https://eliasthecactus.github.io/topfeed/agent/overview), [Enrolment](https://eliasthecactus.github.io/topfeed/agent/enrolment) |
| Images, first start, certificates, sign-in, backups | [Installation](https://eliasthecactus.github.io/topfeed/install/installation) |
| Endpoints | [API reference](https://eliasthecactus.github.io/topfeed/developers/api) |
| Worked scenarios, for example a wiped device | [Worked scenarios](https://eliasthecactus.github.io/topfeed/guide/scenarios) |

The design documents are in the repository: [spec.md](spec.md) and [plan.md](plan.md).

## Repository layout

| Path | Content |
|---|---|
| `src/TopFeed.Core` | Pure domain logic: normalisation, matching, field merging, classification, software, alert rules |
| `src/TopFeed.Infrastructure` | EF Core and PostgreSQL, source adapters, TOPdesk client, notifications, the sync pipeline |
| `src/TopFeed.Host` | ASP.NET Core host: admin UI (Blazor Server with Fluent UI), ingest API, health, scheduler |
| `agent/` | The push agent scripts |
| `deploy/` | Compose files (separate PostgreSQL with backups, or all-in-one), the all-in-one entrypoint, an optional Caddy proxy |
| `docs/` | The documentation: shown in the web app and on the website |
| `tests/` | xUnit tests for the domain logic, the adapters, the TOPdesk client and the whole pipeline |

## Development

```sh
dotnet test TopFeed.slnx
```

The integration tests need the PostgreSQL container from above. GitHub runs all tests on every push to `main` and for every pull request, and the Windows agent on Windows. More in [Development](https://eliasthecactus.github.io/topfeed/developers/development). To add a database migration:

```sh
dotnet tool restore
DOTNET_ROLL_FORWARD=Major dotnet ef migrations add <Name> -p src/TopFeed.Infrastructure -s src/TopFeed.Host -o Persistence/Migrations
```

## License

[MIT](LICENSE)
