# Development

## Repository layout

| Path | Content |
| --- | --- |
| `src/TopFeed.Core` | Pure domain logic without I/O: normalisation, matching, merging, software, alert rules, dry run policy, TOPdesk diff, classification. |
| `src/TopFeed.Sources` | Source adapters, trusted certificate authorities, demo data, and the protocol between TopFeed and an integration proxy. No database. |
| `src/TopFeed.Infrastructure` | Database (EF Core, migrations), TOPdesk client, notifications, the sync pipeline, TopFeed's side of the integration proxies. |
| `src/TopFeed.Web` | What the web interfaces of TopFeed and of the proxy share: sign-in, certificates, layout parts, the forms of the integrations. |
| `src/TopFeed.Host` | The process: API endpoints, scheduler, authentication, agent script delivery, Blazor admin UI. |
| `src/TopFeed.Proxy` | The [integration proxy](../admin/integration-proxies.md), a program of its own without a database. |
| `agent/` | The push agent scripts and their README. |
| `deploy/` | Docker Compose stack, backup scripts, Caddy configuration. |
| `tests/TopFeed.Core.Tests` | Unit tests for the domain logic. |
| `tests/TopFeed.Sources.Tests` | Adapter tests with canned responses. |
| `tests/TopFeed.Topdesk.Tests` | TOPdesk client, throttling and notification tests. |
| `tests/TopFeed.Proxy.Tests` | The whole proxy against a stand-in for TopFeed. |
| `tests/TopFeed.Integration.Tests` | Pipeline and enrolment tests on PostgreSQL, and the proxy together with TopFeed. |
| `spec.md`, `plan.md` | Specification and implementation plan. Where they differ from the code, the code is right. |

Where to look for a behaviour:

| Behaviour | File |
| --- | --- |
| Matching steps and scoring | `src/TopFeed.Core/Matching/DeviceMatcher.cs` |
| Matching passes, manual decisions, superseded records, unknown devices | `src/TopFeed.Infrastructure/Sync/MatchingService.cs` |
| Field priority, staleness, reasons | `src/TopFeed.Core/Merging/FieldMerger.cs` |
| Software keys and effective list | `src/TopFeed.Core/Software/Software.cs` |
| Alert rules | `src/TopFeed.Core/Alerts/AlertRules.cs` |
| Run steps, lock, daily re-merge | `src/TopFeed.Infrastructure/Sync/SyncOrchestrator.cs` |
| Merge, write-back, software hysteresis per device | `src/TopFeed.Infrastructure/Sync/DeviceProcessor.cs` |
| Agent enrolment and identity pinning | `src/TopFeed.Infrastructure/Sync/AgentEnrollmentService.cs` |
| Inventory payload and validation | `src/TopFeed.Infrastructure/Sync/PushIngest.cs` |
| Defaults of all settings | `src/TopFeed.Infrastructure/Sync/SettingsModels.cs` |
| HTTP endpoints | `src/TopFeed.Host/Api/Endpoints.cs`, `src/TopFeed.Host/Api/ProxyEndpoints.cs` |
| Integration proxies: approval, what they say, their deliveries | `src/TopFeed.Infrastructure/Proxies/` |
| When a proxy reads and sends | `src/TopFeed.Proxy/Reading/ProxyWorker.cs` |
| TOPdesk calls and their unverified assumptions | `src/TopFeed.Infrastructure/Topdesk/TopdeskClient.cs` |

## Requirements

- .NET 10 SDK, 10.0.400 or later
- Docker, for the PostgreSQL container
- Node.js 20 or later, only for building the documentation website

## Run locally with demo data

Start a database:

```sh
docker run -d --name topfeed-pg -e POSTGRES_USER=topfeed -e POSTGRES_PASSWORD=topfeed-dev \
  -e POSTGRES_DB=topfeed -p 5433:5432 postgres:17
```

Start the application:

```sh
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5080 \
  dotnet run --project src/TopFeed.Host --no-launch-profile
```

Open `http://localhost:5080`.

In the Development environment the application:

- applies the database migrations
- creates the demo integrations, all with demo data and dry run switched on
- signs you in as an admin without a password (set `DevAuth__Enabled=false` to get the first-start setup and the sign-in page as in Production)
- listens on plain HTTP only (built-in HTTPS is off unless you set `Tls__Enabled=true`)
- starts the scheduler, with the first run after 10 seconds

Start a run by hand:

```sh
curl -X POST -H "X-Requested-With: curl" http://localhost:5080/api/v1/admin/run
```

An integration proxy next to it, on `http://localhost:5206`:

```sh
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5206 \
  dotnet run --project src/TopFeed.Proxy --no-launch-profile
```

Everybody is an administrator there too, and only in this environment does the proxy accept an address of TopFeed that starts with `http://`.

