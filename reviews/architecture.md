# TopFeed: Architecture Review

| | |
|---|---|
| Reviewed document | `spec.md`, Draft v0.2 (2026-12-09) |
| Reviewer role | Senior .NET architect |
| Date | 09.12.2026 |
| Verdict | Domain thinking is strong (matching rules, "never guess", ignore flag, dry-run). The technical scaffolding around it is sized for a product, not for a single-org tool with 5'000 devices. Cut the scaffolding, close three real gaps (device merge, TOPdesk API facts, ingest identity), and ship read-only value in weeks, not months. |

---

## 0. Things to fix before anything else

1. **.NET 9 is out of support.** .NET 9 is an STS release (not LTS, as the spec says). Its support ended on 10.11.2026. Start on **.NET 10 (LTS, supported until Nov 2028)**. EF Core 10 / Npgsql 10 accordingly.
2. **PostgreSQL 18** if you can choose: native `uuidv7()`, better JSONB and async I/O. On 16/17, generate IDs in the app with `Guid.CreateVersion7()`; that works fine.
3. **Spec contradiction on software scope:** 4.3.3 says "create a TOPdesk software asset for every non-excluded version", rollout phase 2 says "curated allow-list". Decide for **allow-list** (see section 1).
4. **Rate limit "60 requests/min per key"** breaks if all 5'000 agents share one ingest key (which is what will happen). Rate-limit per `agent_id` / client IP, not per key.

---

## 1. Over-engineered vs. under-specified

### 1.1 Over-engineered (cut or defer)

| Spec item | Problem | Recommendation |
|---|---|---|
| Clean Architecture with 6 projects (`Domain`, `Application`, `Infrastructure`, `Api`, `Worker`, `Admin`) | Single instance, single deployable, one team. Six projects means six places to look and a lot of interface-for-the-sake-of-it plumbing. `Api`, `Worker` and `Admin` must run in one process anyway (in-process triggers, shared DB context config). | **3 production projects + 2 test projects** (section 2.1). |
| Admin UI for everything (field mapping, regex rules, OUI blocklist, priorities, per-field overrides, ownership mode, SMTP, digest modes) | This is 60 % of the UI effort and these settings change a few times per year. A Blazor editor for regex rules is a bug farm. Config audit trail (7) is then needed only because config lives in the DB. | **v1: config in `appsettings.*.json` / YAML in Git** (reviewed via PR = audit trail for free). Blazor UI v1 = read-only status page + match-candidate resolution + dry-run report. Move individual settings into the UI only when someone actually asks. |
| Secrets via Data Protection, write-only UI fields, test-connection buttons | Reinvents a secret store. | Environment variables / Key Vault / Windows credential store via standard configuration providers. Test-connection = a CLI command or a health check. |
| `device_field_values` with one physical row per (device, field, source) + `is_winner` + partial unique index | ~5'000 x 15 x 6 = 450k rows that are a *derived* view of the source snapshots. Keeping `is_winner` consistent under concurrent updates is exactly the kind of state that drifts. | Store the **normalized snapshot per source record** (`normalized jsonb`) and compute the merge **in memory** as a pure function. Persist only the result (`device_state`: winning value + source + timestamp + reason per field) and the history of winner changes. Rule change = re-run merge, no migration of derived rows. Provenance requirement is fully met. |
| Transactional outbox of individual TOPdesk write operations | Operation-based outbox for a *state sync* is the wrong model: queued ops go stale, must be ordered, deduplicated and compacted. | **Desired-state reconciliation** with a coalescing "dirty device" queue (section 2.4). Idempotent by construction, which is what principle 1.2 "Idempotent" actually wants. |
| AD `uSNChanged` delta + daily full run | 5'000 computer objects = a few seconds of LDAP paging. | Full pull every run. Same for Splashtop and CrowdStrike host lists. |
| Intune "delta query where available" | As far as I know `managedDevices` has no delta support in Graph v1.0 anyway. 5'000 devices = 5 pages. | Full pull. |
| mTLS **or** API key **plus** subnet scoping **plus** per-key rate limit | Three auth mechanisms to build, test and support. | Pick one. Pragmatic: **one ingest API key** (rotatable, two active at a time) + per-agent rate limit. Only go mTLS if Intune already deploys device certificates (SCEP/PKCS); then it is the better option because it also gives you device identity (see 1.2). |
| Notifications: immediate/digest per type, re-notify intervals, "resolved" mails, TOPdesk incident as alternative channel | Two delivery channels and a mode matrix. | v1: **one daily digest mail per recipient group** + immediate only for `sync_failure` and `match_conflict`. Decide mail vs. incident (open question 5) and build only that one. |
| Per-field priority overrides **and** per-source priority **and** per-source timeouts **and** per-device-class inactivity thresholds **and** per-catalog-entry version granularity | Every knob multiplies test cases and support questions ("why did X win?"). | Keep the concepts, but hard-code sensible defaults in a single `MergePolicy` class / config section. A per-field priority list (`hostname: [ad, intune, push_agent, ...]`) is the only override you need; it replaces the global priority entirely. |
| < 15 min full merge (NFR 9.1) | Not a requirement worth stating: all 5'000 devices with their source snapshots fit in a few hundred MB of RAM; a full in-memory merge takes seconds. | Replace with: "TOPdesk write throughput within API limits" (that is the real bottleneck). |
| `device_class` + `topdesk_template` + `lifecycle_state` incl. `pending_topdesk` | Overlapping state; see the anchor proposal below which removes `pending_topdesk`. | Derive class/template; keep `lifecycle_state` small. |

