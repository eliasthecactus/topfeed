# TopFeed: Technical Specification

**Asset aggregation and synchronization service for TOPdesk**

| | |
|---|---|
| Status | Draft v0.4 (product owner decisions of 2026-12-10 applied, vCenter added) |
| Date | 2026-12-10 |
| Supersedes | v0.3, v0.2 (2026-12-09), original German draft "Asset Management Aggregation & Sync Service" |
| Reviews | `reviews/architecture.md`, `reviews/matching-data.md`, `reviews/integrations-security.md` |
| Implementation plan | `plan.md` |

Product owner decisions are recorded in section 15.1. Sections 16 (servers, hypervisors, vCenter), 17 (admin UI) and 18 (dry run) were added in v0.4. Where they disagree with earlier sections, sections 15.1 and 16 to 18 win.

---

## 1. Goals and scope

### 1.1 Purpose

TopFeed collects device and software inventory from several sources, merges it into one consistent view per device, and keeps hardware and software assets in TOPdesk up to date automatically.

### 1.2 Principles

1. **TOPdesk is the only user-facing system.** End users and IT support never work in TopFeed. Everything they must act on arrives by e-mail (or as a TOPdesk incident) or is visible in TOPdesk.
2. **Never guess, escalate.** TopFeed never creates hardware assets in TOPdesk and never links records to a device on weak evidence.
3. **Humans can always opt out.** A device with "Manually maintained / Ignore dynamic sync" in TOPdesk is never written to.
4. **Explainable.** For every field value and every link between a source record and a device it is possible to answer: which source, when, and why (field provenance and match evidence).
5. **Idempotent and order-independent.** Same input gives same result, regardless of which source job runs first.
6. **Desired state, not operations.** TopFeed computes the desired TOPdesk state per device and reconciles it; it does not queue individual edit operations.
7. **Fail quiet on source failure.** A broken or partial source run never causes mass deletions, mass fallbacks or mass alerts.

### 1.3 Non-goals

- No UI for end users or supporters.
- No automatic creation of hardware assets in TOPdesk.
- No automatic archiving or retirement (TopFeed only recommends).
- No license compliance calculation.
- Personal (BYOD) devices and non-persistent VDI are out of scope by default (stored, never synced, never alerted).

### 1.4 Technology stack

| Layer | Choice |
|---|---|
| Runtime | **.NET 10 (LTS)**, ASP.NET Core. (.NET 9 is STS and out of support since 10.11.2026.) |
| Solution layout | 3 production projects: `TopFeed.Core` (pure domain), `TopFeed.Infrastructure`, `TopFeed.Host` (API + jobs + admin UI, one process) |
| Background jobs | `BackgroundService` + `PeriodicTimer` / Cronos, single leader via PostgreSQL advisory lock. No Hangfire/Quartz. |
| ORM | EF Core 10 (Npgsql), code-first migrations, snake_case naming, raw SQL for queue statements (`FOR UPDATE SKIP LOCKED`) |
| Database | PostgreSQL 16+ (18 preferred), two roles: `topfeed_app` (DML), `topfeed_migrate` (DDL) |
| Admin UI | Blazor Server + Fluent UI Blazor, Entra ID (OIDC) with admin group, behind Conditional Access |
| Configuration | **Admin UI** (section 17): all settings, integrations, mappings and rules are stored in the database and edited in the UI, with a full audit log. Only bootstrap settings (DB connection, Entra ID, Data Protection key location) live in `appsettings`/environment. |
| Secrets | Certificate credentials / gMSA / managed identity first; remaining secrets in Key Vault (or DPAPI-NG / Windows Credential Manager on-prem). Never in config files, logs or traces. |
| Observability | Serilog, OpenTelemetry (metrics, traces), health endpoints |
| Deployment | One instance (Windows service or Linux container). Ingest and admin on separate listeners/hostnames. |

---

## 2. Data sources

### 2.1 Overview

| Source | Interface | Direction | Primary data | Stable source ID | Cadence |
|---|---|---|---|---|---|
| **Push agent** (Windows/Linux) | REST `POST` | Push | Hardware, SMBIOS UUID, security posture, classified network adapters, software, **cross-IDs of other tools** | `agent_id` (regenerated when SMBIOS UUID/serial change) | daily + at boot (random delay) |
| **Active Directory** | LDAPS, full paged read | Pull | `dNSHostName`, OS, `lastLogonTimestamp`, `pwdLastSet`, `userAccountControl`, OU, `objectGUID` | `objectGUID` | 4 h |
| **Microsoft Intune** | MS Graph `managedDevices` (full list, `$select`), reports export API for apps | Pull | Serial, IMEI, model, manufacturer, `lastSyncDateTime`, ownership, join type, compliance, `isEncrypted`, Wi-Fi MAC, `azureADDeviceId` | `managedDevice.id` | devices 60 min, apps daily |
| **CrowdStrike Falcon** | Falcon REST (hosts scroll + entities, hidden hosts query, Discover) | Pull | Hostname, serial, one MAC, IPs, `last_seen`, domain/OU, apps (if licensed) | AID | hosts 60 min, apps daily |
| **Splashtop** | Splashtop Open API (plan-dependent) or CSV export fallback | Pull | Computer name, client ID, online state, last online (if available) | Splashtop client ID | 4 h |
| **VMware vCenter** | vSphere Automation REST API (`/api/vcenter/...`), fallback vSphere Web Services (SOAP) for properties REST lacks | Pull | ESXi hosts (vendor, model, serial, cluster), VMs (BIOS UUID, instance UUID, guest hostname, guest OS, MACs, power state, host placement) | VM: `instance_uuid`; host: `host-NN` MoRef + serial | 60 min |
| **TOPdesk** | TOPdesk Asset Management API (`/tas/api/assetmgmt/...`) | Bi-directional | Read: hardware assets incl. archived, status, ignore flag, suppression field. Write: mapped fields, software assets, links/data grid | Asset `unid` | read 15 min (changed) + nightly full |

### 2.2 Source capability classes

Not every source can do everything. This prevents hostname-only sources from creating noise.

| Source | Hardware identifiers | Can create a device cluster | Masters fields | Counts for activity/inactivity | Notes |
|---|---|---|---|---|---|
| Push agent | serial, SMBIOS UUID, classified MACs, cross-IDs | yes, if corroborated (5.3) | yes | yes | Self-reported, untrusted for security fields until corroborated |
| Intune | serial, IMEI (corporate only) | yes (corporate only) | yes | yes | Personal devices: store only |
| Falcon | serial, one unclassified MAC | yes | yes | yes | Duplicate AIDs after reimage |
| AD | none (`objectGUID` only) | **no** | hostname, OS, domain/OU, disabled flag | only when linked by anchor or strong score | Hostname-only source |
| Splashtop | none | **no** | no (only its own `last_seen`) | **no**, ghost detection only | Attach-only source |
| vCenter | VM BIOS UUID (= guest SMBIOS UUID), VM MACs (classified: vNIC), ESXi host serial | yes | yes (VM hardware, power state, host placement, hypervisor fields) | yes (powered-on state, guest heartbeat) | Authoritative for VM ↔ hypervisor relation |

### 2.3 API realities (verified or to verify in the M0 spike)

