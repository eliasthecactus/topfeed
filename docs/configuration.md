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
| `TOPFEED_IMAGE` | `ghcr.io/eliasthecactus/topfeed:latest` | Image of the application. Pin a version in production. |
| `TOPFEED_HTTPS_PORT` | `443` | Host port for HTTPS. Also passed to the application as `Tls__PublicPort`, unless `TOPFEED_PUBLIC_HTTPS_PORT` is set. |
| `TOPFEED_PUBLIC_HTTPS_PORT` | `TOPFEED_HTTPS_PORT` | HTTPS port users see, when a reverse proxy on the host owns 443 (passed as `Tls__PublicPort`). Only in `docker-compose.yml`. |
| `TOPFEED_HTTPS_BIND` | `0.0.0.0` | Host address the HTTPS port is bound to |
| `TOPFEED_BIND` | `127.0.0.1` | Host address the plain HTTP port is bound to |
| `TOPFEED_HTTP_PORT` | `8080` | Host port for plain HTTP (health checks, a reverse proxy on the host) |
| `TOPFEED_SUBNET` | `172.30.50.0/24` | Docker network of the stack |
| `TZ` | `Europe/Zurich` | Time zone of the containers. TopFeed uses it for the digest hour and for "mute alerts until" dates. |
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

### Application variables

