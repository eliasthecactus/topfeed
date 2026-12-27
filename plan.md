# TopFeed: Implementation Plan

Based on `spec.md` v0.3 and the three reviews in `reviews/`. Effort in person-days (PD) for one experienced .NET developer; waiting times for credentials and firewall rules are excluded (often the real critical path: request them in week 1).

## 0. Status (27.12.2026)

Built, tested and released. It has been used in one real environment (TOPdesk, Intune, AD, CrowdStrike, vCenter, Splashtop On-Prem, push agent) and worked there, TOPdesk writes included. What is tested and what is not is kept up to date in `docs/status.md`; the table below is the state at the end of the build phase (11.12.2026).

| Area | State |
|---|---|
| Core: matching, merging, classification, software, alerts, dry run | Done, 108 unit tests |
| Source adapters (push, AD, Intune, Falcon, Splashtop, vCenter) | Done against canned JSON, 30 tests; API details unverified |
| TOPdesk client, e-mail, TOPdesk incidents | Done against canned JSON, 43 tests; asset management API unverified |
| Sync pipeline, persistence, migrations | Done; 49 integration tests on PostgreSQL (dry run, idempotency, live convergence, manual decisions, agents, security, alerts) |
| Host: ingest API, health, scheduler, auth | Done; Entra ID login untested |
| Admin UI (spec 17) | All pages built and clicked through in a browser against demo data |

Next: confirm the places still marked `Unverified` in `TopdeskClient.cs` one by one against the real TOPdesk and remove the marks.

## 1. Solution structure

```
TopFeed.sln
  src/
    TopFeed.Core/              # BCL only, pure and heavily unit-tested
      Model/                      # SourceRecord, Identifiers, FieldValue, NetworkAdapter, SoftwareItem
      Normalization/              # Serial, Manufacturer, Mac, Hostname, OsVersion, Model, SoftwareName
      Matching/                   # DeviceMatcher, MatchIndex, HostnameScorer, Clusterer, InstabilityDetector
      Merging/                    # FieldMerger, MergePolicy, MergedDevice (+ provenance)
      Software/                   # EffectiveSoftwareCalculator, VersionMastering, RemovalHysteresis
      Reconciliation/             # TopdeskDiff (desired vs. last pushed vs. current)
      Alerts/                     # Inactivity, Ghost, TopdeskOnly, AgentGap, CircuitBreaker
    TopFeed.Infrastructure/
      Persistence/                # DbContext, migrations, queue SQL
      Sources/                    # Ad, Intune (+ ReportsExport), CrowdStrike, Splashtop, TopdeskRead
      Topdesk/                    # TopdeskClient (read/write, rate limiter)
      Notifications/              # MailKit sender or TOPdesk incident sender, digest renderer
    TopFeed.Host/              # one process
      Api/                        # ingest, health, admin endpoints
      Jobs/                       # ScheduledJob base, LeaderService, workers
      Admin/                      # Blazor: status, candidates, dry-run report
  agent/
    pilot/                        # PowerShell + bash
    TopFeed.Agent/             # compiled .NET agent (production)
  tests/
    TopFeed.Core.Tests/        # xUnit v3, table-driven scenarios, Verify snapshots
    TopFeed.IntegrationTests/  # Testcontainers PostgreSQL, WireMock.Net
```

No MediatR, AutoMapper, Hangfire, Quartz, MassTransit or repository-per-entity layer.

## 2. Key interfaces

```csharp
public sealed record SourceRecord(
    SourceKey Source, string RecordId, DateTimeOffset? LastSeen,
    Identifiers Ids,                                  // serial+manufacturer, smbios, imei, cross-IDs, hostname
    IReadOnlyDictionary<FieldKey, FieldValue> Fields,
    IReadOnlyList<NetworkAdapter> Adapters,
    SoftwareReport? Software,                         // null = no software data
    DisableSignal? Disabled, Ownership Ownership);

public interface ISourceAdapter
{
    SourceKey Key { get; }
    SourceCapabilities Capabilities { get; }          // can create clusters, masters fields, counts for activity
    IAsyncEnumerable<SourceRecord> FetchAllAsync(CancellationToken ct);
}

public interface ISoftwareInventoryAdapter
{
    SourceKey Key { get; }
    IAsyncEnumerable<(string RecordId, SoftwareReport Report)> FetchAsync(CancellationToken ct);
}

public interface ITopdeskClient
{
    IAsyncEnumerable<TopdeskAsset> GetHardwareAssetsAsync(DateTimeOffset? changedSince, bool includeArchived, CancellationToken ct);
    Task<TopdeskAsset?> GetAssetAsync(string unid, CancellationToken ct);
    Task UpdateAssetFieldsAsync(string unid, IReadOnlyDictionary<string, object?> fields, CancellationToken ct);
    Task<string> CreateSoftwareAssetAsync(SoftwareAssetSpec spec, CancellationToken ct);
    Task SetLinksAsync(string hardwareUnid, IReadOnlySet<string> softwareUnids, CancellationToken ct);
    Task SetSoftwareGridAsync(string hardwareUnid, IReadOnlyList<SoftwareGridRow> rows, CancellationToken ct);
}
```

## 3. Packages

