# Configuration reference

TopFeed has two kinds of configuration:

| Kind | Where | Changed how | Takes effect |
| --- | --- | --- | --- |
| **Application configuration** | Environment variables (the `.env` file of the compose stack) or `appsettings.json` | Edit and restart the container | At start |
| **Settings** | Database, edited in the admin UI | Settings pages, admin role | From the next run, no restart |

Every change made in the admin UI is written to the audit log with the old and the new value. Secrets are masked there.

## Application configuration

ASP.NET Core configuration keys use `:` in `appsettings.json` and `__` in environment variables. `Scheduler:IntervalMinutes` is `Scheduler__IntervalMinutes` in `.env`.

### Stack variables (compose only)

| Variable | Default | Meaning |
| --- | --- | --- |
| `TOPFEED_IMAGE` | `topfeed:local` | Image tag of the application |
| `TOPFEED_BIND` | `127.0.0.1` | Host address the application port is bound to |
| `TOPFEED_HTTP_PORT` | `8080` | Host port of the application |
| `TOPFEED_SUBNET` | `172.30.50.0/24` | Docker network of the stack |
| `TZ` | `Europe/Zurich` | Time zone of the containers |
| `POSTGRES_DB` | `topfeed` | Database name |
| `POSTGRES_USER` | `topfeed` | Database user |
| `POSTGRES_PASSWORD` | none, required | Database password. No `;`. A literal `$` is written `$$`. |
| `BACKUP_DIR` | `./backups` | Host folder for backups |
| `BACKUP_TIME` | `02:30` | Daily backup time |
| `BACKUP_RETENTION_DAYS` | `14` | Days to keep backups |
| `TOPFEED_DOMAIN` | `localhost` | DNS name for the bundled Caddy proxy |
| `ACME_EMAIL` | empty | Contact address for the certificate authority (bundled Caddy) |
| `PROXY_HTTP_PORT`, `PROXY_HTTPS_PORT` | `80`, `443` | Host ports of the bundled Caddy proxy |

### Application variables

| Variable | Default | Meaning |
| --- | --- | --- |
| `ConnectionStrings__TopFeed` | Set by the compose file | PostgreSQL connection string |
| `ASPNETCORE_ENVIRONMENT` | `Production` in the image | `Development` enables the local admin and demo behaviour. Never use it on a reachable server. |
| `ASPNETCORE_HTTP_PORTS` | `8080` | Port the application listens on |
| `AzureAd__Instance` | `https://login.microsoftonline.com/` | Entra ID authority |
| `AzureAd__TenantId` | empty | Tenant ID |
| `AzureAd__ClientId` | empty | Application (client) ID. Required outside Development. |
| `AzureAd__CallbackPath` | `/signin-oidc` | Redirect path |
| `AzureAd__SignedOutCallbackPath` | `/signout-callback-oidc` | Sign-out redirect path |
| `AzureAd__ClientCredentials__0__SourceType` | `ClientSecret` in `.env.example` | `ClientSecret`, `StoreWithThumbprint` or `Path` |
| `AzureAd__ClientCredentials__0__ClientSecret` | empty | Client secret of the app registration |
| `DataProtection__KeyDirectory` | `/keys` in the image, `<content root>/.keys` otherwise | Folder of the key ring |
| `DataProtection__CertificateThumbprint` | empty | Certificate that encrypts the key ring at rest |
| `ForwardedHeaders__Enabled` | `false` in code, `true` in `.env.example` | Trust `X-Forwarded-*` headers from the proxy |
| `ForwardedHeaders__KnownNetworks__N` | none | Trusted proxy networks (CIDR) |
| `ForwardedHeaders__KnownProxies__N` | none | Trusted proxy addresses |
| `Agent__PublicUrl` | empty | Address written into the agent scripts. Without it the address of the request is used. |
| `Scheduler__Enabled` | `true` | Run sync cycles automatically |
| `Scheduler__IntervalMinutes` | `15` | Minutes between runs |
| `Scheduler__StartDelaySeconds` | `10` | Delay before the first run after start |
| `Ingest__PerAgentPerHour` | `10` | Inventory reports per agent and hour |
| `Ingest__EnrollPerAddressPerHour` | `30` | Registrations per source address and hour |
| `Seed__Demo` | `false` | Create demo integrations at start. Keep `false` in production. |
| `Serilog__MinimumLevel__Default` | `Information` | Log level |