The demo fleet is generated with a fixed seed, so every start produces the same devices and the same problem cases. See [Sources](../sources/overview.md#demo-data).

## Tests

```sh
dotnet test TopFeed.slnx
```

The integration tests need a PostgreSQL server. By default they use the development container from above on `localhost:5433`. To use another server, set `TOPFEED_TEST_PG` to an administrative connection string.

One test class or test: `dotnet test --project tests/TopFeed.Core.Tests --filter-class "*SerialTests"` or `--filter-method "*Name_of_the_test"`. The tests use xUnit 3 on Microsoft.Testing.Platform, which `global.json` switches on.

The integration tests take several minutes. `tests/integration-part.sh` runs a part of them, so that several parts can run at the same time:

```sh
dotnet build TopFeed.slnx
tests/integration-part.sh 1 6      # the first of six parts
tests/integration-part.sh list 6   # what is in which part
```

`tests/agent-windows.ps1` checks the Windows agent on the computer it runs on, without installing or sending anything. `tests/agent-windows-functions.ps1` checks single functions of it with made-up data (kinds of network adapters, when a change of the software is reported), so it also runs in PowerShell 7 on Linux and macOS. `tests/agent-unix-changes.sh` does the same for the Linux and macOS agent against a small server on localhost; it needs `python3` and `curl`. `tests/agent-unix-software.sh` checks the software list with the days of installation, with stand-ins for dpkg and rpm.

On every push to `main` and for every pull request, GitHub runs all of it (`.github/workflows/ci.yml`): the unit tests, the integration tests in six parts, the Windows agent with Windows PowerShell 5.1 and PowerShell 7, and the Unix agent on Linux and macOS. A release runs the same tests first.

## Database migrations

The schema is managed with EF Core migrations. They are applied automatically when the application starts. Table and column names are in `snake_case`.

Add a migration after changing the model:

```sh
dotnet tool restore
DOTNET_ROLL_FORWARD=Major dotnet ef migrations add <Name> -p src/TopFeed.Infrastructure -s src/TopFeed.Host -o Persistence/Migrations
```

## Container image

The `Dockerfile` in the repository root has three targets. The build stage runs on the build machine's architecture and cross-compiles. The agent scripts from `agent/` are part of the images, because the application serves them.

```sh
docker build -t topfeed:local .                        # standard image: the application only
docker build -t topfeed-full:local --target full .     # all-in-one image: application and PostgreSQL 17
docker build -t topfeed-proxy:local --target proxy .   # integration proxy
```

Or build the standard image through the compose file with `docker compose build` in `deploy/`.

The all-in-one image starts through `deploy/full/entrypoint.sh`, which creates the database cluster in `/data/postgres` on first start, runs PostgreSQL on a unix socket and then the application, and stops both when one of them ends.

## Adding a source

A source adapter turns the answer of an external system into source records. To add one, follow an existing adapter in `src/TopFeed.Sources/`, declare what the source can be trusted with in `src/TopFeed.Core/` (`SourceCapabilities`: hardware identifiers, unknown devices, field values, activity, name-only links), give it a place in the default priority of `FieldMerger`, and add a demo adapter and tests with canned responses.

## Writing these docs

The Markdown files in `docs/` are used twice: they are built into the web app (**Documentation** in the menu) and make the website. `docs/nav.json` lists the sections and the order of the pages; the title of a page is its first heading. Every page must be listed there once.

To see the website while you write, with Node.js 20 or later:

```sh
cd docs
npm ci
npm run dev
```

`npm run build` builds it as the pipeline does and fails on a dead link. The workflow `.github/workflows/docs.yml` builds and publishes the site on every push to `main` that touches `docs/`. In the repository settings, GitHub Pages must be set to the source "GitHub Actions".

VitePress 1 asks for Vite 5, which no longer gets security fixes. `overrides` in `docs/package.json` therefore takes Vite 6. Remove it with the update to VitePress 2.

The website is made with VitePress, the page in the web app with Markdig. Keep to what both show the same way:

- Standard Markdown with tables and fenced code. No HTML, no front matter.
- Notices as `> [!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]`, with a bold first line as the title if one is needed.
- Diagrams as a fenced block with the language `mermaid`.
- Links to other pages as relative paths with the file name, for example `../guide/matching.md#candidates`.

Tests check the navigation, every link with its section, and these rules. When a page moves, add its old address to `docs/.vitepress/redirects.json`.

### Conventions for these pages

- Plain English, second person for instructions.
- No en dashes or em dashes.
- Thousands with an apostrophe (5'000), dates as 05.11.2026.
- No real names, addresses or hostnames. Use `topfeed.example.com` and device names like `NB-1013`.
- Every code block has a language.
- State what is verified and what is not.

### Conventions for these pages

- Plain English, second person for instructions.
- No en dashes or em dashes.
- Thousands with an apostrophe (5'000), dates as 05.11.2026.
- No real names, addresses or hostnames. Use `topfeed.example.com` and device names like `NB-1013`.
- Every code block has a language.
- State what is verified and what is not.