### 1.2 Under-specified (must be closed before or during M1)

1. **Device merge is missing.** This is the biggest logical gap. Step 4 creates a `pending_topdesk` device for every unmatched record. Example: CrowdStrike delivers `NB-123` without usable serial (happens with some VMs and older hosts) → pending device A. Push agent delivers the same machine with serial → no match on A (no serial) → pending device B. Supporter creates the TOPdesk asset → links to B. A stays an orphan forever and generates `unknown_device` / `ghost_device` alerts. The spec has no operation to merge two `devices` rows, re-point records, and recompute.
   **Proposal: make the TOPdesk asset the identity anchor.** Since TopFeed never creates hardware assets, a "device" only becomes real when it exists in TOPdesk. Model:
   - `devices` = 1:1 with TOPdesk hardware assets (created by the TOPdesk read job only).
   - Source records link to a device or stay **unlinked** (`device_id null`). No `pending_topdesk` devices.
   - Matching runs record → device, using the device's *aggregated* identifiers (serial from TOPdesk and from all linked records, all matchable MACs of linked records, external IDs). So once the push record links via serial, the CrowdStrike record can link via MAC or AID on the next pass.
   - Unlinked records are **clustered** (by serial/MAC/external ID) only for the `unknown_device` alert, so one physical machine produces one alert, not three.
   - Every TOPdesk read re-runs matching for all unlinked records (cheap at this size).
   This removes the merge problem instead of solving it.
2. **Strong external IDs are underused.** The spec treats Entra/AD IDs only as hostname corroboration. They are deterministic links:
   - Intune `azureADDeviceId` = Entra `deviceId` = AD `objectGUID` for hybrid-joined devices.
   - Let the **push agent report the local IDs of the other tools**: CrowdStrike AID (registry, `HKLM\SYSTEM\CrowdStrike\...\AG`), Intune MDM device ID (enrollment registry keys), Entra device ID (`dsregcmd /status`), AD `objectGUID`, Splashtop client ID if readable. Then the push record is the "Rosetta stone" and most cross-source links are exact, no heuristics needed.
   - Add a matching **step 0b: external ID match (confidence 100)** before serial.