`Npgsql.EntityFrameworkCore.PostgreSQL`, `EFCore.NamingConventions`, `Npgsql.OpenTelemetry`, `Microsoft.Identity.Web(.UI)`, `Azure.Identity`, `Microsoft.Extensions.Http.Resilience`, `Cronos`, `MailKit`, `Serilog.AspNetCore`, OpenTelemetry packages, `AspNetCore.HealthChecks.NpgSql`, `Microsoft.FluentUI.AspNetCore.Components`, `Novell.Directory.Ldap.NETStandard` (Linux) or `System.DirectoryServices.Protocols` (Windows). Tests: `xunit.v3`, `Testcontainers.PostgreSql`, `WireMock.Net`, `Verify.XunitV3`, `Shouldly`. Graph, Falcon, Splashtop and TOPdesk via typed `HttpClient`.

## 4. Milestones

| # | Milestone | Content | PD | Value |
|---|---|---|---|---|
| M0 | Spikes and skeleton | TOPdesk API spike on test instance (template field IDs, ignore flag, links vs. data grid with 10'000 links, throughput), Falcon Discover licence, Splashtop API check, PKI check. Skeleton, DB, migrations, CI, logging, leader lock, `sync_runs`. Request all credentials. | 6 | Open questions answered with facts |
| M1 | Read-only unified view | Adapters TOPdesk read, Intune, Falcon, AD. Normalization, identifiers, matching steps 0 to 2, anchor model, clusters, merge, deletion guard, outage freeze. Discrepancy report (unlinked, conflicts, TOPdesk vs. merged differences). | 20 | Consolidated fleet view; TOPdesk cleanup starts |
| M2 | Alerts (baseline first) | Baseline cleanup report, notification engine (dedup, digest, circuit breaker, suppression field), `unknown_device`, `match_conflict`, `topdesk_only`, `ghost_device`, `device_inactive`, `sync_failure`, hygiene report. Splashtop adapter (attach-only). Hostname scoring (step 3) incl. weak links. | 10 | Ghost agents and licences cleaned up, orphans found |
| M3 | Push ingest | Ingest API, validation and limits, per-device rate limit, `ingest_queue` worker, push trust rules, instability and hardware-change detection. Pilot agent (PowerShell/bash) with cross-IDs. | 9 + 4 | Security posture data, deterministic cross-source links |
| M4 | TOPdesk hardware writes | `device_dirty`, reconcile worker, field mapping by IDs, live ignore check, `respect_manual`, rate limiter, dry-run report, pilot filter. | 10 | Original goal: asset fields maintained automatically |
| M5 | Minimal admin UI | Blazor: status (`sync_runs`, backlogs, health, credential expiry), match candidates (link/unlink/dismiss), dry-run report viewer. Entra login. | 6 | Admins operate without SQL |
| M6 | Software | Products/releases/versions, raw entries, alias tables, allow-list, `pending_review`, Intune export API, Falcon Discover, push software, version mastering, removal hysteresis, TOPdesk software assets, links + data grid. | 15 | Curated software inventory in TOPdesk |
| M7 | Production agent and per-device auth | Compiled signed .NET agent (Windows/Linux), packaging (Intune Win32, deb/rpm), mTLS or per-device enrolment, certificate binding. | 10 | Ingest trust closed |
| M8 | Hardening and handover | Retention jobs, metrics alerts, runbook, backup/restore test, security review, revDSG processing record, documentation. | 5 | Operable by someone other than the author |
| | **Subtotal** | | **95** | |
| | Contingency 20 % | API surprises, tuning loops with support | 19 | |
| | **Total** | | **~114 PD** | ≈ 5.5 months for one person, ≈ 3.5 months with two |

First value (M0 to M2): about 36 PD, 7 to 8 weeks. A full configuration UI (spec v0.2 section 7) adds 10 to 15 PD if still wanted.

With two developers: one takes the server (M1, M2, M4), the other the TOPdesk spike, push ingest and agent (M0 spike, M3, M7), then both on M6.

## 5. Test strategy

- **Scenario catalogue** as table-driven Core tests, one per failure mode: motherboard swap, reimage, cloned agent ID, VMware serial, non-persistent VDI, BYOD phone, duplicate Falcon AID, dock MAC on two notebooks, randomized MAC, Splashtop renamed streamer, AD account reuse, NetBIOS truncation, staging hostnames, manufacturer alias collision, processing order (AD before Falcon), holiday staleness, source outage, partial pull.
- **Order independence test:** feed the same records in random order 100 times, assert identical links and state.
- **Golden dry-run:** anonymized production snapshot after phase 0, results snapshot-tested (Verify) to detect unintended changes in matching/merge behaviour.

## 6. Top risks

| # | Risk | Mitigation |
|---|---|---|
| 1 | TOPdesk API unknowns (field IDs, link throughput, no locking, fair-use limits) | M0 spike on test instance, client-side rate limiter, night-time initial loads, allow-list keeps link volume small |
| 2 | Wrong links written into TOPdesk | Anchor model, identity anchors, scored hostname with vetoes, dry-run sign-off, `topdesk_pushed_state` + history for rollback |
| 3 | Software floods TOPdesk | Product-level assets, allow-list, builds only in data grid, named owner |
| 4 | Alert fatigue | Baseline report, delta-only, circuit breaker, grace periods, recipient groups, action-rate tracking |
| 5 | Source semantics and access lead times, single-developer bus factor | Per-source timeouts, outage freeze, credentials requested in week 1, boring code, runbook and tests in definition of done |
