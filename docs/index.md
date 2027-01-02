# TopFeed documentation

TopFeed keeps the hardware and software assets in TOPdesk in line with what your device sources report. It collects inventory from several systems, works out which records describe the same device, merges the values field by field, writes the result to TOPdesk and raises an alert where a person should look. A new installation starts in **dry run**: TopFeed records what it would do and changes nothing.

![Home page with demo data](./assets/dashboard.png)

> [!WARNING]
> **Read this first**
>
> TopFeed has been used in one real environment so far. Some connectors were only tested with sample data. See [Status and known limitations](./status.md) before you plan a rollout.

## Where to start

| You want to | Start here |
| --- | --- |
| Get TopFeed running | [Installation](./install/installation.md), then [First sign-in](./install/first-sign-in.md) and [HTTPS](./install/https.md) |
| Connect your systems | [Sources at a glance](./sources/overview.md) and [Integrations](./admin/integrations.md) |
| Decide what goes where in TOPdesk | [TOPdesk mapping](./admin/topdesk-mapping.md) and [Template routing](./admin/template-routing.md) |
| Install the agent on devices | [How the push agent works](./agent/overview.md), then [Windows](./agent/install-windows.md) or [Linux and macOS](./agent/install-linux-macos.md) |
| Find a page in the web app | [Finding your way around](./guide/overview.md) |
| Find a device, a user or an address | [Search](./guide/search.md) |
| See what came in lately: assets, DNS names, software | [New in the inventory](./guide/new-in-the-inventory.md) |
| Ask an AI assistant about your devices | [AI assistants](./guide/ai-assistants.md) |
| Know why a record was linked, or was not | [Matching](./guide/matching.md) |
| Know why a field has a certain value | [Merging](./guide/merging.md) |
| Understand an alert | [Alerts](./guide/alerts.md) |
| Go live safely | [Dry run and changes](./guide/dry-run.md#going-live) |
| Fix a problem | [Troubleshooting](./install/troubleshooting.md), [Push agent troubleshooting](./agent/troubleshooting.md), [Questions and answers](./guide/questions.md) |

## The sections

**Install and operate** is for whoever runs the container: installation, variables, certificates, reverse proxy, backups, upgrades and monitoring.

**Using TopFeed** is for the people who work with it every day: devices, matching, merging, software, alerts and dry run.

**Sources** has one page per system TopFeed reads: what it delivers, the rights it needs and its settings.

**Push agent** covers the script on the devices: installing it, rolling it out, approving devices and updating it.

**Administration** covers the settings pages of the web app: TOPdesk mapping, rules, fields, notifications, keys and certificates.

**Developers** describes the HTTP API and how to work on TopFeed itself.

## The big picture

```mermaid
flowchart LR
    subgraph Sources
        PA["Push agent scripts<br/>Windows, Linux, macOS"]
        AD["Active Directory"]
        IN["Intune"]
        CS["CrowdStrike Falcon"]
        VC["vCenter"]
        MORE["& more"]
    end

    subgraph TopFeed
        ING["Ingest API<br/>and queue"]
        PULL["Pull adapters"]
        REC[("Source records")]
        MATCH["Matching"]
        MERGE["Merging"]
        SW["Software catalog"]
        AL["Alerts"]
        DRY{"Dry run?"}
        UI["Admin UI"]
    end

    TD[("TOPdesk<br/>asset management")]
    MAIL["E-mail"]

    PA -->|"HTTPS push"| ING
    AD --> PULL
    IN --> PULL
    CS --> PULL
    MORE --> PULL
    VC --> PULL
    ING --> REC
    PULL --> REC
    TD -->|"read assets"| MATCH
    REC --> MATCH
    MATCH --> MERGE
    MERGE --> SW
    MERGE --> AL
    MERGE --> DRY
    SW --> DRY
    AL --> DRY
    DRY -->|"live"| TD
    DRY -->|"live"| MAIL
    DRY -->|"dry"| UI
```

In one sentence per building block:

| Building block | What it does |
| --- | --- |
| **Sources** | Deliver records. One record is "what one source knows about one device". Push agents send data to TopFeed. All other sources are read by TopFeed. |
| **Devices** | One device in TopFeed corresponds to one hardware asset in TOPdesk. Devices are created from TOPdesk assets only, never from source data alone. |
| **Matching** | Links each record to a device, using device IDs, serial number, MAC address and, as a last step, hostname with supporting evidence. |
| **Merging** | Picks one value per field from the linked records, by source priority or by freshness. |
| **Write-back** | Compares the merged values with TOPdesk and updates only the fields that differ. |
| **Software** | Builds a list of installed software per device and maintains one TOPdesk software asset per product and version. |
| **Sources list** | Optionally writes a grid to each hardware asset that lists the systems the device is in, with details and links. |
| **Alerts** | Flags unknown devices, conflicts, failures, and every device whose TOPdesk status (in use, inactive, retired) does not fit what the sources show. |
| **Notifications** | Send alerts as e-mail or TOPdesk incident, either at once or as a daily digest. |
| **Dry run** | A switch in front of every write. In dry run the planned change is stored and shown, nothing is sent. |

## Terms

| Term | Meaning |
| --- | --- |
| Integration | A configured connection: TOPdesk or one of the sources. Each has an ID such as `intune` or `vcenter-1`. The mail server is set under Notifications. |
| Record | The data one integration holds about one device, for example one Intune managed device. |
| Device | The TopFeed counterpart of one TOPdesk hardware asset. |
| Link | The assignment of a record to a device. A link is strong, or weak ("linked by name only"). |
| Candidate | A possible link that TopFeed is not sure about. An admin decides. |
| Unknown device | A group of records that clearly belong together but have no TOPdesk asset. |
| Superseded record | An older record of the same integration on the same device. It is ignored. |
| Run | One pass of the sync cycle. |

## Technology

- .NET 10, ASP.NET Core
- Blazor Server admin UI with Fluent UI Blazor
- EF Core with PostgreSQL 17
- Shipped as two container images: the application alone, or the application and PostgreSQL in one container. Built-in HTTPS, a local administrator, and optional sign-in with Active Directory or Entra ID for the people and groups you choose.

## Where this documentation lives

You can read it in two places with the same content: inside the web app under *Documentation*, and on the web at <https://eliasthecactus.github.io/topfeed/>. The copy in the web app always matches the version you are running and needs no internet access.