3. **TOPdesk API facts.** Everything in 4.3/4.5 depends on things nobody has verified: custom field names per template (open question 1), whether the asset API supports reading a single field cheaply for the live ignore check, link vs. data grid (question 2), throughput / rate limits of the on-prem or SaaS instance, whether assets have any concurrency token (they do not, as far as I know, so "respect_manual" must be implemented by comparing against the last value *we* pushed, which the spec implies but should state). **Do a 2-day TOPdesk API spike first.**
4. **Ingest identity / trust.** Payloads are "untrusted", yet a client with the shared key can send any `agent_id`, serial and hostname and thereby hijack another device's fields in TOPdesk. Minimum rules: a sticky-bound `agent_id` whose serial changes → do not re-match automatically, raise `match_conflict`; never let a push record *create* a link to a device that already has a different active push record. Long-term: per-device client certificates.
5. **"Record no longer returned" semantics for pull sources.** Marking records `is_deleted` after a pull needs a guard: only after a *complete, successful* run, and only if the record count did not drop by more than X % (same idea as 4.3.1 for software). Otherwise one broken API page deletes half the fleet.
6. **`last_seen` semantics differ per source and are not comparable.** AD `lastLogonTimestamp` lags by up to ~14 days by design; Intune `lastSyncDateTime` is reliable; CrowdStrike `last_seen` is near-real-time; Splashtop "online" is a state, not a timestamp. Inactivity and timeouts must be defined per source with this in mind (AD timeout should be > 14 days, default 14 is too tight).
7. **Intune software inventory.** `detectedApps` is app → devices, not device → apps; per-device calls for 5'000 devices are slow and throttled. Use the **Intune reports export API** (`AppInvRawData` export job, CSV) once per day instead. Specify this.
8. **Software normalization rules ownership.** Who maintains the regex rules and the allow-list? Without a named owner, software sync will rot within months. Make it explicit.
9. **Personal data (Swiss revDSG/nDSG).** `last_user_upn`, IPs and raw payloads are personal data. Retention (180 days raw payload) and purpose need a line in the spec and probably a note to the DPO. Store only the *latest* raw payload per record (as 3.3 says) and drop the "180 days" statement for it, or define a separate payload archive table.
10. **Ignore flag check frequency.** "Live right before a write batch" is right, but specify: one TOPdesk read per device write (cheap at our volume) instead of a batch concept.
11. **Push agent itself** is not specified (language, deployment, update mechanism, how it collects BIOS password state, Linux support). It is a separate deliverable with its own effort; see plan.

---

## 2. How to implement

### 2.1 Solution structure

```
TopFeed.sln
  src/
    TopFeed.Core/            # no infrastructure deps; pure, heavily unit-tested
      Model/                    # SourceRecord, Identifiers, FieldValue, NetworkAdapter, SoftwareItem
      Normalization/            # SerialNormalizer, MacClassifier, HostnameNormalizer, SoftwareNameNormalizer
      Matching/                 # DeviceMatcher, MatchIndex, MatchResult, RecordClusterer
      Merging/                  # FieldMerger, MergePolicy, MergedDevice (+ provenance)
      Software/                 # EffectiveSoftwareCalculator, VersionGranularity
      Reconciliation/           # TopdeskDiff (desired vs. last pushed vs. current)
      Alerts/                   # AlertRules: inactive, ghost, topdesk_only, agent_gap
    TopFeed.Infrastructure/
      Persistence/              # TopFeedDbContext, configurations, migrations, queue repos
      Sources/                  # AdAdapter, IntuneAdapter, CrowdStrikeAdapter, SplashtopAdapter, TopdeskReadAdapter
      Topdesk/                  # TopdeskClient (read + write)
      Notifications/            # MailKit sender, digest renderer
    TopFeed.Host/            # ONE process: ASP.NET Core
      Api/                      # /api/v1/ingest/device, health, admin endpoints
      Jobs/                     # BackgroundServices (see 2.3)
      Admin/                    # Blazor Server + MudBlazor (status, candidates, dry-run report)
      Program.cs
  tests/
    TopFeed.Core.Tests/      # xUnit, table-driven matching/merge tests, Verify snapshots
    TopFeed.IntegrationTests/# Testcontainers PostgreSQL, WireMock.Net for TOPdesk/Graph/Falcon
  agent/                        # push agent (PowerShell + scheduled task is enough for Windows; bash for Linux)
```

Rules: `Core` references nothing but the BCL. `Infrastructure` references `Core`. `Host` references both. No MediatR, no AutoMapper, no repository-per-entity layer over EF Core.

### 2.2 Key interfaces and pipeline

Canonical record every adapter produces:

```csharp
public sealed record SourceRecord(
    SourceKey Source,                 // enum: PushAgent, Ad, Intune, CrowdStrike, Splashtop, Topdesk
    string RecordId,                  // stable source ID
    DateTimeOffset? LastSeen,         // source-reported activity
    Identifiers Ids,                  // Serial, EntraDeviceId, AdObjectGuid, CrowdStrikeAid, IntuneId, SplashtopId, Hostname
    IReadOnlyDictionary<FieldKey, FieldValue> Fields,  // FieldValue(object? Value, DateTimeOffset? SourceUpdatedAt)
    IReadOnlyList<NetworkAdapter> Adapters,
    SoftwareReport? Software,         // null = "no software data"; Items + IsComplete
    DisableSignal? Disabled);         // AD disabled, Intune retired, Falcon hidden
```