## Integrations

Edited on the **Integrations** page. Common properties of every integration:

| Property | Meaning |
| --- | --- |
| ID | Lower-case letters, digits and dashes. Cannot be changed later. Examples: `topdesk`, `intune`, `vcenter-1`. |
| Name | Display name |
| Type | TOPdesk, Push agent, Active Directory, Intune, CrowdStrike, Splashtop, vCenter |
| On | Disabled integrations are not read. Their existing records stay. |
| Dry run | Holds back every write caused by data from this integration. See [Dry run](dry-run.md). |
| Demo data | Uses the built-in demo fleet instead of the real system. Cannot be switched on in Production. |
| Interval | Minutes between reads, 5 to 10'080 |

Secrets (passwords, tokens, client secrets) are write-only. They are stored encrypted, never shown again and replaced only when you type a new value.

Type-specific settings:

=== "TOPdesk"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | | HTTPS address of TOPdesk |
    | `username` | | Operator login |
    | `applicationPassword` | | Application password of that operator (secret) |
    | `requestsPerSecond` | 5 | Throttle |
    | `maxConcurrency` | 4 | Parallel requests |
    | `pageSize` | 100 | Assets per page |
    | `assetFields` | | Extra asset fields to read |
    | `statusFieldId` | `@status` | Field that holds the asset status |
    | `archiveReasonId` | | Archive reason to use |

=== "Active Directory"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `server` | | Domain controller, reached by LDAPS |
    | `port` | 636 | |
    | `baseDn` | | Search base |
    | `filter` | `(objectCategory=computer)` | LDAP filter |
    | `bindDn` | | Account for the bind |
    | `password` | | Secret |

=== "Intune"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `tenantId` | | Entra tenant |
    | `clientId` | | App registration with Graph application permissions to read managed devices |
    | `certificatePath`, `certificateThumbprint`, `certificatePassword` | | Certificate credential |
    | `clientSecret` | | Alternative to the certificate (secret) |
    | `includeSoftware` | off | Read discovered apps |
    | `softwareReportTimeoutMinutes` | 15 | Wait time for the report export |

=== "CrowdStrike"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | `https://api.crowdstrike.com` | API address of your Falcon cloud |
    | `clientId` | | API client |
    | `clientSecret` | | Secret |
    | `includeSoftware` | off | Read Falcon Discover applications |
    | `softwareFilter` | | Optional filter for applications |

=== "Splashtop"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | `https://webapi.splashtop.com` | API address |
    | `teamId` | | Team ID |
    | `pathTemplate` | `/api/open/v1/teams/{teamId}/computers?page={page}&per_page={pageSize}` | Request path |
    | `pageSize` | 100 | |
    | `apiToken` | | Secret |
    | `csvPath` | | Read a CSV export from this path instead of the API |

=== "vCenter"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | | vCenter address |
    | `username` | | Account with a read-only role |
    | `password` | | Secret |
    | `validateCertificate` | `true` | Check the TLS certificate |
    | `hostHardwareViaSoap` | `false` | Read ESXi serial, vendor and model through SOAP |
    | `excludeVmNameRegex` | `^vCLS` | VMs to skip |
    | `parallelism` | 4 | Parallel VM requests, 1 to 16 |

The push agent integration has no connection settings. The mail server is configured on the Notifications page.

## Rules

Edited on the **Rules** page.

### Source priority

