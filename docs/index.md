# TopFeed

TopFeed is a middleware that keeps the hardware and software assets in TOPdesk in line with what your device sources actually report.

It collects inventory data from several places, works out which records describe the same physical or virtual device, merges the values field by field, and writes the result to the matching TOPdesk asset. On the way it raises alerts for things a human should look at, for example a device that reports data but has no asset, or a retired asset that is still online.

Every write can run in **dry run**: TopFeed then records what it would do and changes nothing. A new installation starts in dry run.

!!! warning "Read this first"
    TopFeed has not been run against real systems yet. All adapters were tested against built-in demo data and recorded sample responses. See [Status and known limitations](status.md) before you plan a rollout.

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

## Technology

- .NET 10, ASP.NET Core
- Blazor Server admin UI with Fluent UI Blazor
- EF Core with PostgreSQL 17
- Shipped as two container images: the application alone, or the application and PostgreSQL in one container. Built-in HTTPS, a local administrator and optional Entra ID sign-in.

## How to read these docs

| If you want to | Read |
| --- | --- |
| Understand what happens in a sync run | [Concepts and the sync cycle](concepts.md) |
| Know what each source delivers and what "disabled" means there | [Sources](sources.md) |
| Understand why a record was or was not linked to an asset | [Matching](matching.md) |
| Understand why a field has a certain value | [Merging](merging.md) |
| Understand the software list of a device | [Software inventory](software.md) |
| Know which alerts exist and who receives them | [Alerts and notifications](alerts.md) |
| Go live safely | [Dry run](dry-run.md) |
| Roll out the agent script | [Push agent](agent.md) and [Enrolment and approval](agent-enrolment.md) |
| Find a button or a page | [Admin UI guide](ui.md) |
| Install, back up and upgrade | [Deployment](deployment.md) |
| Look up a setting | [Configuration reference](configuration.md) |
| Call an HTTP endpoint | [API reference](api.md) |
| Review the security model | [Security](security.md) |
| Build and test the code | [Development](development.md) |
| See worked examples | [FAQ and scenarios](faq.md) |

## Terms used throughout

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