```csharp
public interface ISourceAdapter            // pull sources
{
    SourceKey Key { get; }
    IAsyncEnumerable<SourceRecord> FetchAllAsync(CancellationToken ct); // full snapshot
    Task<HealthCheckResult> CheckAsync(CancellationToken ct);
}

public interface ISoftwareInventoryAdapter // separate cadence (Intune export, Falcon Discover)
{
    SourceKey Key { get; }
    IAsyncEnumerable<(string RecordId, SoftwareReport Report)> FetchAsync(CancellationToken ct);
}

public interface ITopdeskClient
{
    IAsyncEnumerable<TopdeskAsset> GetHardwareAssetsAsync(CancellationToken ct);
    Task<TopdeskAsset?> GetAssetAsync(string unid, CancellationToken ct);           // live ignore/value check
    Task UpdateAssetFieldsAsync(string unid, IReadOnlyDictionary<string, object?> fields, CancellationToken ct);
    Task<string> CreateSoftwareAssetAsync(SoftwareAssetSpec spec, CancellationToken ct);
    Task SetLinksAsync(string hardwareUnid, IReadOnlySet<string> softwareUnids, CancellationToken ct);
}

// Pure domain services (Core):
public sealed class DeviceMatcher   { MatchResult Match(SourceRecord r, MatchIndex index); }
public sealed class FieldMerger     { MergedDevice Merge(IReadOnlyList<LinkedRecord> records, MergePolicy p, DateTimeOffset now); }
public sealed class TopdeskDiff     { TopdeskChangeSet Compute(MergedDevice desired, PushedState lastPushed, TopdeskAsset current, FieldMapping map); }
```

Pipeline stages (same for pull and push, only the entry differs):

| # | Stage | Where | Output |
|---|---|---|---|
| 1 | **Fetch** (pull adapter) / **Accept** (ingest API stores raw payload in `ingest_queue`, returns 202) | Infrastructure / Host | raw data |
| 2 | **Normalize** to `SourceRecord` (serial blocklist, MAC classification, hostname, OS family) | Core | `SourceRecord` |
| 3 | **Upsert snapshot** into `source_records` (`normalized jsonb`, `content_hash`). Unchanged hash → only bump `last_received_at`, stop. | Infrastructure | changed records |
| 4 | **Resolve identity**: sticky link, else `DeviceMatcher` against in-memory `MatchIndex` (built per run from devices + linked records). Ambiguous → `match_candidates`. | Core (logic), Infra (persist) | link / candidate |
| 5 | **Mark dirty**: `INSERT INTO device_dirty ... ON CONFLICT DO NOTHING` | Infrastructure | coalesced work item |
| 6 | **Merge** all linked, non-timed-out records of the device → `device_state` + `device_field_history` | Core + Infra | desired state |
| 7 | **Reconcile to TOPdesk**: live read of asset (ignore flag + current values), `TopdeskDiff`, write or (dry-run) log to `dry_run_changes` | Host job | TOPdesk updated, `topdesk_pushed_state` updated |

After a pull run completes successfully: records of that source not seen in the run → `is_deleted = true` (with the drop-percentage guard) → their devices marked dirty.

### 2.3 Job scheduling: plain `BackgroundService`, no Quartz/Hangfire

At 7 jobs, one instance, and intervals of minutes to hours, a scheduler framework buys nothing but a dependency and its own tables.

- One `ScheduledJob` base class: `PeriodicTimer` for intervals, **Cronos** for the two daily cron jobs (02.00, 07.00, in `Europe/Zurich`).
- Each run writes a `sync_runs` row (start, end, status, counts, error). That table *is* the job dashboard; show it in the Blazor status page.
- **Single-instance guard:** one session-level `pg_try_advisory_lock(<app constant>)` held by a `LeaderService` on a dedicated connection. Jobs only run while the lock is held. This protects against an accidental second instance (blue/green deploy, someone starting the Windows service twice). Per-job advisory locks as in spec 8 are fine too, but one leader lock is simpler and covers the continuous workers as well.
- **Manual trigger** from the Admin UI: in-process `Channel<JobTrigger>` (same process), no DB polling needed.
- Continuous workers (ingest processing, TOPdesk reconcile) use `LISTEN/NOTIFY` as a wake-up hint plus a 30 s fallback poll. Optional; a 5 s poll is also perfectly fine at this volume.