- **Intune:** `managedDevices` has no delta in Graph v1.0; full list with `$select` (5 pages at 5'000 devices). `ethernetMacAddress` and `physicalMemoryInBytes` are only filled on per-device GET; fetch only where needed. App inventory via reports export (`AppInvRawData` / `AppInvByDevice`), daily; per-device `detectedApps` is not viable.
- **Falcon:** use `devices-scroll` (offset query is capped at 10'000). Hidden hosts must be queried explicitly; "hidden" ≠ "deleted". Region-specific base URL is configuration. Network containment is an incident state, **not** a disable signal.
- **AD:** `lastLogonTimestamp` lags 9 to 14 days by design; use `max(lastLogonTimestamp, pwdLastSet)`. Use `dNSHostName` (NetBIOS name truncated at 15 characters). Full read every run, no `uSNChanged` delta.
- **Splashtop:** Open API availability depends on product/plan; a last-online field is **not confirmed**. Fallback: scheduled CSV export to a share.
- **TOPdesk:** update is `POST /assets/{id}`; fields and dropdown options are referenced by IDs per template; no known optimistic locking (read-compare-write with race window); fair-use rate limiting without published numbers; application passwords inherit all rights of their operator; operator filters silently reduce API results; archived assets are excluded from default lists.

---

## 3. Identity model

### 3.1 Anchor: the TOPdesk hardware asset

**A `device` exists only as the counterpart of a TOPdesk hardware asset.** Devices are created exclusively by the TOPdesk read job. Source records either link to a device or stay **unlinked**.

Consequences:
- No "pending" devices, so no device merge operation is ever needed.
- Unlinked records are **clustered** (by shared hardware identifiers and cross-IDs) only to produce one `unknown_device` alert per physical machine.
- Every TOPdesk read re-runs matching for all unlinked records. When support creates the asset in TOPdesk, the cluster links automatically on the next run.

### 3.2 Identifiers

All identifiers live in `device_identifiers` with history (valid from/to, state), not as single columns. Types: `serial` (with normalized manufacturer), `smbios_uuid`, `imei`, `mac`, `entra_device_id`, `ad_object_guid`, `intune_id`, `falcon_aid`, `splashtop_id`, `agent_id`, `hostname`.

---

## 4. Data model (PostgreSQL)

All tables: `uuid` PKs (`uuidv7` / `Guid.CreateVersion7()`), `timestamptz` UTC, `created_at`/`updated_at` (omitted).

### 4.1 `devices` (1:1 with TOPdesk hardware assets)

| Column | Type | Notes |
|---|---|---|
| `id` | uuid PK | |
| `topdesk_asset_id` | text not null unique | `unid` |
| `topdesk_template` | text | Notebook, Desktop, Phone, Tablet, Server, VirtualMachine |
| `topdesk_status` | text | Read from TOPdesk (in use, in stock, in repair, archived ...) |
| `ignore_dynamic_sync` | bool | From TOPdesk |
| `suppress_alerts_until` | date null | From TOPdesk field "TopFeed: suppress alerts until" |
| `device_class` | text | `physical`, `virtual`, `vdi_persistent`, `vdi_nonpersistent`, `mobile`, `server` |
| `ownership` | text | `corporate`, `personal`, `unknown` |
| `activity_state` | text | `active`, `inactive`, `disabled`, `orphan` |
| `last_seen_at` | timestamptz | Max over strong-linked, non-superseded records |
| `row_version` | xid | Optimistic concurrency |

### 4.2 `source_records`

One row per record per source, linked or unlinked.

| Column | Type | Notes |
|---|---|---|
| `id` | uuid PK | |
| `source` | text | `push_agent`, `ad`, `intune`, `crowdstrike`, `splashtop` |
| `source_record_id` | text | Stable source ID; unique with `source` |
| `device_id` | uuid FK null | Null = unlinked |
| `cluster_id` | uuid null | For unlinked records: unknown-device cluster |
| `match_method` | text null | `identity_anchor`, `serial`, `mac`, `hostname_scored`, `hostname_weak`, `manual` |
| `match_confidence` | int null | |
| `match_evidence` | jsonb null | Attributes compared, values, points, vetoes |
| `bound_at`, `bound_by`, `last_validated_at` | | Audit; `bound_by` set for manual links |
| `hostname`, `serial`, `manufacturer`, `smbios_uuid` | text | Normalized, real columns for fast lookups |
| `normalized` | jsonb | Full normalized snapshot (fields, adapters) |
| `content_hash` | bytea | Unchanged hash → only `last_received_at` updated |
| `raw_payload` | jsonb | Last raw payload only, retention 30 days |
| `first_seen_at`, `last_seen_at`, `last_received_at` | timestamptz | `last_seen_at` = source-reported activity |
| `is_disabled` | bool | AD disabled, Intune retired/wiped |
| `is_hidden` | bool | Falcon hidden host |
| `is_deleted` | bool | Not returned anymore (with guards, 6.4) |
| `superseded_by` | uuid null | Newer record of the same source for the same device |
| `identity_unstable` | bool | Cloned IDs detected (5.6) |
| `ownership` | text | From Intune `managedDeviceOwnerType` |

### 4.3 `device_identifiers`

`device_id` / `source_record_id`, `id_type`, `value`, `manufacturer_norm`, `valid_from`, `valid_to`, `state` (`active`, `superseded`, `shared`, `blocked`), `is_matchable`. Partial unique index on (`id_type`, `manufacturer_norm`, `value`) where `state = 'active'` for hardware keys.

### 4.4 `network_adapters`

`source_record_id`, `mac_address` (macaddr), `adapter_type` (`ethernet`, `wifi`, `cellular`, `virtual`, `vpn`, `bluetooth`, `usb_dock`, `unknown`), `bus_type` (`pci`, `usb`, `thunderbolt`, `virtual`, `unknown`), `is_physical`, `description`, `ip_addresses inet[]`, `first_seen_at`, `last_seen_at`. Global index on `mac_address`. Matchability is computed (5.2 step 2), not stored per row.

### 4.5 `device_state` and `device_field_history`

- **`device_state`** (`device_id` PK, `fields jsonb`, `merged_at`): result of the in-memory merge. `fields` = `{ field_key: { value, source, source_record_id, source_updated_at, reason } }`. Derived; can be recomputed any time from `source_records`.
- **`device_field_history`** (append-only): device, field, old value, new value, source, reason, timestamp.
- **`topdesk_pushed_state`** (`device_id`, `field_key`, `value`, `pushed_at`): last value TopFeed wrote. Used to detect manual changes in TOPdesk.

### 4.6 Software

| Table | Purpose |
|---|---|
| `software_products` | Catalog: `product_key` (from MSI UpgradeCode, Appx PackageFamilyName, Falcon vendor/product or curated alias), `display_name`, `publisher` (canonical), `status` (`allowed`, `pending_review`, `excluded`), `release_granularity` (`product`, `release`) |
| `software_releases` | Optional edition/major release per product (e.g. Office LTSC 2021, Acrobat Pro). Carries `topdesk_software_asset_id`. A product with granularity `product` has one implicit release. |
| `software_versions` | Normalized builds, linked to a release. **No TOPdesk asset.** |
| `software_raw_entries` | (`source`, `raw_name`, `raw_publisher`, `raw_version`, `product_code`, `upgrade_code`, `package_family_name`) → `software_version_id` (null while unmapped), `mapping_rule_id`. Allows re-applying rules. |
| `software_publisher_aliases`, `software_name_rules` | Publisher aliases; regex pre-cleaning rules (suggest mappings, do not create products) |
| `device_software_installations` | `device_id`, `software_raw_entry_id`, `software_version_id`, `source_record_id`, `scope` (`machine`/`user`), `user_sid`, `architecture`, `first_seen_at`, `last_seen_at`, `missing_since` |

### 4.7 Operational tables

- `unknown_clusters`: one row per unknown physical machine (records, identifiers, suggested template, first/last seen, notification state).
- `match_candidates`: one open entry per source record (unique), candidates with scores, reason, status `open`/`resolved`/`dismissed`.
- `binding_history`: append-only log of link, unlink, supersede, handover, manual actions.
- `notifications`: `dedup_key`, `type`, `status` (`open`, `acknowledged`, `suppressed`, `resolved`), `occurrence_count`, `first_raised_at`, `last_sent_at`, `suppressed_until`, `topdesk_incident_id`.
- `sync_runs`: job, start, end, status, `records_returned`, `records_missing_vs_previous`, error.
- `ingest_queue`, `device_dirty`: see 7.
- `dry_run_changes`: run, device, field/link, old, new, reason.
- `agent_credentials`: per-device credentials (hashed) or certificate bindings, `agent_id`, revoked flag, `last_used_at`.

---

## 5. Device matching

Runs for every changed source record. The order **identity anchor → serial → MAC → hostname** is fixed. Every step works against the device's **aggregated identifiers** (from TOPdesk and from all already linked records), so a record linked by one source makes the device findable for the others.

### 5.1 Step 0: existing link and identity anchors

1. **Existing link.** If the record is linked, keep it and re-validate when any of these change: serial (also to invalid/empty), SMBIOS UUID, manufacturer, or more than 2 hostnames within 7 days. See 5.5 (hardware change) and 5.6 (instability).
2. **Identity anchor (decided).** A record links deterministically (`confidence = 100`) when a device already carries the same stable cross-source ID:
   - push agent reports the IDs of the other tools found locally: Entra device ID (`dsregcmd`), AD `objectGUID`, Intune device ID (`HKLM\SOFTWARE\Microsoft\Provisioning\OMADM\MDMDeviceID\DeviceClientId`), Falcon AID (`HKLM\SYSTEM\CurrentControlSet\Services\CSAgent\Sim\AG`), Splashtop client ID, SMBIOS UUID;
   - Intune `azureADDeviceId` = AD `objectGUID` for hybrid-joined devices;
   - vCenter VM BIOS UUID = SMBIOS UUID reported by the push agent inside the guest (compared in both byte orders, because the first three UUID groups are byte-swapped depending on SMBIOS version and guest OS).

   This is not a fourth heuristic but a fact reported by the device itself. It precedes the serial step.

### 5.2 Steps 1 to 3

**Step 1: Serial number (primary).**
- Key = (normalized manufacturer, normalized serial). Manufacturer alias table (`HP`, `Hewlett-Packard`, `HP Inc.` → `HP`). Serial: trim, uppercase, remove whitespace and separators. IMEI/MEID count as serial-class identifiers for corporate mobiles.
- Literal dummy blocklist: `TO BE FILLED BY O.E.M.`, `DEFAULT STRING`, `SYSTEM SERIAL NUMBER`, `0`, `00000000`, `123456789`, `NONE`, `N/A`, values < 4 characters. **VM serials are not blocked by vendor prefix** (VMware/Hyper-V serials are unique per VM).
- Template detection: a serial reported by more than 2 simultaneously active records of the same source with different hostnames or SMBIOS UUIDs is marked `shared` and raises `match_conflict` (not silently blocklisted).
- Exactly one device → link. Contradicting manufacturer → conflict. More than one TOPdesk asset with this serial → `match_conflict`.
- If the serial matches nothing but a matchable MAC points to a device with a different serial, the `unknown_device` alert includes "possible hardware change of device X" (diagnostic only).

**Step 2: MAC address (secondary).** Only when the record has no valid serial.
- A MAC is **matchable** only if all of these hold:
  - universally administered (not randomized), not multicast, not zero;
  - classified as onboard physical adapter (`bus_type = pci`, `is_physical`) by the push agent, **or** the same MAC is already known as an onboard adapter of a device from the push agent (Falcon and Intune MACs are unclassified);
  - not `virtual`, `vpn`, `bluetooth`, `usb_dock`, not on the OUI blocklist (Hyper-V, VMware, VirtualBox, Docker);
  - stable: seen on one device for ≥ 14 days and never on another device in the last 90 days (a MAC ever seen on two devices is `shared` until cleared by an admin).
- Matchable MACs hit exactly one device → link (`confidence = 80`). Different devices → `match_conflict`.

**Step 3: Hostname (tertiary, scored).** Only when neither serial nor matchable MAC linked the record.

*Preconditions:* hostname normalized (lowercase, short name from `dNSHostName`/FQDN, 15-character NetBIOS comparison when one side is exactly 15 characters), not on the hostname blocklist (`MINWINPC`, `MININT-*`, `WIN-*`, `DESKTOP-*` before rename, `localhost`, `ubuntu`, configurable), device class not `mobile` or `vdi_nonpersistent`, and the hostname belongs to at most one active device (otherwise escalate).

*Vetoes* (any one → no match, escalate with reason):

| Veto | Condition |
|---|---|
| Serial | both sides have a valid serial and they differ |
| Identity anchor | both sides have an ID of the same type (Entra, AD, Intune, Falcon) and they differ |
| Manufacturer | both known (after alias table) and different |
| OS family | both known and different |
| Handover | candidate's strong sources stopped reporting more than 7 days before the record's first activity (looks like a replacement) |

*Scoring:*

| Evidence | Points |
|---|---|
| Domain + OU path equal (AD ↔ Falcon / push agent) | 15 |
| Model family equal (after alias table), rarity-weighted: `15 × (1 − fleet share of model)`, min 5 | 5 to 15 |
| Hardware fingerprint equal (RAM ±5 %, disk ±5 %, CPU model) | 10 |
| OS build equal | 5 |
| Primary/last user equal (0 for shared devices and IT staff group) | 10 |
| Same private, non-VPN IP within ±1 h (0 for VPN/NAT ranges) | 10 |
| Temporal continuity: candidate seen by a strong source in the last 7 days and record active in the same window | 15 |
| Model family different (after alias table) | −15 |
| RAM or disk differ by more than 25 % | −10 |

*Decision:*
- Score ≥ 40, no veto, lead over second-best candidate ≥ 20 → link (`hostname_scored`, `confidence = 60`).
- 25 to 39 and the source is attach-only (AD without anchor, Splashtop) → **weak link** (`hostname_weak`): used only for ghost detection and the source's own `last_seen`, never for field mastering or inactivity, no alert.
- Otherwise → `match_candidates`; reported in the weekly data-quality digest if the record was active within 14 days.

Weights are calibrated in phase 0: support labels 100 exported step-3 decisions from the dry-run.

### 5.3 Push agent trust

Push data is self-reported and untrusted.
- A new `agent_id` may link to an existing device only if its serial/SMBIOS UUID is corroborated by a pull source (Intune, Falcon) for that device, **or** its device certificate identity matches the device's AD/Entra object (8.1). Otherwise → `match_candidates`.
- A second live `agent_id` binding to a device that already has an active one → `match_conflict`.
- Security posture fields (BitLocker, Secure Boot, TPM, BIOS password) are tagged `self_reported`. Where Intune provides a corresponding value (`isEncrypted`), disagreement raises a notice instead of silently picking a winner.

### 5.4 Multiple records per source (reimage, re-enrolment)

A device may have several records of the same source. When a newer record of a source links to a device, older records of that source are marked `superseded_by`. Disable signals, timeouts and field mastering use only the **freshest non-superseded record per source**. Superseded records appear in the weekly hygiene report, not as alerts.

### 5.5 Hardware change detection

If a linked record keeps its stable IDs (agent_id, Intune ID, Falcon AID, Entra/AD ID) but its serial or full MAC set changes (motherboard swap), the link is kept, the identifier history is updated, and one `hardware_change` notice is sent ("serial in TOPdesk should be X"). Only if all stable IDs change at once is it treated as a different machine.

### 5.6 Identity instability (cloned IDs)

If one `source_record_id` reports more than 2 different hostnames, serials or SMBIOS UUIDs within 7 days (golden image, VM template, duplicate Falcon AID), the record is marked `identity_unstable`: it no longer acts as a link key, does not master fields, and raises one `match_conflict` (to security for Falcon). The push agent regenerates its `agent_id` when SMBIOS UUID or serial differs from what it stored.

### 5.7 Handover of hostname-linked records

For records linked by hostname (AD, Splashtop): when a device with a strong link (anchor/serial) and the same hostname appears, and the currently linked device has had no strong-source heartbeat for more than 7 days, the record moves to the new device and the move is logged in `binding_history`. If both devices are active → `match_conflict`.

### 5.8 Unknown devices

Unlinked records from sources that may create clusters (push agent with corroboration, Intune corporate, Falcon) are grouped into `unknown_clusters` by shared identifiers. Before alerting, TOPdesk is searched including archived assets (serial, matchable MAC, scored hostname). Found archived → `ghost_device`-type alert "device in TOPdesk archive but active". Not found → `unknown_device` alert (after grace period, 9.3) with all metadata and a suggested template derived from chassis type, Intune `deviceType` or OS.

### 5.9 Ignore flag

Read with every TOPdesk read and **live** before each device write. If set: source data is still stored and the device still takes part in conflict detection (a wrong serial on an ignored asset must not silently capture records), but no TOPdesk writes and no alerts for this device. If the field is missing on a template: fail-safe, no writes.

### 5.10 Manual resolution

Support resolves almost everything in TOPdesk (create or correct the asset, set ignore or suppression field). For true conflicts the admin UI offers link, unlink and dismiss for admins only, logged in `binding_history`.

---

## 6. Field mastering

### 6.1 Merge

Pure, in-memory function over all linked, non-superseded, non-unstable, strong-linked records of a device. Result → `device_state`; winner changes → `device_field_history`.

### 6.2 Rules

1. **Per-field source priority list** in configuration (e.g. `hostname: [ad, intune, push_agent, crowdstrike]`, `model: [push_agent, intune, crowdstrike]`). One list per field replaces global priority plus overrides.
2. **Mastering mode per field:** `priority` for stable fields (model, manufacturer, serial, CPU, RAM, disk, chassis) and `freshest` (most recent value among non-stale sources) for volatile fields (IP, last logged-on user, OS version, encryption state).
3. **Relative staleness.** A source loses its winner position only if another source has fresher data for the device by more than that source's `timeout_days`. If all sources are stale, the last winner is frozen. (Prevents flapping after holidays.)
4. **Source outage freeze.** A source whose last successful full sync is older than 2× its interval is excluded from staleness evaluation (its values freeze).
5. **Null and sentinel values never overwrite** a known value (per-field sentinel list, e.g. Graph `physicalMemoryInBytes = 0`, Falcon `Unknown`). "Explicitly empty" requires a completeness flag (as for software).
6. **`unknown` never overwrites a known value** and is never shown as `false`. Security fields are structured tri-state values: `bitlocker: {os_volume: on|off|suspended|unknown, method}`, `secure_boot: enabled|disabled|unsupported|unknown`, `tpm: {present, version, enabled, activated}`, `bios_password: {admin, poweron: set|not_set|unknown, method}`.
7. **Value normalization before comparison:** OS version (AD `10.0 (26100)`, Intune `10.0.26100.2605`, Falcon `26100`), model (Lenovo MTM ↔ friendly name alias table), manufacturer aliases, disk size rounding. Avoids cosmetic TOPdesk writes.
8. **Two user fields:** `primary_user` (Intune assigned user) and `last_logged_on_user` (push agent). Only `primary_user` maps to the TOPdesk person; UPN → TOPdesk person must resolve exactly, otherwise no write.

### 6.3 Source timeouts (defaults)

| Source | `timeout_days` |
|---|---|
| Push agent | 14 |
| Intune | 14 |
| Falcon | 14 |
| AD | 45 (`lastLogonTimestamp` lag, machine password rotation 30 days) |
| Splashtop | 30 (ghost detection only) |

### 6.4 Deletion guard for pull sources

Records not returned by a run are marked `is_deleted` only if the run completed successfully **and** returned at most 5 % fewer records than the previous run; otherwise deletion waits until 2 consecutive runs confirm it, and `sync_failure` fires.

---

## 7. Processing pipeline and TOPdesk write-back

### 7.1 Stages

| # | Stage | Output |
|---|---|---|
| 1 | Fetch (pull adapter) / Accept (ingest API → `ingest_queue`, `202`) | raw data |
| 2 | Normalize to `SourceRecord` (Core) | canonical record |
| 3 | Upsert into `source_records`; unchanged `content_hash` → stop | changed records |
| 4 | Resolve identity (section 5) | link, cluster or candidate |
| 5 | Mark device dirty: `INSERT INTO device_dirty ... ON CONFLICT DO NOTHING` (same transaction) | coalesced work item |
| 6 | Merge (section 6) | `device_state` |
| 7 | Reconcile to TOPdesk (7.2) | TOPdesk updated or `dry_run_changes` |

### 7.2 Reconcile worker

- Takes dirty devices with `FOR UPDATE SKIP LOCKED`, exponential backoff via `next_attempt_at`.
- Per device: live read of the asset (ignore flag, current values), diff desired vs. current vs. `topdesk_pushed_state`, write only changed fields, update `topdesk_pushed_state`.
- **Manual change protection:** if the current TOPdesk value differs from the last value TopFeed pushed, a human changed it: the field is skipped and logged (`respect_manual`, default). Fields can be configured `topfeed_owns`.
- TOPdesk field mapping per template uses field **IDs** and dropdown **option IDs**, validated against `/assetmgmt/templates` at startup.
- **Client-side rate limiting:** token bucket (default 5 requests/s) and max 4 concurrent requests, plus `429`/`Retry-After` handling (`Microsoft.Extensions.Http.Resilience`).
- **Dry-run mode** (global and per source): all changes go to `dry_run_changes` and a downloadable report; no TOPdesk writes. Mandatory before every go-live phase.

---

## 8. REST API

Base path `/api/v1`, JSON, OpenAPI at `/openapi/v1.json`. Ingest and admin endpoints on separate listeners.

### 8.1 Ingest authentication

| Phase | Mechanism |
|---|---|
| Phase 0 (implemented) | **Per-device enrolment with approval.** The agent generates its own secret and registers (`POST /api/v1/agent/enroll`); afterwards every payload carries `X-Agent-Id` + `X-Agent-Secret` (stored server-side as SHA-256 hash, revocable per device). Without an enrollment key the request is *pending*: payloads are accepted (`202 pending_approval`) and held, the admin UI shows which TOPdesk asset the device would write to, the admins get an `AgentApprovalPending` alert and approve (optionally creating the TOPdesk asset) or reject. With an enrollment key (API key of scope `ingest`, `X-Enrollment-Key`) the device is approved at once; the agent does not keep the key. Revoked → `401`, the agent registers again and needs a new approval. Rejected → `403`. Limits: 30 enrolment requests per address per hour, 50 pending per address, 2'000 pending in total; pending requests expire after 30 days. **Identity pinning:** an approval covers the serial number and SMBIOS UUID reported at approval (pinned on first inventory if unknown then); a payload with a different serial or UUID is held, not processed, and the agent returns to *pending* with a warning. A new agent ID for a machine that already has an approved agent (wipe, reinstall) is flagged, and its approval revokes the old agent. |
| Production (target) | **mTLS with device certificates**: AD CS autoenrolment (domain/hybrid), Intune SCEP/PKCS (Entra-joined), SCEP/ACME (Linux). Certificate identity bound to `agent_id` and AD/Entra object on first contact. |

Rate limit **per device**: 10 payloads/hour. Global circuit breaker: more than 50 new unknown clusters per hour → stop clustering, alert admins. How roaming clients reach the endpoint (VPN only or reverse proxy/WAF with mTLS) is an open question (15.2).

### 8.2 `POST /api/v1/ingest/device`

Replaces the CSV export on a file share.

```json
{
  "schema_version": "1.0",
  "agent_id": "8d6f0b0e-4f1c-4a3e-9a51-7c1b2a0f9e11",
  "agent_version": "1.2.0",
  "collected_at": "2026-12-09T07:12:00Z",
  "hostname": "NB-12345.corp.example.ch",
  "serial_number": "5CG1234XYZ",
  "smbios_uuid": "4C4C4544-0042-3510-8051-B4C04F4D3732",
  "manufacturer": "HP",
  "model": "EliteBook 840 G9",
  "chassis_type": "notebook",
  "is_virtual": false,
  "vdi": null,
  "os": { "family": "windows", "name": "Windows 11 Enterprise", "version": "10.0.26100", "build": "26100.2605" },
  "hardware": { "cpu": "Intel Core i7-1265U", "ram_mb": 32768, "disks": [ { "model": "...", "size_gb": 512, "type": "nvme" } ] },
  "security": {
    "bitlocker": { "os_volume": "on", "method": "XtsAes256", "protectors": ["tpm"] },
    "secure_boot": "enabled",
    "tpm": { "present": true, "version": "2.0", "enabled": true, "activated": true },
    "bios_password": { "admin": "set", "poweron": "not_set", "method": "hp_wmi" }
  },
  "identity": {
    "entra_device_id": "…", "ad_object_guid": "…", "intune_device_id": "…",
    "falcon_aid": "…", "splashtop_id": "…", "domain": "corp.example.ch",
    "last_user_upn": "j.doe@example.ch"
  },
  "network_adapters": [
    { "mac": "3C:52:82:AA:BB:CC", "type": "ethernet", "bus": "pci", "physical": true, "description": "Intel Ethernet I219-LM", "ips": ["10.1.2.3"] },
    { "mac": "F2:11:22:33:44:55", "type": "wifi", "bus": "pci", "physical": true, "description": "Intel Wi-Fi 6E AX211", "ips": [] }
  ],
  "software_inventory_complete": true,
  "all_user_profiles_enumerated": true,
  "software": [
    { "name": "Mozilla Firefox (x64 de)", "version": "133.0.3", "publisher": "Mozilla", "scope": "machine", "upgrade_code": "…", "architecture": "x64" }
  ]
}
```

Validation and limits:
- JSON schema validation before deserialization; max decompressed body 10 MB (gzip accepted), adapters ≤ 32, software ≤ 5'000 entries, string length limits, max JSON depth.
- Ordering by server `received_at`. `collected_at` more than 5 minutes in the future or older than 30 days → `400`. Duplicates (`agent_id`, `collected_at`) ignored.
- Responses: `202 Accepted` `{ "status": "accepted", "ingest_id": "…" }` or `{ "status": "pending_approval" }`; `400` (RFC 9457 problem+json); `401` (`enrollment_required`, `revoked`); `403` (`rejected`); `413`; `429`.

### 8.3 Health

- `/health/live`, `/health/ready` (DB, migrations), anonymous.
- `/health` details (scope `monitoring`, separate key): DB, TOPdesk reachability, per source last successful run and record count, queue backlogs, open candidates, **credential expiry** (TOPdesk application password, Entra certificate, Falcon secret) with warning 30 days ahead.

### 8.4 Admin endpoints

Entra ID authenticated, admin group enforced server-side: trigger run, re-process device, dry-run report, resolve match candidates, approve/reject agent enrolments, revoke agent credentials.


### 8.5 Agent delivery

The push agent is two scripts (`agent/`): PowerShell for Windows (5.1 and 7) and bash for Linux and macOS. The server serves them anonymously at `/agent/windows` and `/agent/unix` with its public URL (`Agent:PublicUrl`) written in; these downloads never contain a key. No key is required (see 8.1); an enrollment key only skips the approval. Ways to run:

- One-liner: `irm https://<server>/agent/windows | iex` (optional key via `TOPFEED_ENROLLMENT_KEY`), `curl -fsSL https://<server>/agent/unix | sudo bash -s -- --install [--enrollment-key <key>]`.
- Downloaded script with parameters (`-Server`, `-EnrollmentKey`, `-Install`, `-Uninstall`, `-DryRun`, `-IntervalHours`, `-NoSoftware`; bash: `--server`, `--enrollment-key`, ...).
- Downloaded script with the server (and optionally an enrollment key) in its configuration block (download from the admin UI, audited).

`install` schedules the agent (Windows scheduled task as SYSTEM, systemd timer, cron or launchd), stores the agent secret readable by SYSTEM/root only (DPAPI machine scope on Windows) and keeps a stable `agent_id` on the device. `dry run` prints the payload and sends nothing. Details: `agent/README.md`.
---

## 9. Notifications

### 9.1 Delivery

- **Channels are configurable per notification type** in the admin UI: e-mail (primary, MailKit over SMTP/STARTTLS), TOPdesk incident, or both. All values HTML-encoded; no links built from untrusted data.
- Recipient groups per type: support, asset manager, security, admins.
- Every notification is also visible in the admin UI (alerts page) with status, history and suppression.
- **Informational changes never alert.** New or changed field values, newly linked records, new software versions and new TOPdesk software assets are written directly (subject to dry run) and only appear in the change log. Alerts are reserved for situations that need a human decision.

### 9.2 Volume control

1. **Baseline first.** The first productive run (and the first run after enabling a type) produces a one-time cleanup report (CSV/XLSX) and no individual alerts. Afterwards only **new state transitions** are alerted.
2. **Digest format:** grouped by type, max 25 new items listed per type (rest as count plus attachment); still-open items only as counts with age buckets.
3. **Circuit breaker:** if one run produces more new alerts of one type than max(25, 1 % of fleet), nothing is sent for that type and one `anomaly` mail goes to admins.
4. **Suppression without TopFeed UI:** TOPdesk asset field "TopFeed: suppress alerts until" (and, with incidents, a closure code that suppresses for 180 days).
5. **Scope filters:** inactivity only for TOPdesk status "in use" (configurable). Never alert for personal devices, non-persistent VDI, blocklisted hostnames, identity-unstable records (these go once to admins).
6. **Success measure:** per type, share of alerts followed by a TOPdesk change within 14 days; types below 30 % get reviewed.

### 9.3 Types and defaults

| Type | Trigger | Mode | Recipient | Grace / threshold | Re-notify |
|---|---|---|---|---|---|
| `unknown_device` | Unknown cluster not in TOPdesk (5.8) | daily digest | support | seen ≥ 3 d, active ≤ 7 d, corporate only | none (weekly open count) |
| `match_conflict` | serial/MAC conflicts, second agent, unstable identity, hostname handover with both active | immediate | support + admin | none | 7 d |
| `hardware_change` | 5.5 | daily digest | support | none | none |
| `hostname_uncorroborated` | 5.2 step 3 rejected | weekly digest | asset manager | active ≤ 14 d, not weak-linkable | none |
| `device_inactive` | 10.1 | weekly digest | asset manager | per class (10.1), status "in use" | 90 d |
| `topdesk_only` | 10.2 case A | weekly digest | asset manager | ≥ 30 d without any source | 90 d |
| `ghost_device` | 10.2 case B | weekly digest | security | disable ≥ 14 d, activity ≥ 7 d after disable | 30 d |
| `agent_gap` | 10.2 case C | weekly digest (after phase 4) | security | > 7 d, class exclusions | 30 d |
| `security_posture_mismatch` | 5.3 | weekly digest | security | | 30 d |
| `software_review` | optional, off by default: weekly list of newly created software assets | weekly digest | asset manager | | none |
| `sync_failure` | 3 failed runs in a row, 0 records, > 5 % fewer records, queue backlog, credential expiry < 30 d | immediate | admin | | 24 h while open |
| `anomaly` | circuit breaker | immediate | admin | | per run |
| `manual_change_conflict` | 7.2 | off (weekly report if enabled) | asset manager | | |
| Source hygiene report | superseded records, duplicate AIDs, Splashtop names without device, AD accounts without other source | weekly | admin | | |

---

## 10. Inactivity and orphan detection (daily job)

### 10.1 Inactivity

A device is `inactive` when `last_seen_at` (strong-linked, freshest non-superseded records, sources not in outage freeze) exceeds the class threshold, **or** a hard-disable signal holds on the freshest record of a source:
- AD account disabled, **only** if the device is still expected to be AD-joined (Intune join type hybrid or push agent reports domain membership). Disabled objects after an Entra-join migration are not a signal.
- Intune device retired/wiped.
- Falcon host hidden (queried explicitly).
- **Not** Falcon network containment (that is an active incident).

Thresholds: notebook/desktop 60 d, corporate phone 45 d, server 7 d (recipient: admins), persistent VM 30 d, non-persistent VDI never. Only TOPdesk status "in use"; respects the suppression field.

### 10.2 Reverse checks

- **Case A, only in TOPdesk:** asset "in use", no ignore flag, no strong-linked live record for ≥ 30 days → `topdesk_only`.
- **Case B, ghost device:** TOPdesk status inactive/archived, **or** confirmed disable/delete in AD/Intune held for ≥ 14 days, **and** Falcon or Splashtop activity ≥ 7 days after that → `ghost_device` ("inactive/missing in TOPdesk, still active in Splashtop/CrowdStrike"). Unknown clusters are handled by `unknown_device`, not here.
- **Case C, agent gap:** Windows device active in Intune/AD without Falcon (or push agent) for > 7 days, class exclusions (mobile, appliances, VDI, unlicensed Linux) → `agent_gap`. Off at go-live.

---

## 11. Software reconciliation

### 11.1 Full state per source with safeguards

- Each software report is the complete list for (record, source). Missing entries get `missing_since`; they are **removed only after missing in ≥ 2 consecutive reports and ≥ 7 days** (hysteresis for per-user installs and flaky collectors).
- Empty list accepted only with `software_inventory_complete = true`. A drop of more than 50 % in one report is held back for one more report and logged.
- Per-user installs: agent loads all profile hives (or reports `scope = user` with `user_sid`) and sets `all_user_profiles_enumerated`. If false, user-scope entries are not removed.
- Source timeout (6.3) removes the installations of a timed-out source.

### 11.2 Normalization

1. Source-specific pre-cleaning (architecture, locale, embedded versions, "Update N").
2. Publisher alias table.
3. Stable product keys preferred: MSI UpgradeCode, Appx PackageFamilyName, Falcon vendor/product.
4. Curated alias table (source, raw name, raw publisher) → product. Regex rules only suggest; unmapped titles stay `pending_review`.
5. Raw entries are kept, so changed rules can be re-applied.
6. Excluded by default: inbox/provisioned Windows Appx packages, runtimes and redistributables, drivers, vendor tools, KB updates; Linux: only manually installed packages (`apt-mark showmanual` / equivalent).

### 11.3 Effective software list

- Union over non-stale sources **per product**; the version per (device, product) is the push agent's while its report is at most 2 days behind the newest one (it reads the software when it reports; the others only say when they last saw the device), otherwise mastered like a field (`freshest`, tie: push agent > Falcon > Intune). No double versions from lagging sources.
- No software sync for mobile devices by default.

### 11.4 TOPdesk software model (decided)

- **One TOPdesk "Software" asset per product + version** (template `Software`, name `<product> <version>`, fields product, version, publisher, first seen, installation count).
- **Data grid on the software asset** lists every **active** device (`activity_state = active`, not ignored) that currently has this version installed: columns device (TOPdesk asset name / link), hostname, source, last seen. The grid is rewritten as a whole when its content changes (one write per software asset, not one call per device link).
- **New software is created automatically, without an alert** (section 9.1). Noise is kept out by exclusion rules (11.2 item 6), not by an allow-list.
- Version granularity is configurable per product in the admin UI (`full` default, `major.minor`, `major`), for products with very frequent builds (browsers, Teams). Changing it re-maps versions; superseded software assets are set to "unused", never deleted.
- Software assets whose grid has been empty for 90 days are set to status "unused".
- **Guard against untrusted input:** a title reported only by push agents is created once it is seen on at least 2 devices or confirmed by a pull source (Intune, Falcon). Names/versions/publishers are length- and charset-limited and encoded.
- Volume note: at 5'000 devices a browser build changes the grids of two software assets per device cohort; TOPdesk calls scale with the number of changed software assets, not with devices. The TOPdesk spike (M0) must confirm data grid size limits (a grid with 5'000 rows) and write performance; if a limit exists, the grid is split by site or the asset links variant is used.

---

## 12. Non-functional requirements

1. **Scale:** 5'000 devices, ~2'000 products, ~1M installation rows. Merge is in-memory and takes seconds; the bottleneck is TOPdesk write throughput: initial load runs at night within the client-side rate limit; steady state must stay below 20'000 TOPdesk calls/day (to be agreed with TOPdesk for SaaS).
2. **Security (least privilege):**

   | Integration | Credential | Permissions |
   |---|---|---|
   | Graph | App registration, **certificate** (managed identity if hosted in Azure) | `DeviceManagementManagedDevices.Read.All`, plus the minimum for reports export (`DeviceManagementApps.Read.All` or `DeviceManagementConfiguration.Read.All`, verify). No ReadWrite, no privileged operations. |
   | Falcon | API client | `Hosts: Read`, Discover/`Assets: Read` only. No `Hosts: Write`, no Real Time Response. |
   | AD | gMSA or dedicated account, LDAPS with chain validation | Read on computer objects; explicitly no read on LAPS (`ms-Mcs-AdmPwd`, `msLAPS-*`) and BitLocker recovery objects; deny interactive logon. |
   | Splashtop | Read-only API token | |
   | TOPdesk | Dedicated operator + application password | Permission groups: asset management read/write on in-scope templates (+ incident create if used). No operator filters. Password expiry monitored. |
   | SMTP | Dedicated relay account or IP-restricted relay | Fixed sender |
   | PostgreSQL | `topfeed_app`, `topfeed_migrate` | DML vs. DDL |

3. **Threat model highlights:** TopFeed concentrates read credentials to EDR, MDM and AD plus write access to the CMDB, and holds a reconnaissance-grade inventory (which devices lack BitLocker or EDR). Main paths: spoofed ingest (5.3, 8.1), compromised admin account (Conditional Access, audit and notification on recipient/priority changes), host compromise (secrets outside the host where possible, Data Protection keys protected by certificate/Key Vault), agent supply chain (signed packages only, no self-update from the service), e-mail as exfiltration channel (fixed recipient groups in config).
4. **Network:** ingest and admin on separate listeners; admin internal only; egress allow-list (TOPdesk, Graph/login, Falcon region host, Splashtop, DCs on 636, SMTP relay); service runs as non-root / non-admin.
5. **Availability:** single instance; leader lock prevents accidental second instance. Hours of downtime cause no data loss (agents retry with backoff, pulls are full snapshots).
6. **Data protection (Swiss revDSG):** UPNs, IPs and raw payloads are personal data. Processing record, purpose limitation, retention: `raw_payload` 30 days, `device_field_history` 180 days, `sync_runs` 90 days, resolved notifications 365 days. As built: field history and runs as here, source records that were deleted 365 days, trends 3 years, all four adjustable (`Safety:*Days`); reports of the push agents 7 days after they were processed; resolved alerts are kept.
7. **Testability:** Core is pure and unit-tested (table-driven matching/merge cases, including every scenario of `reviews/matching-data.md` section 1.1); integration tests with Testcontainers (PostgreSQL) and WireMock.Net (TOPdesk, Graph, Falcon).

---

## 13. Push agent

- **Pilot (phase 0):** PowerShell (signed) + Bash, scheduled task / systemd timer.
- **Production:** compiled, signed .NET agent (single file), shares payload DTOs and JSON schema with the service; Win32 app via Intune, deb/rpm on Linux; runs as SYSTEM/root. No self-update from TopFeed.
- **Collection (Windows):** `Win32_BIOS`, `Win32_ComputerSystem(Product)`, `Win32_SystemEnclosure`; BitLocker via `Win32_EncryptableVolume` per volume (protection suspended is a distinct state; never send recovery keys); Secure Boot via registry + firmware type (tri-state); TPM via `Win32_Tpm`; BIOS password via vendor WMI (HP `HP_BIOSSetting`, Dell `PasswordObject` / `DCIM_BIOSPassword`, Lenovo `Lenovo_BiosPasswordSettings`), `unknown` otherwise; software from Uninstall keys (HKLM, WOW6432Node, all user hives), Appx/MSIX, never `Win32_Product`; adapters via `Get-NetAdapter` (physical, hardware interface, PnP bus); cross-IDs per 5.1.
- **Collection (Linux):** `/sys/class/dmi/id/*`; LUKS for root/swap via `lsblk`/`cryptsetup`; Secure Boot via `mokutil` or efivars; TPM via `/sys/class/tpm`; BIOS password via `/sys/class/firmware-attributes` (`dell-wmi-sysman`, `think-lmi`, `hp-bioscfg`); software via dpkg/rpm (manual packages), snap, flatpak.
- **Retries:** exponential backoff, keeps the last payload, random start delay 0 to 30 min.

---

## 14. Rollout

Every phase starts in **dry run** (section 18) and is switched to live per integration and per write type in the admin UI.

| Phase | Content | Exit criterion |
|---|---|---|
| 0 Dry run everywhere | All pull sources incl. vCenter, matching, merge, TOPdesk writes and notifications **simulated**. Push agent pilot (shared key). Inventory, mappings and planned actions visible in the admin UI. | Matching samples labelled by support; blocklists and weights tuned; planned actions reviewed |
| 1 Live writes and alerts | Hardware field writes, server/VM/hypervisor relations, software assets and grids written directly (no alerts for informational changes). Alerts start with a baseline cleanup report, then only new transitions. Pilot group first, then all. | No manual corrections needed for 2 weeks |
| 2 Security extras | Per-device ingest auth (mTLS), `agent_gap`, posture mismatch | |

Detailed milestones and effort: see `plan.md`.

---

## 15. Decisions and open questions

### 15.1 Product owner decisions (2026-12-10)

| # | Topic | Decision |
|---|---|---|
| 1 | Identity anchors (5.1) | Left to the architect: **cross-IDs reported by the device and vCenter BIOS UUID are deterministic links before the serial step.** |
| 2 | Software model (11.4) | **One TOPdesk Software asset per product + version**, with a data grid of active devices that have it installed. |
| 3 | Admin UI (17) | **Full admin UI:** settings, integrations, whole inventory, mapping/match resolution, alerts, dry-run results. |
| 4 | Alert channel (9.1) | **Configurable per type**; e-mail primary, TOPdesk incidents possible, or both. |
| 5 | Rollout / alerts | Informational changes (additional fields, new software) are **written directly without alerts**. Alerts only for decisions humans must take. No "alerts before writes" phase. |
| 6 | Scope | **Servers in scope**, own template; see section 16. vCenter added as integration. |
| 7 | Dry run | Must be possible globally and per integration; dry run creates nothing in TOPdesk and sends nothing (section 18). |

### 15.2 Technical (to answer in the M0 spike)

1. TOPdesk: ignore flag and suppression field on all hardware templates (field IDs)? Data grid on software assets: maximum rows, write behaviour and throughput? Parent/child asset link type for hypervisor ↔ VM? SaaS or on-prem, version, agreed request volume?
2. Falcon Discover / Exposure Management licensed?
3. Splashtop product and plan; Open API available; last-online field present?
4. PKI coverage for device certificates (AD CS, Intune SCEP/PKCS, Linux)?
5. How do roaming clients reach the ingest endpoint (VPN only or published via reverse proxy)?
6. Hosting: on-prem VM (LDAPS, Kerberos/gMSA) or Azure (managed identity)? Linux container + LDAPS + Kerberos needs testing.
7. Hybrid-join → Entra-join migration planned (affects AD-disabled semantics)?
8. VDI in use (Citrix/AVD), naming patterns for detection?
9. vCenter version (REST API `/api` requires 7.0 U2+), number of vCenters, read-only role available?
10. Other hypervisors besides VMware (Hyper-V, Proxmox)? The model in section 16 is hypervisor-neutral; only the vCenter adapter is planned.

---

## 16. Servers, hypervisors and vCenter

### 16.1 TOPdesk templates

| Template | Covers | Key fields |
|---|---|---|
| `Computer` | Notebooks and desktops (form factor as a field) | form factor, serial, model, OS, security posture, primary user |
| `Server` | All servers | **type**: `virtual` / `bare_metal`; **role**: `os` (runs a normal OS) / `hypervisor` (ESXi, Hyper-V host, Proxmox); serial (bare metal), BIOS UUID (virtual), OS, CPU/RAM/disk, cluster |
| `Phone`, `Tablet` | Corporate mobiles | IMEI, serial, model, OS |
| `Software` | One asset per product + version (11.4) | product, version, publisher, data grid of devices |

Template names and field IDs are mapped in the admin UI; TopFeed never assumes TOPdesk display names. The suggested template for unknown devices (5.8) derives from chassis type, Intune device type, vCenter object type and OS (server OS editions → `Server`).

### 16.2 Classification

- `type = virtual` when vCenter reports the VM, the push agent reports `is_virtual`, or the SMBIOS manufacturer is a hypervisor vendor; otherwise `bare_metal`.
- `role = hypervisor` when vCenter reports the object as ESXi host (or a future Hyper-V/Proxmox adapter reports it); otherwise `os`.
- Values are mastered like other fields (vCenter has top priority for both).

### 16.3 Hypervisor ↔ VM relation

- vCenter reports for every VM the ESXi host it currently runs on (and the cluster). TopFeed maintains in TOPdesk a **parent/child asset link** hypervisor (parent) → VM server (child). Only current placement is linked; history stays in TopFeed (`device_relations` with valid from/to).
- vMotion/DRS moves VMs often. Link updates are therefore **debounced**: the link changes only after the new placement has been stable for a configurable time (default 24 h). Optionally the relation is set to the **cluster** instead of the host (config: `host` / `cluster`), which avoids churn completely; clusters are then their own asset or a field on the hypervisor assets.
- Relations are only written when both ends are linked to TOPdesk assets. A VM whose host is not in TOPdesk raises no alert by itself (the host itself is an `unknown_device`).

### 16.4 vCenter adapter

- Endpoints (vSphere Automation REST, 7.0 U2+): `POST /api/session`, `GET /api/vcenter/host`, `GET /api/vcenter/vm`, `GET /api/vcenter/vm/{vm}` (hardware, NICs with MAC, `identity` with BIOS/instance UUID), `GET /api/vcenter/vm/{vm}/guest/identity` (hostname, guest OS, IP; needs VMware Tools), `GET /api/vcenter/cluster`. ESXi host serial number and hardware vendor/model are not in the REST host summary; they come from the SOAP API (`HostSystem.summary.hardware`, `hardware.systemInfo.serialNumber`) or a configured fallback (CSV / manual). Decided in M0.
- Identifiers: VM `instance_uuid` = stable source record ID; VM `bios_uuid` = identity anchor (matched against push agent SMBIOS UUID in both byte orders); VM serial in guest = `VMware-` + BIOS UUID bytes, so the serial step also works; vNIC MACs are matchable for VMs (OUI `00:50:56` is allowed **for vCenter-sourced records only**, because vCenter knows the owner).
- Activity: powered-on VM with guest heartbeat = active. Powered-off VMs keep their `last_seen` frozen; inactivity thresholds for virtual servers apply (default 30 days powered off).
- Templates and vCLS/system VMs are excluded (configurable name/folder filters).
- Credentials: dedicated vCenter account with a read-only role (System.View, System.Read on the inventory root), certificate chain validated.
- Multiple vCenters are supported as separate integration instances.

---

## 17. Admin UI

Blazor Server + Fluent UI Blazor, local accounts, Active Directory or Entra ID login, roles `Admin` (everything) and `Viewer` (read-only). Pages:

| Page | Content |
|---|---|
| Dashboard | Health, last runs per integration, dry-run status, queue backlogs, open alerts and candidates, credential expiry |
| Inventory | Whole inventory: all devices (with TOPdesk link) and unlinked records/clusters. Filters (template, type, role, source, activity, linked/unlinked). Device detail: merged fields with provenance per field, all source records with match evidence, identifiers history, network adapters, software, relations (hypervisor/VMs), change history, planned or written TOPdesk changes |
| Mappings | Match candidates and conflicts: link, unlink, dismiss, mark serial/MAC as shared. Software mapping: raw titles → product, publisher aliases, exclusion rules, version granularity |
| Integrations | Add, edit, test, enable/disable, dry-run toggle per integration (AD, Intune, Falcon, Splashtop, vCenter (multiple), TOPdesk, push agent keys). Credentials write-only. Schedule per integration, "run now" |
| TOPdesk mapping | Templates, field mapping (field IDs, dropdown options), ownership mode per field, ignore and suppression field |
| Rules | Source priorities per field, timeouts, inactivity thresholds per class, serial/MAC/hostname blocklists, hostname scoring weights |
| Alerts | All notifications with status, history, suppression, re-send; per type: channel (e-mail / TOPdesk incident / both), recipients, mode, thresholds; SMTP settings with test mail |
| Dry run | Planned actions of dry-run runs (section 18) with diff view, filter and CSV export |
| Audit | Every configuration and manual change (who, when, old/new, secrets masked) |

All settings are stored in the database (`settings`, `integrations`, `field_mappings`, `rules`, …), versioned in `config_audit`. Secrets are encrypted with ASP.NET Data Protection (key ring protected by certificate or Key Vault) and never returned to the browser.

---

## 18. Dry run

Dry run is a first-class mode, not a test switch.

- **Scopes:** global switch, per integration (a source can be in dry run while others are live), per write type (TOPdesk field updates, software assets, grids, relations, notifications e-mail, notifications TOPdesk incident).
- **Effect:** reads from all sources and from TOPdesk happen normally; matching, merging and alert evaluation run normally and are stored in TopFeed. **Nothing is created or changed in TOPdesk and no e-mail or incident is sent.** Every action that would have happened is written to `planned_actions` (run, type, target, payload, before/after, reason).
- **Default:** a fresh installation starts in global dry run. Switching to live requires an admin action that is audited.
- **Simulation of the first live run:** a dry-run run can be marked "baseline preview" to show exactly what the first live run would write and send (including the baseline alert report).
- **Isolation:** dry-run results never mark TOPdesk state as pushed (`topdesk_pushed_state` stays untouched), so switching to live produces the full set of real writes.
- **Fake integrations** for demo and testing: each adapter has a fake implementation with generated data (configurable fleet size), selectable in the integration settings of non-production environments.
