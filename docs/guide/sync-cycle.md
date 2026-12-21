# Concepts and the sync cycle

This page explains the data model in a few words and then walks through one sync run step by step.

## Data model

```mermaid
flowchart TD
    I["Integration<br/>for example intune"] -->|"delivers"| R["Source record<br/>one per device and integration"]
    R -->|"link: strong or weak"| D["Device<br/>equals one TOPdesk hardware asset"]
    R -.->|"no asset found"| U["Unknown device<br/>group of records"]
    R -.->|"not sure"| C["Candidate or conflict<br/>waits for an admin"]
    D --> F["Merged fields<br/>with source and reason"]
    D --> S["Effective software list"]
    D --> A["Alerts"]
    F -->|"diff"| T["TOPdesk asset fields"]
```

- An **integration** is a configured connection with an ID, a type, an interval, an on/off switch, a dry run switch and a demo data switch.
- A **source record** is what one integration knows about one device. It has a stable ID from the source (for example the Intune device ID), identifiers (serial, UUID, MAC addresses, hostname), content fields and a last-seen date.
- A **device** exists once per TOPdesk hardware asset. TopFeed creates devices only from TOPdesk assets of the hardware templates you mapped (by default Computer, Server, Phone and Tablet; any number of templates is possible). Archived assets are read too, so that retired devices can be recognised.
- A **link** connects a record to a device. Matching creates links. Admins can create and remove them by hand.

## One run, step by step

A run is one pass through the steps below. Only one run can be active at a time.

```mermaid
flowchart TD
    A["Take the run lock"] --> B["1. Read TOPdesk assets"]
    B --> C["2. Pull sources that are due"]
    C --> D["2b. Process the push queue"]
    D --> E["3. Matching"]
    E --> F["3b. Agent approvals:<br/>create requested assets,<br/>expire old requests"]
    F --> G["4. Merge and write back<br/>(all devices once a day,<br/>otherwise changed devices)"]
    G --> H["5. Publish software to TOPdesk"]
    H --> I["6. Evaluate alerts"]
    I --> J["7. Send notifications"]
    J --> K["Store run result,<br/>release the lock"]
```

### 1. Read TOPdesk

By default TopFeed reads all assets of the mapped hardware templates, including archived ones. With optional incremental reads, scheduled runs request changes since the previous read with a five-minute overlap. A full read reconciles removals at least daily while syncs are running. Assets that leave the mapped inventory because their template is no longer mapped retain their history and links but are excluded from matching and publishing until they return. An asset that was deleted in TOPdesk keeps its history only: its records are free again, and its MAC addresses, software list and hypervisor links are removed, so an asset created again for the same machine starts clean. For every asset it creates or updates a device and stores:

- the asset ID, name, template, status and the archived flag
- the current values of the fields that TopFeed maintains
- the serial number and hostname fields used for matching
- the "exclude from sync" flag (values `true`, `1`, `yes` or `ja` count as set)
- the "mute alerts until" date

A new asset, or an asset whose serial or hostname changed, causes all unlinked records to be matched again in this run.

The run needs an enabled TOPdesk integration. Without one the run fails at this step.

### 2. Pull sources

Each pull source (Active Directory, Intune, CrowdStrike, Splashtop, vCenter, Azure, SentinelOne, Tenable OT Security) has its own interval. In a scheduled run, TopFeed reads only the sources whose interval has elapsed since their last attempt (with one minute of tolerance). A manual run reads all enabled sources, or only the one you chose.