Why not Hangfire: its PostgreSQL storage is a community package, the dashboard needs its own auth integration, and recurring-job semantics (missed runs, retries of whole jobs) do not fit a full-snapshot sync better than a simple loop. Why not Quartz: clustering features you explicitly do not need. Revisit only if you ever run multiple instances.

### 2.4 Queue and "outbox" design in PostgreSQL

Two queues, both simple tables, both consumed with `FOR UPDATE SKIP LOCKED`.

**Ingest queue** (push agent, at-least-once, ordered per agent):

```sql
create table ingest_queue (
  id              uuid primary key,              -- uuidv7, also the ingest_id returned
  agent_id        uuid not null,
  collected_at    timestamptz not null,
  received_at     timestamptz not null default now(),
  payload         jsonb not null,
  status          text not null default 'pending', -- pending | done | failed | superseded
  attempts        int not null default 0,
  next_attempt_at timestamptz not null default now(),
  last_error      text,
  unique (agent_id, collected_at)                -- idempotency from spec 5.2
);
create index on ingest_queue (next_attempt_at) where status = 'pending';
```

Worker: `select ... where status='pending' and next_attempt_at <= now() order by id limit 50 for update skip locked`, process each in its own transaction, mark `done` / back off. If a newer payload for the same `agent_id` is already processed → `superseded`. Delete `done` rows after 7 days (the normalized snapshot lives in `source_records`).

**Dirty-device queue** (replaces the operation outbox):

```sql
create table device_dirty (
  device_id       uuid primary key references devices(id),
  reason          text not null,
  enqueued_at     timestamptz not null default now(),
  attempts        int not null default 0,
  next_attempt_at timestamptz not null default now(),
  last_error      text
);
```

- Any change (stage 5) does `insert ... on conflict (device_id) do nothing`. Ten source updates for one device collapse into one reconcile.
- It is written **in the same transaction** as the snapshot/link change, so you keep the transactional guarantee the spec wants from an outbox.
- The reconcile worker locks a batch with `skip locked`, merges, reads TOPdesk live, diffs against `topdesk_pushed_state (device_id, field_key, value, pushed_at)`, writes, updates pushed state, deletes the queue row. On failure: increment attempts, exponential backoff via `next_attempt_at`; after N attempts keep it and raise `sync_failure`.
- `respect_manual`: if `current TOPdesk value != last pushed value` (and last pushed exists), a human changed it → skip field, log conflict.
- Software assets: a third, implicit queue is just a query: `software_versions` that are effective, allow-listed and have `topdesk_software_asset_id is null`. The reconcile job creates them first, then device links. No table needed.
- Backlog metric for health = `count(*) from device_dirty` + oldest `enqueued_at`.

Retries/429 handling sits in the `HttpClient` pipeline (`Microsoft.Extensions.Http.Resilience`), plus a **global concurrency limiter** for TOPdesk (e.g. max 4 parallel requests) so the job never DoSes TOPdesk.

### 2.5 Data model changes (compared to spec section 3)

| Spec | Proposal |
|---|---|
| `devices` incl. `pending_topdesk` rows | `devices` 1:1 with TOPdesk hardware assets; `topdesk_asset_id not null unique` |
| `device_source_records` | Rename `source_records`; add `normalized jsonb`, `content_hash bytea`, `external_ids jsonb` (GIN index) ; keep `raw_payload` (latest only) |
| `device_field_values` | Drop. Replace with `device_state (device_id pk, fields jsonb, merged_at)` where `fields` = `{ field: { value, source, source_updated_at, reason } }` |
| `device_field_history` | Keep (append-only, winner changes) |
| `outbox` | Replace with `device_dirty` + `topdesk_pushed_state` |
| `network_adapters` | Keep, but can also live inside `normalized`; a separate table is only needed for the MAC index. Keep it, it makes MAC lookups and "MAC on > 1 device" trivial. |
| `settings`, config audit | Drop in v1 (config in Git) |
| new | `dry_run_changes (run_id, device_id, field, old, new, reason)` for the go-live report |