| Setting | Default |
| --- | --- |
| Default source order | vCenter, Push agent, Intune, CrowdStrike, Active Directory, Splashtop |
| Per field: mode | "By priority" or "Freshest wins" |
| Per field: own order, or the default order | See [Merging](merging.md#two-kinds-of-fields) |
| Staleness timeout per source | 14 days, Active Directory 45, Splashtop 30 |

### Matching

| Label in the UI | Default | Meaning |
| --- | --- | --- |
| Link threshold | 40 | Minimum score for a link by hostname |
| Weak link threshold | 0 | Minimum score for "linked by name only" |
| Required lead | 20 | Lead over the second-best asset |
| Same domain / OU | 15 | |
| Same model (exact) | 15 | Upper bound for a model match (rare model) |
| Similar model | 5 | Lower bound for a model match (very common model) |
| Same hardware | 10 | |
| Same OS build | 5 | |
| Same user | 10 | |
| Same IP address | 10 | |
| Seamless hand-over | 15 | Asset and record both seen within the hand-over window |
| Different model | -15 | |
| Different hardware | -10 | |
| Hand-over window | 7 days | |
| Maximum gap | 7 days | A longer gap between the asset's last report and the record's first report is a veto |
| IP address window | 1 hour | |
| MAC address stability | 14 days | |
| Ignored serial numbers | empty | Added to the built-in placeholder list |
| Ignored MAC prefixes | empty | Added to the built-in list of virtual adapter vendors |
| Ignored hostnames (patterns) | empty | Regular expressions, added to the built-in list of generic names |
| Ignored IP ranges | empty | CIDR ranges where the same IP proves nothing, for example VPN pools |

!!! note
    The help texts for "Same model (exact)" and "Similar model" in the UI describe exact and family matches. In the code the two numbers are the upper and lower bound of one model score that depends on how common the model is in your fleet.

### Inactivity

| Label in the UI | Default |
| --- | --- |
| Notebooks and desktops | 60 days |
| Phones and tablets | 45 days |
| Physical servers | 7 days |
| Virtual servers | 30 days |
| Only in TOPdesk | 30 days (stored, not used by the rule at the moment) |
| Unknown device grace period | 3 days |
| Statuses that mean "in use" | `in use`, `in gebrauch`, `active`, `aktiv` |
| Statuses that mean "inactive" | `archived`, `inactive`, `inaktiv`, `disposed`, `ausgemustert` |

### Relations and software

| Label in the UI | Default |
| --- | --- |
| Link virtual machines to | Host |
| Placement stable after | 24 hours |
| Minimum devices for agent-only software | 2 |
| Software unused after | 90 days |

## TOPdesk mapping

Edited on the **TOPdesk mapping** page.

### Templates

| Kind | Default template (name or ID) |
| --- | --- |
| Computer | `Computer` |
| Server | `Server` |
| Phone | `Phone` |
| Tablet | `Tablet` |
| Software | `Software` |

### Special fields

| Purpose | Default field ID |
| --- | --- |
| Exclude from sync (yes/no) | `ignore_dynamic_sync` |
| Mute alerts until (date) | `suppress_alerts_until` |
| Serial number | `serial` |
| Hostname | `hostname` |
| Software: product name | `product` |
| Software: version | `version` |
| Software: publisher | `publisher` |
| Software: installed on (data grid) | `installed_on` |
| Software: status for unused software | `unused` |

These field IDs are defaults in the code. Your TOPdesk templates will have their own IDs. Use "Reload fields from TOPdesk" and pick the fields from the list.

### Field mapping

Per hardware template, a list of rows:

| Column | Meaning |
| --- | --- |
| TopFeed value | The merged field, for example `model` |
| TOPdesk field | The target field ID |
| When changed in TOPdesk | "Respect manual edits" (default) or "TopFeed always wins" |
| Value translation | For dropdown fields: TopFeed value to TOPdesk option ID |

The defaults are listed under [Write-back](merging.md#write-back-and-manual-changes-in-topdesk).

## Notifications

Edited on the **Notifications** page. Defaults per alert type are in [Alerts and notifications](alerts.md#alert-types).

| Setting | Default |
| --- | --- |
| Per alert type: on | All on, except "Missing security agent" and "Manual edit in TOPdesk" |
| Per alert type: send as | E-mail |
| Per alert type: daily digest | On, except Matching conflict, Sync failure, Too many alerts at once, Push agent waiting for approval |
| Recipient groups | Support, Asset managers, Security, Administrators, all empty |
| Mail server port | 587 |
| Encrypt with STARTTLS | On |
| Send digest at | 7 o'clock local time |
| Incident category, operator group | empty |

## Dry run

Edited on the **Dry run** page and, per integration, on the Integrations page.

| Setting | Default |
| --- | --- |
| Global dry run | On |
| Kinds kept in dry run when live | None |
| Integration dry run | On for every new integration |
