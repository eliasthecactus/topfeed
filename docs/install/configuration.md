# Configuration variables

TopFeed has two kinds of configuration:

| Kind | Where | Changed how | Takes effect |
| --- | --- | --- | --- |
| **Application configuration** | Environment variables (the `.env` file of the compose stack) or `appsettings.json` | Edit and restart the container | At start |
| **Settings** | Database, edited in the admin UI | Settings pages, admin role | From the next run, no restart |

Every change made in the admin UI is written to the audit log with the old and the new value. Secrets are masked there.

ASP.NET Core configuration keys use `:` in `appsettings.json` and `__` in environment variables. `Scheduler:IntervalMinutes` is `Scheduler__IntervalMinutes` in `.env`.

## Stack variables (compose only)

| Variable | Default | Meaning |
| --- | --- | --- |
| `TOPFEED_IMAGE` | `ghcr.io/eliasthecactus/topfeed:latest` | Image of the application. Pin a version in production. |
| `TOPFEED_HTTPS_PORT` | `443` | Host port for HTTPS. Also passed to the application as `Tls__PublicPort`, unless `TOPFEED_PUBLIC_HTTPS_PORT` is set. |
| `TOPFEED_PUBLIC_HTTPS_PORT` | `TOPFEED_HTTPS_PORT` | HTTPS port users see, when a reverse proxy on the host owns 443 (passed as `Tls__PublicPort`). Only in `docker-compose.yml`. |
| `TOPFEED_HTTPS_BIND` | `0.0.0.0` | Host address the HTTPS port is bound to |
| `TOPFEED_BIND` | `127.0.0.1` | Host address the plain HTTP port is bound to |
| `TOPFEED_HTTP_PORT` | `8080` | Host port for plain HTTP (health checks, a reverse proxy on the host) |
| `TOPFEED_SUBNET` | `172.30.50.0/24` | Docker network of the stack |
| `TZ` | `Europe/Zurich` | Time zone of the containers: the times on the pages, in alerts and in exports, the digest hour, "mute alerts until" dates and the backup time. The compose files set the default. With `docker run` or a compose file of your own, set it yourself: without it the times on the pages are in UTC. |
| `POSTGRES_DB` | `topfeed` | Database name |
| `POSTGRES_USER` | `topfeed` | Database user |
| `POSTGRES_PASSWORD` | none, required | Database password. No `;`. A literal `$` is written `$$`. |
| `BACKUP_DIR` | `./backups` | Host folder for backups |
| `BACKUP_TIME` | `02:30` | Daily backup time |
| `BACKUP_RETENTION_DAYS` | `14` | Days to keep backups |
| `TOPFEED_DOMAIN` | `localhost` | DNS name for the bundled Caddy proxy |
| `ACME_EMAIL` | empty | Contact address for the certificate authority (bundled Caddy) |
| `PROXY_HTTP_PORT`, `PROXY_HTTPS_PORT` | `80`, `443` | Host ports of the bundled Caddy proxy |

`docker-compose.full.yml` (all-in-one image) uses `TOPFEED_IMAGE` (default `ghcr.io/eliasthecactus/topfeed-full:latest`), `TOPFEED_HTTPS_PORT`, `TOPFEED_HTTP_PORT`, `TZ`, `TOPFEED_HOSTNAMES` (passed as `Tls__Hostnames`) and `TOPFEED_PUBLIC_URL` (passed as `Agent__PublicUrl`).

## Application variables