Use **EFCore.NamingConventions** (snake_case), `jsonb` columns mapped to owned types / `JsonDocument`, and raw SQL (`FromSql`, `ExecuteSql`) for the queue statements. Do not fight EF Core for `skip locked`.

---

## 3. Recommended NuGet packages

| Purpose | Package | Note |
|---|---|---|
| EF Core + PostgreSQL | `Npgsql.EntityFrameworkCore.PostgreSQL` (10.x) | |
| snake_case naming | `EFCore.NamingConventions` | |
| PG tracing | `Npgsql.OpenTelemetry` | |
| Entra ID auth (Admin UI) | `Microsoft.Identity.Web`, `Microsoft.Identity.Web.UI` | |
| Graph / Intune | `Azure.Identity` + typed `HttpClient` | Graph SDK (`Microsoft.Graph`) is very large for 3 endpoints; acceptable if you prefer typed models. |
| CrowdStrike | typed `HttpClient` (OAuth2 client credentials) | No official .NET SDK. |
| Splashtop | typed `HttpClient` | Verify which API your Splashtop edition exposes. |
| TOPdesk | typed `HttpClient` (optionally `Refit`) | |
| LDAP | `System.DirectoryServices.Protocols` (Windows host) or `Novell.Directory.Ldap.NETStandard` (Linux container, fully managed) | S.DS.Protocols on Linux needs `libldap` in the image and is fiddly with LDAPS certificates. |
| Resilience | `Microsoft.Extensions.Http.Resilience` | Polly v8 under the hood; honours `Retry-After`. |
| Cron parsing | `Cronos` | |
| SMTP | `MailKit` | `System.Net.Mail.SmtpClient` is not recommended for new code. |
| Logging | `Serilog.AspNetCore`, `Serilog.Sinks.Console`, `Serilog.Sinks.File` (or Seq/OTLP sink) | |
| Telemetry | `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Instrumentation.AspNetCore`, `OpenTelemetry.Instrumentation.Http`, `OpenTelemetry.Exporter.OpenTelemetryProtocol` | |
| Health checks | `AspNetCore.HealthChecks.NpgSql` | |
| Admin UI | `MudBlazor` | |
| Input validation | `FluentValidation` (or built-in validation in .NET 10 minimal APIs) | |
| Built-in, no package | Rate limiting (`Microsoft.AspNetCore.RateLimiting`), `Guid.CreateVersion7()`, `PhysicalAddress` for MACs, ProblemDetails, OpenAPI (`Microsoft.AspNetCore.OpenApi`) | |
| Tests | `xunit.v3`, `Testcontainers.PostgreSql`, `WireMock.Net`, `Verify.XunitV3`, `Shouldly` or `AwesomeAssertions` | FluentAssertions v8+ is commercially licensed. |

**Explicitly not:** MediatR and AutoMapper (both moved to commercial licensing, and unnecessary here), Hangfire, Quartz.NET, MassTransit, a separate message broker.

---

## 4. Phased implementation plan

Guiding idea: the **read-only discrepancy report and orphan/ghost alerts deliver most of the business value with zero write risk**. The spec puts orphan alerts last (phase 3); I would put them first. TOPdesk writes come after trust in matching is established; software comes last.

Effort in person-days (PD) for one experienced .NET developer who knows the sources. Excludes waiting time for API credentials and firewall rules (often the real critical path).

