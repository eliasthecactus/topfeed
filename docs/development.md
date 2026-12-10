# Development

## Repository layout

| Path | Content |
| --- | --- |
| `src/TopFeed.Core` | Pure domain logic without I/O: normalisation, matching, merging, software, alert rules, dry run policy, TOPdesk diff, classification. |
| `src/TopFeed.Infrastructure` | Database (EF Core, migrations), source adapters, TOPdesk client, notifications, the sync pipeline, demo data. |
| `src/TopFeed.Host` | The process: API endpoints, scheduler, authentication, agent script delivery, Blazor admin UI. |
| `agent/` | The push agent scripts and their README. |
| `deploy/` | Docker Compose stack, backup scripts, Caddy configuration. |
| `tests/TopFeed.Core.Tests` | Unit tests for the domain logic. |
| `tests/TopFeed.Sources.Tests` | Adapter tests with canned responses. |
| `tests/TopFeed.Topdesk.Tests` | TOPdesk client, throttling and notification tests. |
| `tests/TopFeed.Integration.Tests` | Pipeline and enrolment tests on PostgreSQL. |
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
| HTTP endpoints | `src/TopFeed.Host/Api/Endpoints.cs` |
| TOPdesk calls and their unverified assumptions | `src/TopFeed.Infrastructure/Topdesk/TopdeskClient.cs` |

## Requirements

- .NET 10 SDK
- Docker, for the PostgreSQL container
- Python 3, only for building these docs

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
curl -X POST http://localhost:5080/api/v1/admin/run
```

The demo fleet is generated with a fixed seed, so every start produces the same devices and the same problem cases. See [Sources](sources.md#demo-data).

## Tests

```sh
dotnet test TopFeed.slnx
```

The integration tests need a PostgreSQL server. By default they use the development container from above on `localhost:5433`. To use another server, set `TOPFEED_TEST_PG` to an administrative connection string.

## Database migrations

The schema is managed with EF Core migrations. They are applied automatically when the application starts. Table and column names are in `snake_case`.

Add a migration after changing the model:

```sh
dotnet tool restore
DOTNET_ROLL_FORWARD=Major dotnet ef migrations add <Name> -p src/TopFeed.Infrastructure -s src/TopFeed.Host -o Persistence/Migrations
```

## Container image

The `Dockerfile` in the repository root has two targets. The build stage runs on the build machine's architecture and cross-compiles. The agent scripts from `agent/` are part of the images, because the application serves them.

```sh
docker build -t topfeed:local .                        # standard image: the application only
docker build -t topfeed-full:local --target full .     # all-in-one image: application and PostgreSQL 17
```

Or build the standard image through the compose file with `docker compose build` in `deploy/`.

The all-in-one image starts through `deploy/full/entrypoint.sh`, which creates the database cluster in `/data/postgres` on first start, runs PostgreSQL on a unix socket and then the application, and stops both when one of them ends.

## Releases

`.github/workflows/release.yml` publishes the images. Push a version tag:

```sh
git tag v1.2.3
git push origin v1.2.3
```

The workflow then:

1. runs all tests against a PostgreSQL service container
2. builds both images, starts each one, and checks the health endpoint, the setup page and the non-root user
3. builds for `linux/amd64` and `linux/arm64` and pushes to the GitHub Container Registry as `ghcr.io/<owner>/topfeed` and `ghcr.io/<owner>/topfeed-full`
4. creates the GitHub release with generated notes

| Git tag | Image tags |
| --- | --- |
| `v1.2.3` | `1.2.3`, `1.2`, `1`, `latest` |
| `v0.4.1` | `0.4.1`, `0.4`, `latest` (no major tag for `0.x`) |
| `v1.3.0-rc.1` | `1.3.0-rc.1` only, marked as pre-release |

"Run workflow" in the Actions tab runs the tests and builds both images without publishing anything. Use it to check a change to the `Dockerfile` or the workflow.

No release has been published yet, so this workflow has not run. After the first release, check the visibility of the two packages on GitHub: a new package can start as private, and others can only pull it without signing in once it is public.

## Adding a source

A source adapter turns the answer of an external system into source records. To add one, follow an existing adapter in `src/TopFeed.Infrastructure/Sources/`, declare what the source can be trusted with in `src/TopFeed.Core/` (`SourceCapabilities`: hardware identifiers, unknown devices, field values, activity, name-only links), give it a place in the default priority of `FieldMerger`, and add a demo adapter and tests with canned responses.

## Building these docs

The documentation is a MkDocs Material site. `mkdocs.yml` is in the repository root, the pages are in `docs/`.

```sh
python3 -m venv ~/.venvs/topfeed-docs
~/.venvs/topfeed-docs/bin/pip install -r docs/requirements.txt
~/.venvs/topfeed-docs/bin/mkdocs serve
```

Check before you push, as the pipeline does:

```sh
~/.venvs/topfeed-docs/bin/mkdocs build --strict --site-dir /tmp/topfeed-site
```

The virtual environment and the build output are kept outside the repository here, because `.gitignore` does not list `.venv` or `site/`. If you build without `--site-dir`, the output goes to `site/` in the repository. Do not commit that folder.

The workflow `.github/workflows/docs.yml` builds the site with `--strict` and deploys it to GitHub Pages on every push to `main` that touches `docs/`, `mkdocs.yml` or the workflow itself. It can also be started by hand. In the repository settings, GitHub Pages must be set to the source "GitHub Actions".

### Conventions for these pages

- Plain English, second person for instructions.
- No en dashes or em dashes.
- Thousands with an apostrophe (5'000), dates as 05.11.2026.
- No real names, addresses or hostnames. Use `topfeed.example.com` and device names like `NB-1013`.
- Every code block has a language.
- State what is verified and what is not.