| Variable | Default | Meaning |
| --- | --- | --- |
| `ConnectionStrings__TopFeed` | Set by the compose file, and by the all-in-one image (unix socket inside the container) | PostgreSQL connection string |
| `ASPNETCORE_ENVIRONMENT` | `Production` in the image | `Development` signs every visitor in as admin without a password and switches built-in HTTPS off. Never use it on a reachable server. |
| `LocalAdmin__Enabled` | `true` | The local administrator and the first-start setup. `false` means Entra ID only and then needs `AzureAd__ClientId`. |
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
| `AzureAd__Instance` | `https://login.microsoftonline.com/` | Entra ID authority. All `AzureAd__` settings are optional: Entra ID is a second way to sign in. |
| `AzureAd__TenantId` | empty | Tenant ID |
| `AzureAd__ClientId` | empty | Application (client) ID. Setting it switches Entra ID sign-in on. |
| `AzureAd__CallbackPath` | `/signin-oidc` | Redirect path |
| `AzureAd__SignedOutCallbackPath` | `/signout-callback-oidc` | Sign-out redirect path |
| `AzureAd__ClientCredentials__0__SourceType` | not set (`ClientSecret` in the commented example of `.env.example`) | `ClientSecret`, `StoreWithThumbprint` or `Path` |
| `AzureAd__ClientCredentials__0__ClientSecret` | empty | Client secret of the app registration |
| `DataProtection__KeyDirectory` | `/keys` in the standard image, `/data/keys` in the all-in-one image, `<content root>/.keys` otherwise | Folder of the key ring |
| `DataProtection__CertificatePath` | empty | PFX (PKCS#12) file with an RSA certificate and its key that encrypts the key ring at rest. Works in every container and with a self-signed certificate. See [Encrypting the key ring](deployment.md#encrypting-the-key-ring). |
| `DataProtection__CertificatePassword` | empty | Password of that PFX file |
| `DataProtection__CertificatePasswordFile` | empty | Path of a file with the password (container secret). Used when `DataProtection__CertificatePassword` is empty. A line break at the end is ignored. |
| `DataProtection__CertificateThumbprint` | empty | Certificate from the certificate store of the application user that encrypts the key ring at rest. It must chain to a trusted CA. Not together with `DataProtection__CertificatePath`. |
| `ForwardedHeaders__Enabled` | `false` | Trust `X-Forwarded-*` headers from a reverse proxy. Only needed with a proxy in front. The Certificates page ("Reverse proxy") does the same without a restart; TopFeed trusts what either names. |
| `ForwardedHeaders__KnownNetworks__N` | none | Trusted proxy networks (CIDR) |
| `ForwardedHeaders__KnownProxies__N` | none | Trusted proxy addresses |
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
| `Safety__HistoryDays` | `0` | Keep all history by default. A value from 1 to 36500 deletes older finished runs, action logs and field history on scheduled live runs. The settings audit and pending changes are retained. |
| `Ingest__PerAgentPerHour` | `10` | Inventory reports per agent and hour. The limits per agent count only requests with a valid agent ID and secret. |
| `Ingest__PerAddressPerHour` | `1000` | Inventory reports per client address and hour, on all ingest paths, also for requests without a valid agent credential; devices behind one NAT address share it |
| `Ingest__EnrollPerAddressPerHour` | `30` | Registrations per source address and hour |
| `Ingest__CheckInsPerAgentPerHour` | `30` | Agent check-ins per agent and hour (agents check in every 10 minutes, 6 per hour) |
| `Ingest__ExtensionDownloadsPerAgentPerHour` | `120` | Extension downloads per agent and hour (only new and changed extensions are downloaded) |
| `Ingest__CheckInPerAddressPerHour` | `20000` | Agent check-ins per client address and hour. Devices behind one NAT address or a reverse proxy without `ForwardedHeaders` share it |
| `Seed__Demo` | `false` | Create demo integrations at start. Keep `false` in production. |
| `Serilog__MinimumLevel__Default` | `Information` | Log level |

## Integrations

Edited on the **Integrations** page. Common properties of every integration:

| Property | Meaning |
| --- | --- |
| ID | Lower-case letters, digits and dashes. Cannot be changed later. Examples: `topdesk`, `intune`, `vcenter-1`. The push agent always has the ID `push-agent`. |
| Name | Display name |
| Type | TOPdesk, Push agent, Active Directory, Intune, CrowdStrike, Splashtop, vCenter, Azure, SentinelOne, Tenable OT Security. TOPdesk and the push agent exist once; the other types can be added several times (for example two vCenters). The type cannot be changed later. |
| On | Disabled integrations are not read. Their existing records stay. |
| Dry run | Holds back every write caused by data from this integration, software included. Not for TOPdesk: use the global or per-kind switches on the Dry run page. See [Dry run](dry-run.md). |
| Demo data | Uses the built-in demo fleet instead of the real system. Cannot be switched on in Production. |
| Interval | Minutes between reads, 5 to 10'080. Not for TOPdesk and the push agent: TOPdesk is read and pushed data is processed in every sync run (`Scheduler__IntervalMinutes`). |

Secrets (passwords, tokens, client secrets) are write-only. They are stored encrypted, never shown again and replaced only when you type a new value.

The side panel shows, for each type, **How to set it up with least privilege**: the account or app to create, the rights it needs and the addresses TopFeed must reach. It is open when you add an integration.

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
    | `archiveReasonId` | | Archive reason to use |

=== "Active Directory"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `server` | | DNS name of the domain controller. With LDAPS or StartTLS it must be a name in its certificate. |
    | `security` | `ldaps` | Connection security: `ldaps` (encrypted, port 636), `starttls` (encrypted, port 389) or `none` (port 389, the bind password and all data in clear text) |
    | `port` | 636 with LDAPS, 389 otherwise | |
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
    | `includeNotes` | off | Read the notes of each device as `description` (one more request per device, in batches of 20) |

=== "CrowdStrike"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | `https://api.crowdstrike.com` | API address of your Falcon cloud |
    | `clientId` | | API client |
    | `clientSecret` | | Secret |
    | `includeSoftware` | off | Read Falcon Discover applications |
    | `softwareFilter` | | Optional filter for applications |

=== "SentinelOne"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | | Address of the management console |
    | `apiToken` | | API token of a service user |
    | `decommissioned` | `keep` | `leave_out` ignores decommissioned agents |
    | `includeSoftware` | off | Read installed applications (one request per agent) |

=== "Tenable OT Security"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `baseUrl` | | Address of the web console |
    | `apiKey` | | API key of a read-only user |
    | `assets` | `all` | `ot` reads only controllers and IoT |
    | `includeModules` | off | Read the modules of a rack as devices of their own |

=== "Splashtop"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `deployment` | `cloud` | `onprem` for a Splashtop On-Prem gateway, `cloud` for the Splashtop cloud |
    | `gatewayUrl` | | On-Prem: address of the gateway's web console, https only |
    | `clientId` | | On-Prem: API client ID |
    | `clientSecret` | | On-Prem: API client secret (secret) |
    | `readInventory` | `true` | On-Prem: read serial number, hardware, operating system, domain and last user from the inventory (gateway 3.38 or later). Software is not read |
    | `baseUrl` | `https://webapi.splashtop.com` | Cloud: API address |
    | `teamId` | | Cloud: team ID |
    | `pathTemplate` | `/api/open/v1/teams/{teamId}/computers?page={page}&per_page={pageSize}` | Cloud: request path |
    | `pageSize` | 100 | Cloud |
    | `apiToken` | | Cloud: secret |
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

=== "Azure"

    | Setting | Default | Meaning |
    | --- | --- | --- |
    | `tenantId` | | Entra tenant |
    | `clientId` | | App registration with the role Reader on the subscriptions |
    | `certificatePath`, `certificateThumbprint`, `certificatePassword` | | Certificate credential |
    | `clientSecret` | | Alternative to the certificate (secret) |
    | `subscriptions` | all the app can read | IDs or names, separated by commas |
    | `excludeTag` | | Leave out VMs with this tag: a name, or `name=value` |
    | `includeScaleSets` | off | Read the VMs of scale sets with flexible orchestration |

The push agent integration has no connection settings. The mail server is configured on the Notifications page.

## Rules

Edited on the **Rules** page.

### Source priority

| Setting | Default |
| --- | --- |
| Default source order | vCenter, Azure, Push agent, Intune, CrowdStrike, SentinelOne, Active Directory, Splashtop, Tenable OT Security |
| Per field: mode | "By priority" or "Freshest wins" |
| Per field: own order, or the default order | See [Merging](merging.md#two-kinds-of-fields) |
| Staleness timeout per source | 14 days, Active Directory 45, Splashtop 30 |
| Hostname written to TOPdesk: DNS suffixes removed | empty. `*` removes any domain. See [Merging](merging.md#hostname-with-a-domain) |

### Matching

| Label in the UI | Default | Meaning |
| --- | --- | --- |
| Link threshold | 40 | Minimum score for a link by hostname |
| Weak link threshold | 0 | Minimum score for "linked by name only". Only for sources that know a device by name alone (Active Directory without a hardware ID), and only if exactly one device has the hostname. |
| Required lead | 20 | Lead over the second-best asset |
| Same domain and OU | 15 | Both domain and organisational unit are the same |
| Same model, rare | 15 | Upper bound for a model match (rare model) |
| Same model, common | 5 | Lower bound for a model match (very common model) |
| Same hardware | 10 | |
| Same OS build | 5 | |
| Same user | 10 | Compared by account name, so `DOMAIN\jdoe` and `jdoe@example.com` count as the same user |
| Same IP address | 10 | |
| Same network card | 40 | Azure, vCenter and Splashtop: another source of the asset reports the same MAC address |
| Both recently active | 15 | Asset and record both seen within the hand-over window |
| Different model | -15 | |
| Different hardware | -10 | |
| Hand-over window | 7 days | Window for "Both recently active" |
| Maximum gap | 7 days | A longer gap between the asset's last report and the record's first report is a veto |
| IP address window | 1 hour | |
| MAC address stability | 14 days | |
| Ignored serial numbers | empty | Added to the built-in placeholder list |
| Ignored MAC prefixes | empty | Added to the built-in list of virtual adapter vendors |
| Ignored hostnames (patterns) | empty | Regular expressions, added to the built-in list of generic names |
| Ignored IP ranges | empty | CIDR ranges where the same IP proves nothing, for example VPN pools |

!!! note
    Saving the rules applies them to existing data at the next sync run: every device is merged again, and records without a link or with only a weak link are matched again. Strong links (serial number, hardware ID, MAC address, manual) stay as they are.

### Inactivity

| Label in the UI | Default |
| --- | --- |
| Notebooks and desktops | 60 days |
| Phones and tablets | 45 days |
| Physical servers | 7 days |
| Virtual servers | 30 days |
| Only in TOPdesk | 30 days |
| Unknown device grace period | 3 days |
| Statuses that mean "in use" | `in use`, `in gebrauch`, `active`, `aktiv` |
| Statuses that mean "inactive" | `inactive`, `inaktiv` |
| Statuses that mean "retired" | `archived`, `archiviert`, `retired`, `disposed`, `ausgemustert` |
| Set the status in TOPdesk | off |
| Status for inactive devices | one of the "inactive" statuses |
| Status for devices seen again | one of the "in use" statuses |

With **Set the status in TOPdesk** on, TopFeed keeps the status of hardware assets in line with what the sources show:

- An asset with an "in use" status that the sources show as **inactive** (not seen for longer than the days above, or reported as disabled) gets the status for inactive devices.
- An asset that TopFeed set inactive gets the status for devices seen again as soon as a source reports it as active. A status that someone else set, even an inactive one, is left as it is; the alert "Inactive or retired device still seen" asks about it instead.
- An asset **archived** in TOPdesk that a source has reported within the days above comes out of the archive and gets the status for devices seen again: it is still in use. Being linked is not enough, a source must have reported the device. In dry run this is only planned, like the other status writes.
- Never changed: retired assets that are not archived, assets excluded from sync, devices that no source knows any more ("Only in TOPdesk" stays an alert), and statuses in none of the three lists, for example "in stock".
- Right before the write TopFeed reads the asset again. If its status changed in the meantime, nothing is written.
- A device TopFeed sets inactive raises no "Inactive device" alert. In dry run the change is only planned, and the alert stays.
- An asset someone sets back to in use while the sources still show it as inactive is set to inactive again in the next run. To keep an asset out, use the "Exclude from sync" field.

The writes have their own dry run switch, "Set assets to in use or inactive". To see first which assets would change, put that switch in dry run, then turn the setting on and look at the planned changes on the Changes page.

To keep the asset status as it is and show the activity in a field of its own instead, map the TopFeed value **Activity** to that field on the TOPdesk mapping page. Its value is `Active` or `Inactive`, by the same rule as above; a device no source knows any more is `Inactive`. For a dropdown, name its options Active and Inactive, or add a translation. When a device becomes inactive or active, the field is written in the sync run after the one that noticed it. The two can also be used together.

### Virtual machines

| Label in the UI | Default |
| --- | --- |
| Link virtual machines to | Host |
| Placement stable after | 24 hours |

### Software

On the Software catalog page, tab **Names and settings**.

| Label in the UI | Default |
| --- | --- |
| Minimum devices for agent-only software | 1 |
| Software unused after | 0 days (at once) |
| Remove from TOPdesk | Never (or Archive, Delete) |
| Remove after | 30 days |
| Archiving reason (for Archive) | empty: the `archiveReasonId` of the TOPdesk integration |
| Only software marked for removal | on |

See [Software no device has any more](software.md#software-no-device-has-any-more).

## TOPdesk mapping

Edited on the **TOPdesk mapping** page.

### Templates

There are hardware templates and one software template.

**Hardware templates.** TopFeed reads the assets of every hardware template in the list. Each entry has a name in TopFeed, the TOPdesk template (name or ID) and its own fields. Which devices belong in which template is decided by [template routing](#template-routing); one template for everything is fine too.

| Name | Default TOPdesk template |
| --- | --- |
| Computer (fallback template) | `Computer` |
| Server | `Server` |
| Phone | `Phone` |
| Tablet | `Tablet` |

**Fallback template.** Where a device goes when no routing rule holds. It also lends its fields: a template that does not map the serial number or the hostname is read with the field of the fallback template.

**Software template.** By default `Software`. Leave it empty to write no software.

**What a device is** (computer, server, phone, tablet, OT device, network device or IoT device) TopFeed takes from its data, whatever template the asset is in: the operating system, the form factor, vCenter (a VM or a host) and the device type Intune reports. The last three come only from [Tenable OT Security](sources.md#tenable-ot-security). It decides the [inactivity threshold](#inactivity) and whether server type and server role are set, and routing can test it as "Type (TopFeed)". The Devices page filters by it. A physical server whose data look like a desktop (a Linux tower without a server form factor, say) counts as a computer.

Earlier mappings are converted on first read, and where assets go does not change: up to 0.12 every template had a type and a device without a matching rule went in the first template of its type. That becomes routing ("Type (TopFeed) is server: Server"), after your own rules and without flagging, and the first computer template becomes the fallback template. A mapping of 0.2 (one template per type) is converted the same way.

### Asset-ID of new assets

Each hardware template (on its tab under **Field mapping**) and the software template (under **Special fields**) can have a pattern for the Asset-ID of the assets TopFeed creates. Below the field the page shows what the pattern gives for one of your devices or software versions.

| Template | Values | Example | Gives |
| --- | --- | --- | --- |
| Hardware | `{hostname}`, `{serial}`, `{manufacturer}`, `{model}` and every other TopFeed value of the field list | `PC-{counter:5}` | `PC-00042` |
| Software | `{product}`, `{version}`, `{publisher}` | `SW-{product} {version}` | `SW-7-Zip 24.08` |

**Writing a pattern.** Text outside braces stays as it is. In braces:

| Placeholder | Gives |
| --- | --- |
| `{hostname}` | The value. Names are not case-sensitive. |
| `{model[3]}` | The first 3 characters |
| `{serial[-6]}` | The last 6 characters |
| `{hostname[2:5]}`, `{hostname[4:]}` | The 2nd to the 5th character; from the 4th on |
| `{model\|upper}` | Filters after `\|`, applied one after another: `upper`, `lower`, `nospace`, `alnum` (letters and digits only), `word` (the first word) |
| `{hostname\|before:.}`, `{model\|after:-}` | The text before or after the first `.` or `-` |
| `{model\|replace: :_}` | Every space replaced with `_` (`replace:X` alone removes X) |
| `{model\|default:PC}` | PC when the value is empty |
| `{counter}`, `{counter:5}` | The next free number, with at least 5 digits |

A cut comes before the filters: `{manufacturer[2]|upper}` gives `HP` for "HP Inc." and `DE` for "Dell Inc."; `{hostname|before:.|upper}` gives `NB-1013` for "nb-1013.kwo.local".

**The counter.** `{counter}` counts per form: `PC-{counter:5}` has one sequence, `{manufacturer[2]|upper}-{counter:4}` one per manufacturer (HP-0001, HP-0002, DE-0001). The next number is one above the highest Asset-ID of that form in TOPdesk, over all templates and archived assets too, and above the highest TopFeed ever gave, so the number of a deleted asset is not given again. On the Devices page the proposed name shows the next free number; the number is only taken when the asset is created. Should TOPdesk refuse the Asset-ID because an asset got it in the meantime, TopFeed takes the next number (up to five tries). An existing numbering continues: with assets up to `PC-00317` in TOPdesk, the next new one is `PC-00318`.

- **Empty pattern** (the default): TOPdesk's automatic numbering when the template has it switched on, else the hostname (hardware) or "product version" (software).
- **With a pattern** the Asset-ID is sent even when the template numbers its assets.
- **A value is missing** (a machine without a serial number, say): a hardware asset gets its hostname, a software asset TOPdesk's numbering or "product version", so a pattern never gives the same Asset-ID to many assets. Add `|default:...` to use a text instead. TOPdesk needs every Asset-ID to be unique: use `{counter}` or values that are unique, like the serial number.
- A name that is too long is cut in its longest value, which then ends in "…"; the counter is never cut.
- On the Devices page the pattern only fills in the proposed name; it can be changed before the asset is created.
- Assets that exist keep their Asset-ID: the pattern applies to new assets only.

### Template routing

Routing decides which template a device belongs in. The rules are checked from top to bottom, and the first rule whose conditions all hold decides. When none holds, the device goes in the fallback template.

By default there are three rules: Type (TopFeed) is server, phone or tablet, to the template of that name; everything else goes in the fallback template, Computer. To put everything in one template, remove the rules. To split notebooks and desktops, add a template and a rule "Form factor is desktop".

A condition tests one value of the device:

| Value | Examples |
| --- | --- |
| Type (TopFeed) | computer, server, phone, tablet, OT device, network device, IoT device: what TopFeed derives from the data |
| Form factor (chassis type) | notebook, desktop, tablet, server, virtual |
| Model, Manufacturer, Operating system | `ThinkPad`, `Lenovo`, `Windows 11` |
| Virtual | yes or no |
| Device type (Intune), OU path, Domain, Hostname | `Clients/Notebooks`, `NB-` |
| Server type, Server role | virtual or bare metal; os or hypervisor |
| Reported by | a source, for example Intune |

Comparisons: is, is not, contains, does not contain, starts with, matches (regular expression), is empty, is not empty. They ignore upper and lower case. For an unknown device a condition holds when one of its records has the value.

The form factor (chassis type) is reported by the push agent, CrowdStrike and Intune. TopFeed brings them to one vocabulary: notebook, desktop, tablet, phone, server, virtual. "Laptop" (CrowdStrike, Intune) becomes notebook, "Mini Tower" becomes desktop.

Routing is used in two places:

- **New assets**: the template proposed when you create an asset on the Devices page, and the one used when an approved push agent creates its asset.
- **Existing assets**: a rule with **Flag assets that are in another template** switched on raises a **Wrong template** alert for an asset it holds for that is in another template, and the device page says so. Switched off, the rule only decides where new assets go. The default rules do not flag; new rules do. The fallback template never flags. TopFeed never moves an asset to another template.

**Try the routing** runs the routing on the page, saved or not, on the current data: how many assets a rule holds for, which would be flagged, and how many are in another template without being flagged. Nothing is changed.

### Special fields

| Purpose | Default field ID |
| --- | --- |
| Exclude from sync (yes/no) | `ignore_dynamic_sync` |
| Status (optional) | empty: TOPdesk's own `@status` |
| Mute alerts until (date) | `suppress_alerts_until` |
| Serial number | `serial` |
| Hostname | `hostname` |
| Sources (data grid, optional) | empty: not written |
| Installed software (data grid, optional) | empty: not written |
| Network (data grid, optional) | empty: not written |
| Drives (data grid, optional) | empty: not written |
| Local accounts (data grid, optional) | empty: not written |
| Software: product name | `product` |
| Software: version | `version` |
| Software: publisher | `publisher` |
| Software: installed on (data grid) | `installed_on` |
| Software: link to devices (link type, optional) | empty: no links |
| Software: remove when unused (checkbox, optional) | empty: no checkbox |
| Software: status for unused software | `unused` |
| Software: status for software in use again | empty (the status is left as it is) |
| Software: Asset-ID of new software assets | empty (see [Asset-ID of new assets](#asset-id-of-new-assets)) |

**How TopFeed writes a grid.** In TOPdesk each row of a data grid is a small asset of its own, and the asset lists the IDs of its rows. TopFeed reads the rows and columns of the grid, keeps the rows that are still right, updates a row whose key is the same but whose other values changed (a network adapter with a new IP address, say), deletes the rows no longer wanted, creates the new ones and then saves the list of rows on the asset, as the asset card does. A grid that is already right is only read. Should TOPdesk refuse to update a row, TopFeed replaces it instead. The first write of a grid creates all its rows, so it takes one request per row; after that only changes are written. Columns are found by their ID, else by their name: TOPdesk gives a column named "name" the ID `name-1`, and that works. Columns TopFeed does not know stay empty, values longer than the column are cut. In the Special fields list, choose the grid itself (its ID starts with `@gridwidgetfield_`); its title works too.

The **Sources** grid lists the systems a device is in, one row per linked record. It is off until you choose a grid field. Create a data grid field on your hardware templates with these column IDs (or names):

| Column ID | Content |
| --- | --- |
| `source` | Push agent, Intune, CrowdStrike Falcon, SentinelOne, vCenter, Azure, Active Directory, Splashtop or Tenable OT Security |
| `integration` | Name of the integration in TopFeed |
| `record_id` | ID of the record in that system |
| `name` | Name of the device as that system reports it |
| `link` | `by identifier` or `by name` (a link by name only) |
| `since` | Date TopFeed first received the record |
| `details` | Active Directory: domain and OU. vCenter: VM name, host and cluster. Azure: VM name, subscription, resource group and region. Intune: join type and management state. Also a disable reason, if any. |
| `url` | Intune: the device page. CrowdStrike: the host page of the console for your API region. vCenter: the vSphere client. Azure: the VM in the Azure portal. SentinelOne and Tenable OT Security: the console. Empty for the others. |

The grid is written only when its rows change. The last-seen date is left out on purpose, because it would cause one write per device per day. The grid has its own dry run switch, "Update the list of sources on assets". For assets that are archived or excluded from sync, nothing is written.

The **Installed software** grid lists the software of a device on its asset, as the device page in TopFeed shows it: one row per title and version, sorted by name, without the excluded titles. It is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `product` | Product name, as in the software catalog |
| `version` | Version, with the version detail of the product |
| `publisher` | Publisher |
| `source` | Source of the version: Push agent, Intune, CrowdStrike Falcon, SentinelOne or vCenter |
| `status` | `Installed`, or `Not reported since 2026-11-03` while the newest reports no longer list the software and it waits to be removed (see [When a product disappears](software.md#when-a-product-disappears)) |

As for the sources grid, dates are left out, and the grid is written only when a title, version, publisher, source or status changes. A row is known by its title and source, so a browser update changes that one row on each device that has the browser; "Version detail" on the Software catalog page (major version, say) keeps this down. Its dry run switch is "Update the list of installed software on assets". Nothing is written for archived or excluded assets.

The **Network** grid lists the network adapters of a device: one row per adapter (MAC address), physical adapters first, like the Network tab of the device page. It is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `mac` | MAC address, as `00:50:56:A2:5E:1B` |
| `type` | Ethernet, Wifi, Virtual, Vpn and so on; "(virtual)" when the source says the adapter is not physical |
| `description` | Name of the adapter, for example "Intel(R) 82574L Gigabit Network Connection" |
| `ip_addresses` | IP addresses of the adapter, separated by commas |
| `source` | Sources that report the adapter, separated by commas |
| `gateway` | Default gateways of the adapter, separated by commas |
| `dns_servers` | DNS servers the adapter uses, separated by commas |
| `dhcp` | `Yes` when the adapter takes its address from DHCP, `No` for a fixed address, empty when the source does not say |
| `network` | Network (port group) a virtual adapter is connected to, from vCenter |

When several sources report an adapter, each value comes from the best source that has it: push agent, vCenter, Azure, CrowdStrike, SentinelOne, Splashtop, Intune, Tenable OT Security, in this order. A source last seen more than 7 days before the newest one only fills what the others leave empty. Values of two sources are never mixed in one column.

| Source | What it knows about an adapter |
| --- | --- |
| Push agent (1.6 and later) | Everything except the network |
| vCenter | Name and type of the virtual adapter and its network. IP addresses, gateway, DNS servers and DHCP only while VMware Tools run; the values read last stay while the VM is off. |
| Azure | IP addresses |
| CrowdStrike Falcon | IP address and gateway of its one adapter |
| SentinelOne | Name, IP addresses and gateway |
| Tenable OT Security | IP addresses |
| Intune | The Wi-Fi adapter, without addresses |
| Splashtop | MAC addresses only. It lists the IP addresses without saying which adapter has which, so they are filled in only when there is a single adapter. |

An adapter whose type no source knows is listed as "Virtual" when its MAC address belongs to VMware, Hyper-V, VirtualBox, KVM or similar, otherwise as "Unknown". A row is known by its MAC address, so a new IP address from DHCP updates that one row. Leave out the columns you do not want: a value in a column the grid does not have causes no write. Its dry run switch is "Update the list of network adapters on assets". Nothing is written for archived or excluded assets.

<a id="the-drives-grid"></a>
The **Drives** grid lists the built-in drives of a device, one row per drive. It is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `drive` | Name of the drive: `Disk 0` (Windows), `nvme0n1` (Linux), `disk0` (macOS), `Hard disk 1` (vCenter), the name of the disk (Azure), `Drive 1` (Splashtop) |
| `model` | Model of the drive; for Azure the kind of disk, for example `Premium SSD` |
| `type` | `NVMe`, `SSD`, `HDD` or `Virtual` |
| `size` | Size, for example `932 GB`. The agent on Windows and Linux counts as the operating system does: a drive sold as 1 TB has 932 GB |
| `volumes` | Volumes on the drive, separated by commas: `C:, D:` |
| `used` | Used space of these volumes together, in steps of 5 %: `60 %` |
| `encrypted` | `Yes`, `No`, or `Partly` when some volumes of the drive are encrypted and others are not |
| `source` | Source the list comes from |

- **One source.** The same drive has another name in each source, so the list comes from one of them: the push agent, else vCenter, Azure, Splashtop. A source that was last heard from more than 30 days before the most recent one is used only when there is no other.
- **Used space** changes all the time. TopFeed shows the exact value on the Drives tab and writes it to TOPdesk in steps of 5 %. A step changes only when the value is clearly past the middle between two steps, so a drive at 62 or 63 % is not written again and again.
- **Who knows what.** Volumes, used space and encryption come from the push agent 1.7 and later. vCenter reports the volumes and used space of a running VM with VMware Tools, Azure and Splashtop only the drives and their size. Values a source does not have stay empty. While a VM is off, the values read last stay.
- **Volumes over several drives** (RAID, storage pools, LVM over several drives) are on none of the drives, and `used` stays empty there. On Linux `/boot` is left out: it is never encrypted.

A row is known by its `drive`. Leave out the columns you do not want, but keep `drive`. The dry run switch is "Update the list of drives on assets". Nothing is written for archived or excluded assets.

<a id="the-local-accounts-grid"></a>
The **Local accounts** grid lists the local accounts of a device, administrators first. It comes from push agents that collect [accounts and access](agent.md#accounts-and-access) and is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `account` | Name of the account |
| `full_name` | Full name, when the device has one |
| `can_log_on` | `Yes` or `No`: Windows, the account is enabled; Linux and macOS, it is not disabled or expired and has a shell to log on with. Empty when unknown. |
| `administrator` | `Yes` for members of Administrators (Windows), of sudo, wheel or admin, and UID 0 |
| `password_never_expires` | `Yes`, `No`, or empty when unknown (macOS, Linux without root) |
| `password_set` | Date the password was last set, `2026-11-11` |

The last logon is not in the grid: it changes with every logon and the grid would be written each time. The device page shows it on the tab "Accounts and access". A row is known by its `account`. Leave out the columns you do not want, but keep `account`. The dry run switch is "Update the list of local accounts on assets". Nothing is written for archived or excluded assets.

The **Installed on** grid is on the software template and lists the devices that have the version. Columns:

| Column ID | Content |
| --- | --- |
| `device` | Asset-ID of the device |
| `hostname` | Hostname of the device |
| `source` | Source that reports the software on the device |
| `last_seen` | When the source last reported it, as of the last time the list was written |
| `status` | `Installed`, or `Not reported since 2026-11-03`, as for the installed software |

**Rows changed by hand.** TopFeed owns the rows of the four grids. It compares them with TOPdesk about once an hour and corrects what someone changed: a deleted row comes back, a changed one gets its value again, an added one goes. The change says what was different, for example "the list was changed in TOPdesk: 1 missing, 1 changed". The dates in `last_seen` do not count as a difference. In a run, TopFeed compares the grids of at most 100 devices and 100 software assets (more from 2'400 on, so that each has its turn within a day), the longest unchecked first. With 2'000 devices and a sync every 15 minutes, each device has its turn every 5 hours. Use text columns: when TOPdesk shows a value in another form right after TopFeed wrote it (in a date column, say), that grid is compared again only after 7 days, and the log of the run says so.

**Grid columns.** TopFeed finds a column by its ID, or else by its name. Case, spaces, dashes, underscores and a plural "s" do not matter, so a column named "DNS server", "DNS-Servers" or with the ID `dns_servers` all get the DNS servers. A column that matches none of the IDs above stays empty.

**Columns added later.** After reading TOPdesk, each sync run looks at the columns of every grid you chose (on one asset that has it). When they differ from the last run, because you added or renamed a column, every asset gets its grid written again in that run. Rows that are already right are kept, and only the new values are filled in. These writes appear under pending changes with the reason "the columns of the TOPdesk grid ... changed" (for the Installed on grid: "the list was changed in TOPdesk"). The first run after updating to TopFeed 0.12.3 writes every grid once, because there are no columns from an earlier run to compare with.

These field IDs are defaults in the code. Your TOPdesk templates will have their own IDs. Use "Reload fields from TOPdesk" and pick the fields from the list.

**Status.** The field that says whether an asset is in use, in stock or retired. The status lists on the Rules page (in use, inactive, retired) compare with it, and "Set the status in TOPdesk" writes it. Leave it empty for TOPdesk's own `@status`, which is its impact status (OPERATIONAL or IMPACTED) and says nothing about use. For a dropdown, TopFeed reads the option name and compares it with the lists (case ignored); when it writes a status, it sends the ID of the option with that name. A status the dropdown does not offer is not written, and the write fails with a message. After you change the field, the next sync reads all assets again. Up to TopFeed 0.12.19 this was the setting `statusFieldId` of the TOPdesk integration; the update moves it here.

### Field mapping

Per hardware template, a list of rows. A new template starts with the fields of the first Computer template; **Copy fields** takes them from another template.

| Column | Meaning |
| --- | --- |
| TopFeed value | The merged field, for example `model`, or a [custom field](fields.md) |
| TOPdesk field | The target field ID |
| When changed in TOPdesk | "Respect manual edits" (default) or "TopFeed always wins" |
| Value translation | For dropdown fields: TopFeed value to TOPdesk option ID, for values that differ from the option name (equal names are translated by themselves) |

A TopFeed value can go into several TOPdesk fields, for example the hostname into "Hostname" and into "Asset tag": add a row for each. TopFeed reads the value back (for matching and the serial number) from the first of these rows; "Read from this field" under another row moves that one to the top. A TOPdesk field can take only one value: the page refuses to save two rows with the same TOPdesk field.

**Dropdown fields.** TOPdesk takes only the ID of one of the dropdown's options, never the text. At every sync TopFeed reads the options of the mapped fields from TOPdesk and turns the value into the option with the same name (case does not matter), or the one the value translation names. A value with no matching option is not written: the device page shows it under "Not written to TOPdesk", and the alert "Value not written to TOPdesk" names every device with that value, one alert per field and value. Add the option in TOPdesk or a translation, for example `VMware, Inc.` to the option "VMware". The next sync merges the affected devices again, writes the value and resolves the alert.

**A refused value holds back nothing else.** When TOPdesk refuses one field of an update (a wrong option, a value too long), TopFeed writes the other fields of the asset without it. The refused field shows as a failed change in the history and under "Not written to TOPdesk" on the device page, and is tried again in the next run. A failed write never stops the sync run: the run ends as "partial", the other devices are written as usual, and the change waits in the pending list. Only grids are different: after TOPdesk refused a grid write, the other writes of the same grid kind wait for the next run, see [How TopFeed writes a grid](#special-fields).

The defaults are listed under [Write-back](merging.md#write-back-and-manual-changes-in-topdesk).

## Fields

Edited on the **Fields** page: custom fields (key, name, description) and value rules. All settings and steps are described in [Custom fields and value rules](fields.md). Saving applies the rules again to all stored records at once.

## Notifications

Edited on the **Notifications** page. Defaults per alert type are in [Alerts and notifications](alerts.md#alert-types).

| Setting | Default |
| --- | --- |
| Per alert type: on | All on, except "Missing security agent" and "Manual edit in TOPdesk" |
| Per alert type: send as | E-mail |
| Per alert type: daily digest | On, except Matching conflict, Sync failure, Too many alerts at once, Push agent waiting for approval, Certificate expires |
| Recipient groups | Support, Asset managers, Security, Administrators, all empty |
| Mail server port | 587 |
| Encrypt with STARTTLS | On |
| Send digest at | 7 o'clock local time (time zone from `TZ`) |
| Incident category, operator group, caller | empty |

## Dry run

Edited on the **Dry run** page and, per integration, on the Integrations page.

| Setting | Default |
| --- | --- |
| Global dry run | On |
| Kinds kept in dry run when live | None |
| Integration dry run | On for every new integration |

## Certificates

Edited on the **Certificates** page, stored in the database, effective at once without a restart.

| Setting | Meaning |
| --- | --- |
| Server certificate | The HTTPS certificate: self-signed (renewed automatically), uploaded, or issued for a signing request created on the page. The private key is stored encrypted. |
| Trusted certificate authorities | Up to 50 CA certificates that are trusted for outbound connections in addition to the system's public authorities. |

See [Deployment](deployment.md#certificates) and [Security](security.md#trusted-certificate-authorities).

## Local administrator

The user name and a hash of the password are stored in the database. The password is chosen at the first start and changed on the **Account** page. See [Deployment](deployment.md#first-start-the-administrator).