| Variable | Default | Meaning |
| --- | --- | --- |
| `ConnectionStrings__TopFeed` | Set by the compose file, and by the all-in-one image (unix socket inside the container) | PostgreSQL connection string |
| `ASPNETCORE_ENVIRONMENT` | `Production` in the image | `Development` signs every visitor in as admin without a password and switches built-in HTTPS off. Never use it on a reachable server. |
| `LocalAdmin__Enabled` | `true` | The local administrator and the first-start setup. `false` switches the local accounts off. It needs Active Directory or Entra ID, set up on the page [Sign-in](../admin/sign-in.md) or with `AzureAd__ClientId`; without one of them TopFeed does not start. |
| `LocalAdmin__SetupWindowMinutes` | `5` | Minutes after start in which the administrator password can be chosen. 1 to 60. |
| `LocalAdmin__Reset` | `false` | `true` removes the local administrator at start, so the setup opens again. For a forgotten password. Remove it afterwards. |
| `LocalAdmin__Password` | empty | Creates the local administrator at start with this password, without the browser setup. Only while no administrator exists: a password changed later is never replaced. At least 12 characters; an unusable value is reported in the log and the browser setup stays available. Together with `LocalAdmin__Reset=true` it sets the password again at every start. |
| `LocalAdmin__PasswordFile` | empty | Path of a file with the password (container secret). Used when `LocalAdmin__Password` is empty. A line break at the end is ignored. |
| `LocalAdmin__Username` | `admin` | User name for the administrator created from `LocalAdmin__Password`. |
| `DevAuth__Enabled` | `true` | Development only: `false` switches the automatic admin sign-in off, so the local administrator is used as in Production. |
| `Tls__Enabled` | `true` outside Development, `false` in Development | Built-in HTTPS. With `false` the application listens on plain HTTP only. |
| `Tls__HttpsPort` | `8443` | HTTPS port the application listens on |
| `Tls__HttpPort` | `8080` | Plain HTTP port the application listens on (redirects to HTTPS, except `/health/*`) |
| `Tls__PublicPort` | not set | The HTTPS port clients use from outside, for example `443`. Target of the redirect from plain HTTP. Without it the redirect goes to the listening port. |
| `Tls__Hostnames` | empty | Names and IP addresses for the self-signed certificate, separated by commas. The host of `Agent__PublicUrl`, the machine name, `localhost`, `127.0.0.1` and `::1` are always included. A name that is not a valid host name or IP address is left out with a warning in the log. The names also count as known host names for the agent scripts (see `Agent__PublicUrl`). |
| `ASPNETCORE_HTTP_PORTS` | `8080` in the image | Only used when built-in HTTPS is off: the plain HTTP port |
| `AzureAd__Instance` | `https://login.microsoftonline.com/` | Entra ID authority. All `AzureAd__` settings are optional: you can set Entra ID up on the page [Sign-in](../admin/sign-in.md) instead. |
| `AzureAd__TenantId` | empty | Tenant ID. Counts until Entra ID is changed and saved on the page Sign-in. |
| `AzureAd__ClientId` | empty | Application (client) ID. Setting it switches Entra ID sign-in on, until it is changed and saved on the page Sign-in. |
| `AzureAd__ClientSecret` | empty | Optional: to search people and groups on the page Sign-in. Counts together with the client ID above. |
| `AzureAd__CallbackPath` | `/signin-oidc` | Redirect path |
| `AzureAd__SignedOutCallbackPath` | `/signout-callback-oidc` | Sign-out redirect path |
| `DataProtection__KeyDirectory` | `/keys` in the standard image, `/data/keys` in the all-in-one image, `<content root>/.keys` otherwise | Folder of the key ring |
| `DataProtection__CertificatePath` | empty | PFX (PKCS#12) file with an RSA certificate and its key that encrypts the key ring at rest. Works in every container and with a self-signed certificate. See [Encrypting the key ring](./key-ring.md). |
| `DataProtection__CertificatePassword` | empty | Password of that PFX file |
| `DataProtection__CertificatePasswordFile` | empty | Path of a file with the password (container secret). Used when `DataProtection__CertificatePassword` is empty. A line break at the end is ignored. |
| `DataProtection__CertificateThumbprint` | empty | Certificate from the certificate store of the application user that encrypts the key ring at rest. It must chain to a trusted CA. Not together with `DataProtection__CertificatePath`. |
| `ForwardedHeaders__Enabled` | `false` | Trust `X-Forwarded-*` headers from a reverse proxy. Only needed with a proxy in front. The Certificates page ("Reverse proxy") does the same without a restart; TopFeed trusts what either names. |
| `ForwardedHeaders__KnownNetworks__N` | none | Trusted proxy networks (CIDR) |
| `ForwardedHeaders__KnownProxies__N` | none | Trusted proxy addresses |
| `NetworkAccess__Enabled` | `true` | `false` ignores the rules of the page [Network access](../admin/network-access.md), so that every address can reach every part. The way back in when the rules keep everybody out. `true` alone limits nothing: the page does. |
| `Agent__PublicUrl` | empty | Address written into the agent scripts. Without it the address of the request is used, but only when its host name is known: `localhost`, the machine name, a name from `Tls__Hostnames`, a name in the server certificate, or the host of an address on the Agent deployment page. Under any other name the downloaded script contains no address and needs `-Server` or `--server` (the commands on the Agent deployment page always pass it). |
| `Scheduler__Enabled` | `true` | Run sync cycles automatically |
| `Scheduler__IntervalMinutes` | `15` | Minutes between runs |
| `Scheduler__StartDelaySeconds` | `10` | Delay before the first run after start |
| `Topdesk__IncrementalReads` | `false` | Read changed hardware on scheduled runs using the TOPdesk modification date filter. Verify the filter on your instance before enabling. Manual runs and the first run after 24 hours or a scope change fetch a full inventory. Before each field write TopFeed fetches the asset: if it differs from the stored copy, nothing is written in that run, the stored copy is updated from the fetched asset, and the next run plans with it. If the asset is gone or has moved to another template, the next scheduled read is a full one. |
| `Safety__SerialPercent` | `10` | Pause automatic writes when replacements of nonempty serial numbers exceed this percentage of unarchived devices in scope. |
| `Safety__RemovalPercent` | `50` | Pause when drops in installation counts across software versions reach this percentage of the previous total. Additions to other versions do not offset removals. |
| `Safety__Creates` | `100` | Pause at this many proposed live software and approved agent asset creations in one run. |
| `Safety__SoftwareRemovals` | `10` | Pause at this many software assets to be archived or deleted in one run. |
| `Safety__AbsentPercent` | `20` | Fail the TOPdesk read when a full read misses more than this percentage (and at least 10) of the known assets of the mapped templates. Guards against a read that returns only part of the inventory. Raise it for one run after deleting many assets on purpose; `100` switches the check off. |
| `Safety__HistoryDays` | `90` | Days to keep finished sync runs and the actions they planned or did (the History tab of the Changes page). This and the next three are applied at the end of every scheduled run, also in dry run. `0` keeps everything, at most `36500`. The audit log, pending changes, alerts and what each device looks like now are never deleted by age. |
| `Safety__FieldHistoryDays` | `180` | Days to keep the field changes of a device (its History tab). When only `Safety__HistoryDays` is set, that value counts here too. |
| `Safety__DeletedRecordDays` | `365` | Days to keep a source record after its source stopped reporting it. |
| `Safety__TrendDays` | `1095` | Days to keep the trends for [Excel and Power BI](../guide/excel-and-power-bi.md#trends). |
| `Backup__BeforeMigration` | `true` | Save the database before a new version changes it. See [Upgrading](./upgrading.md#the-backup-before-an-upgrade). |
| `Backup__Directory` | `/data/backups` in the all-in-one image, `/backups` in the compose stack, otherwise empty | Folder for that backup. Empty: no backup, only a warning in the log. The three newest are kept. |
| `Backup__PgDump` | `pg_dump` | Program that writes it. Both images contain the one of PostgreSQL 17; it must not be older than your server. |
| `Ingest__PerAgentPerHour` | `10` | Inventory reports per agent and hour. The limits per agent count only requests with a valid agent ID and secret. |
| `Ingest__PerAddressPerHour` | `1000` | Inventory reports per client address and hour, on all ingest paths, also for requests without a valid agent credential; devices behind one NAT address share it |
| `Ingest__EnrollPerAddressPerHour` | `30` | Registrations per source address and hour |
| `Ingest__CheckInsPerAgentPerHour` | `30` | Agent check-ins per agent and hour (agents check in every 10 minutes, 6 per hour) |
| `Ingest__ExtensionDownloadsPerAgentPerHour` | `120` | Extension downloads per agent and hour (only new and changed extensions are downloaded) |
| `Ingest__CheckInPerAddressPerHour` | `20000` | Agent check-ins per client address and hour. Devices behind one NAT address or a reverse proxy without `ForwardedHeaders` share it |
| `Reporting__PageSize` | `5000` | Rows per answer of the feed for [Excel and Power BI](../guide/excel-and-power-bi.md). The programs load the next rows by themselves. |
| `Reporting__RequestsPerAddressPerMinute` | `1200` | Requests to that feed per client address and minute |
| `Assistants__RequestsPerAddressPerMinute` | `300` | Requests of [AI assistants](../guide/ai-assistants.md) per client address and minute |
| `AssetCard__RequestsPerAddressPerMinute` | `600` | Requests to the [card inside TOPdesk](../admin/topdesk-card.md) per client address and minute |
| `Dashboards__RequestsPerAddressPerMinute` | `300` | Requests to [dashboards behind a link](../guide/dashboards.md#links) per client address and minute. A screen needs one to six. |
| `Proxies__EnrollPerAddressPerHour`, `Proxies__RequestsPerAddressPerMinute`, `Proxies__AgentRequestsPerAddressPerMinute` | `30`, `1200`, `3000` | Limits for [integration proxies](../admin/integration-proxies.md#configuration) |
| `Seed__Demo` | `false` | Create demo integrations at start. Keep `false` in production. |
| `Serilog__MinimumLevel__Default` | `Information` | Log level |