A source that fails does not stop the run. The failure is counted on the integration, the run ends as "partial", and the records of that source stay as they were. See [outage handling](./merging.md#source-outage).

Records that a source no longer returns are not deleted at once. A missing record is removed only if the source result was complete and at most 5 % of its records (at least one) are missing, or after it was missing in two runs in a row. An incomplete result never deletes anything.

### 2b. Push queue

Push agents do not wait for a run. Their inventory is validated when it arrives and stored in a queue. The run takes the queue in batches of 500. If an agent sent several payloads since the last run, only the newest one is processed and the others are marked as superseded. Processed queue entries are deleted after 7 days.

### 3. Matching

Every new or changed record, and every record without a link, goes through the matching steps described in [Matching](./matching.md). The result is one of:

- a strong link to a device
- a weak link ("linked by name only")
- a candidate or a conflict that waits for an admin
- no match: the record becomes part of an unknown device (records from Active Directory and Splashtop join the unknown device with the same hostname)
- out of scope: personal devices and non-persistent VDI are ignored

Matching runs up to three passes, because one new link can make another record matchable (for example through a shared device ID).

### 3b. Agent approvals

If an admin approved a push agent with the option "Create the TOPdesk asset in the next sync run", the asset is created here. Its Asset-ID follows the template's [Asset-ID pattern](../admin/asset-ids.md) when one is set; otherwise it comes from the template's automatic numbering in TOPdesk when that is switched on, else it is the hostname. The same holds for assets created on the Devices page. While dry run holds it back it stays on the [pending changes](./dry-run.md#pending-changes) list and is created in the first run that may write it. Enrolment requests that have had no contact for 30 days are removed.

### 4. Merge and write back

For every device that changed since the last run, TopFeed:

1. merges the field values from the linked records ([Merging](./merging.md))
2. classifies the device from its data (type, server type, server role) and checks [template routing](../admin/template-routing.md): a flagging rule that puts the asset in another template raises a "Wrong template" alert
3. updates the effective software list ([Software](./software.md))
4. compares the merged values with the TOPdesk asset and plans an update for the fields that differ
5. reconciles the relation between a virtual machine and its host or cluster
6. sends the planned changes through the [dry run](./dry-run.md) gate

Devices whose asset is archived or carries the "exclude from sync" flag are merged for display but never written. Right before a real write the asset is read again from TOPdesk, so a flag set a minute ago is respected.

#### Daily re-merge

Merging is normally driven by changes. Some effects depend only on time passing, for example a source becoming stale or a software title reaching its removal age. For that reason all devices are merged again once every 24 hours. The time of the last full re-merge is stored in the settings table of the database (key `daily_remerge_state`), so it survives a restart.

### 5. Software publish

The software catalog is written to TOPdesk: one software asset per product and version, with a list of the devices it is installed on. Details are in [Software](./software.md).

### 6. Alerts

The alert rules are evaluated for all devices, unknown devices, open candidates and integrations. New alerts are created, alerts whose condition has gone are resolved automatically. See [Alerts](./alerts.md).

### 7. Notifications

Immediate notifications are sent, and the daily digest if its hour has come.

### Run result

| Status | Meaning |
| --- | --- |
| `ok` | All steps finished, no failed action. |
| `partial` | A source reported warnings or incomplete data, a guard paused changes, or an action failed. |
| `failed` | The run could not finish, for example because TOPdesk could not be read. |

Every run is listed on the **Sync runs** page with its trigger (`scheduled`, `manual` for the API, `manual (UI)`), counters and log.

## Scheduling

A background scheduler starts a run every 15 minutes by default (`Scheduler:IntervalMinutes`), the first one 10 seconds after start (`Scheduler:StartDelaySeconds`). You can switch it off with `Scheduler:Enabled=false` and trigger runs yourself.

The scheduler tick and the source intervals are two different things:

| Setting | Where | Effect |
| --- | --- | --- |
| Scheduler interval | Application configuration | How often a run starts. Push data, matching, merging and alerts happen in every run. |
| Integration interval | Integrations page, per integration (5 to 10'080 minutes) | How often that source is read. A source with 240 minutes is read in every 16th run at a 15 minute tick. |

> [!NOTE]
> **Example**
>
> With the demo defaults, TOPdesk is read every 15 minutes, Intune, CrowdStrike, SentinelOne, vCenter and Azure every 60 minutes, Active Directory, Splashtop and Tenable OT Security every 240 minutes. Push data is processed every 15 minutes.

## Run lock

Two runs must never work at the same time. TopFeed uses two locks:

1. a lock inside the process, so that the scheduler and a manual trigger cannot overlap
2. a PostgreSQL advisory lock on a dedicated connection, so that a second application instance on the same database cannot run either

If a run is requested while another is active, it is skipped with the message "another run is in progress" or "another TopFeed instance is running a sync". Nothing is queued.

> [!WARNING]
> Do not run two application containers against the same database. The lock prevents double runs, but the admin UI and the scheduler are not designed for more than one instance.

## The Sync runs page

Path `/runs`. Every run with start, duration, trigger, status and counters. Opening a run shows its log, including the error of a failed source. Filters by result and integration. While a sync runs, the top of the page shows its current step and a progress bar, as on the Dashboard.