| Milestone | Content | PD | Value delivered |
|---|---|---|---|
| **M0 Spikes and skeleton** | TOPdesk API spike (fields per template, ignore flag, links vs. data grid, rate limits, write test on test instance). Falcon Discover license check. Solution skeleton, DB, migrations, CI, Testcontainers, config, logging, leader lock, `sync_runs`. | 5 | Open questions 1, 2, 3, 7 answered with facts |
| **M1 Read-only unified view** | Adapters: TOPdesk read, Intune, CrowdStrike, AD. Normalization, matching (external IDs, serial, MAC), anchor model, merge, `device_state`. Discrepancy report (HTML/CSV via admin endpoint): unlinked records, conflicts, field differences TOPdesk vs. merged. | 18 | First consolidated fleet view; data cleanup in TOPdesk can start immediately |
| **M2 Alerts** | `unknown_device` (clustered), `topdesk_only`, `ghost_device`, `device_inactive`, `sync_failure`; dedup, daily digest via MailKit. Splashtop adapter. | 7 | Ghost agents and licences cleaned up, orphans retired. Measurable savings |
| **M3 Push ingest** | Ingest API, auth, validation, rate limit, `ingest_queue` worker. Push agent v1 (PowerShell, scheduled task, reports external IDs of other tools; Linux script). | 8 (+5 agent) | Hardware/security fields (BitLocker, TPM, Secure Boot) and Rosetta-stone IDs |
| **M4 TOPdesk hardware writes** | `device_dirty`, reconcile worker, field mapping, live ignore check, `respect_manual`, dry-run table + report, pilot filter. Hostname corroboration (step 3). | 10 | Asset fields in TOPdesk maintained automatically (the original goal) |
| **M5 Admin UI (minimal)** | Blazor: status page (`sync_runs`, backlog, health), match candidates (link/split/dismiss), dry-run report viewer. Entra login. | 6 | Admins operate without SQL |
| **M6 Software** | Software normalization rules, catalog, allow-list, Intune export API, Falcon Discover, push software; effective list, TOPdesk software assets and links/data grid, "unused" status. | 14 | Software inventory in TOPdesk for curated products |
| **M7 Hardening and handover** | Retention jobs, dashboards/alerts on metrics, runbook, backup/restore test, security review, documentation. | 5 | Operable by someone other than the author |
| **Subtotal** | | **73 + 5** | |
| Contingency (20 %) | API surprises, data quality tuning loops with IT support | 15 | |
| **Total** | | **~93 PD** (approx. 4.5 months for one person, ~3 months with two) | |

First real value (M0 to M2): ~30 PD, about 6 to 7 weeks. Configurable-everything Admin UI from spec section 7 is **not** in this plan; budget another 10 to 15 PD if it is still wanted after M5.

---

## 5. Top 5 risks

| # | Risk | Impact | Mitigation |
|---|---|---|---|
| 1 | **TOPdesk API limits and modelling unknowns** (template-specific custom fields, ignore flag field, link API throughput, no concurrency token, SaaS rate limits) | Write design (M4, M6) may need rework; initial software link load could take days or hit limits | M0 spike on a TOPdesk test instance; global concurrency limiter; batch initial load at night; prefer data grid or allow-list to keep link count small |
| 2 | **Wrong merges or split identities** (hostname reuse after reimaging, generic VM serials, swapped mainboards, docks, cloned VMs with identical IDs) | Corrupt data written into TOPdesk, loss of trust in the tool, hard to undo | Anchor model, external-ID matching, no hostname-only matches, dry-run with sign-off by IT support, `device_field_history` + `topdesk_pushed_state` to roll back field values |
| 3 | **Software sync floods TOPdesk** (thousands of software assets and ~1M links; assets are never deleted by design) | TOPdesk becomes unusable for software, cleanup is manual and slow | Allow-list only (not "everything not excluded"), version granularity default major.minor, pilot on 20 products, named owner for rules |
| 4 | **Alert fatigue at go-live** (hundreds of `unknown_device`, `hostname_uncorroborated`, `topdesk_only` on day 1) | Support ignores the mails; the "escalate instead of guess" principle silently fails | Initial backlog delivered as one report and worked off as a project, not as mails; caps per digest; clustering; enable alert types one at a time |
| 5 | **Source semantics and access** (AD `lastLogonTimestamp` lag, Falcon Discover not licensed, Splashtop API limits, Graph throttling, LDAPS from a Linux container, firewall/credential lead times) plus **single-developer bus factor** | False inactivity alerts, missing software data, schedule slips; tool dies when the author leaves | Per-source timeouts tuned to semantics, license check in M0, request credentials in week 1, keep the code boring (3 projects, no frameworks), runbook and tests as part of the definition of done |

---

## 6. Points I agree with and would keep unchanged

- "Never create hardware assets", "never merge on weak evidence", ignore flag honoured everywhere.
- Serial blocklist incl. "appears on more than N devices", MAC classification (locally administered, docks, OUI blocklist). This is the part most implementations get wrong; the spec gets it right.
- Full-state software reports with the empty-list guard.
- Sticky binding with re-validation on serial change.
- Mandatory dry-run before go-live, pilot group rollout.
- Health endpoints split into live/ready/detailed.
- Push ingest decoupled via queue and 202.
