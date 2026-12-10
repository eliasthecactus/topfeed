# Review: TopFeed spec v0.2, matching and data quality

Scope: sections 3 (data model), 4.1 (matching), 4.2 (field mastering), 4.3 (software), 4.4 (inactivity / ghosts), plus the notification defaults in 6 as far as they follow from these.
Perspective: CMDB reconciliation with Intune, AD, CrowdStrike Falcon, Splashtop and TOPdesk.

## 0. Verdict

The spec is better than most I have seen at this stage: sticky binding, a serial blocklist, MAC matchability, hostname only with corroboration, field-level provenance, full-state software with an empty-list guard, and an outbox. The serial > MAC > hostname order is right and I keep it everywhere below.

The weak spots are not in the order. They are in **what each step trusts** and in **which sources can actually reach which step**:

1. **Two of five sources are hostname-only.** AD has no serial and no MAC. Splashtop usually has neither in usable form. For those sources, step 3 is the main path, not a rare fallback. With the current corroboration table, many AD records (servers, Macs, Linux, devices without push agent) and almost all Splashtop records fail corroboration. That produces a constant stream of `hostname_uncorroborated` alerts.
2. **Sticky binding is trusted too much.** Cloned agent IDs (golden images, VDI), duplicate Falcon AIDs, re-used AD computer accounts and motherboard swaps all break the idea that one source ID means one physical device. Step 0 only re-validates when a different valid serial appears.
3. **The corroboration count can be gamed by the fleet itself.** In a standardized fleet, "same manufacturer + model" and "same OS family" are true for almost every pair of devices, so "two corroborators" is met by almost any hostname collision, including the classic case of a same-model break-fix replacement with the same hostname and user.
4. **One TOPdesk software asset per software + version will not work at 5'000 devices.** Browser, Teams, Zoom and Office builds produce link churn that TOPdesk's API and its users will not cope with.
5. **Day one will produce thousands of alerts.** There is no baseline, no volume circuit breaker, no guard against a failing source causing mass "inactive" or mass "deleted" results, and no use of the TOPdesk asset status (in stock, in repair) to suppress expected inactivity.

All of these can be fixed without changing the architecture. The concrete proposals follow, and section 8 lists them in priority order.

---

## 1. Matching failure modes (4.1)

### 1.1 Scenario table

| # | Scenario | What the spec does today | Consequence | Fix |
|---|---|---|---|---|
| 1 | **Motherboard swap** (vendor repair). Serial is often re-programmed by the technician, often not (blank, `To be filled by O.E.M.`, or the board's own serial). Onboard NIC and usually the Wi-Fi MAC change too. | Step 0: serial changed to a different valid serial, so matching runs again. Step 1 finds nothing, step 2 finds nothing (MACs are new), step 3 may fail. Result: unknown device. If the serial became a dummy value, there is no re-validation at all and the old serial stays on the device. | Duplicate device, `unknown_device` alert for a device that is in TOPdesk, then `device_inactive` for the "old" one 60 days later. Wrong serial in TOPdesk. | Add a **hardware change detection** rule after step 0: if a sticky record (agent_id, Intune id, Falcon AID, Entra/AD ID) stays the same and the serial or the full MAC set changes, **keep the binding**, log `hardware_changed` in history and raise one `hardware_change` notice ("serial in TOPdesk should become X"). Only if *all* sticky IDs of the device change at the same time is it a new device. |
| 2 | **Re-imaging / Autopilot reset / re-enrolment.** New agent_id (if stored on the OS disk), new Falcon AID, new Intune `managedDevice.id`; old Intune record stays until a cleanup rule deletes it. AD account is often re-used. | New records match by serial (good). Old records stay linked and go stale. | Old Intune record later flips to `is_deleted` and the spec treats "Intune deleted" as a **hard-disable** for the device although the new Intune record is active. Device is flagged inactive. Same for Falcon (old AID stays "last seen 40 days ago"). | Allow **multiple records per source per device**, mark the older one `superseded_by` when a newer record of the same source binds to the same device. Hard-disable and timeout signals are evaluated per source **over the freshest non-superseded record only**. Report superseded records as source hygiene (weekly), not as alerts. |
| 3 | **Cloned agent identity** (golden image, VM template, P2V, disk restore). Push agent GUID and Falcon AID (sensor installed in the image without removing the AG value / without `NO_START=1`) are identical on many machines. | Step 0 sticky binding glues all clones onto the first device. Re-validation only happens if the serial changes to a different valid serial. VMs often have blocklisted or template serials, so no re-validation happens. `(agent_id, collected_at)` idempotency and "older payload is not merged" make the clones overwrite each other in turn. | One device row that flaps between hostnames, IPs and users every hour. Field history fills up, TOPdesk gets constant updates, the other clones are invisible. For Falcon this is also a real security problem (sensor identity broken). | (a) Push agent stores the SMBIOS UUID and serial next to its GUID and **regenerates the GUID** when they differ at startup. (b) In TopFeed, detect **identity instability**: same `source_record_id` reporting more than 2 different hostnames or serials/SMBIOS UUIDs within 7 days, then set `identity_unstable = true` on the record, stop using it as a sticky key, stop mastering fields from it and send one `match_conflict` to admins (for Falcon: to security, "duplicate AID"). |
| 4 | **VMs.** VMware serials (`VMware-42 1a ...`) and Hyper-V/Azure serials are actually **unique per VM** unless cloned with the same BIOS UUID. VirtualBox and some KVM builds give generic values. | The blocklist removes "VMware/Hyper-V/VirtualBox generic serials", which in practice tends to be implemented as a prefix match and removes *all* VM serials. VMs then fall to MAC (often blocklisted OUI) and hostname. | Servers and persistent VMs end up uncorroborated or unknown, although they had a perfectly good identifier. | Do not blocklist VM serials by vendor prefix. Blocklist only literal dummy values. Use the **SMBIOS UUID** as the VM identity (push agent reports it; vCenter/Hyper-V would too if added later). Treat the "more than N devices" rule (see 1.3) as the real protection against template serials. |
| 5 | **Non-persistent VDI** (Citrix MCS/PVS, AVD pooled, Horizon instant clones). Machine identity is rebuilt at every logoff or daily. Falcon in VDI mode (`VDI=1`) identifies hosts by hostname and may re-use or create AIDs. | Every rebuild yields new records, unknown devices, inactivity alerts for the previous incarnations. | Hundreds of alerts per week from a single pool. | Add `device_class = vdi_nonpersistent` (detected by configurable hostname pattern / OU / Falcon VDI flag / Citrix registry key reported by the push agent). For this class: match by hostname only within the pool, **no** `unknown_device`, **no** inactivity, **no** software sync, at most one TOPdesk asset per pool (or none). Persistent VDI is treated like a normal VM. |
| 6 | **Intune BYOD and phones.** For personally owned Android Enterprise (work profile) Intune does not get serial or IMEI. MAM-only devices are not `managedDevices` at all. Device names on phones are user-chosen or Intune-generated (`jdoe_iPhone_12/9/2026_10:31 AM`). Android reports `02:00:00:00:00:00` when the MAC cannot be read. | No serial → MAC (sentinel is locally administered, so filtered: good) → hostname, which is meaningless on phones. Result: `unknown_device` or `hostname_uncorroborated` for every personal phone. | Dozens to hundreds of useless alerts, and pressure to create TOPdesk assets for private phones. | Read `managedDeviceOwnerType`. **Personal devices: out of scope by default** (store, no TOPdesk link, no alerts). For corporate mobiles: add **IMEI/MEID** (and eSIM second IMEI) as identifiers within the serial step (they are hardware identifiers of the same quality, so the order serial > MAC > hostname is not touched). **Hostname matching is disabled for `device_class = mobile`.** |
| 7 | **CrowdStrike duplicate AIDs after reimage** (sensor reinstalled, new AID) and the reverse (old AID hidden, comes back after restore). | New AID matches by serial (good). Old AID stays linked. Hidden hosts are not returned by the default hosts query, so they become `is_deleted` without being retired. | Same as #2: false hard-disable, false ghost and coverage confusion. | Same superseded handling as #2. Query hidden hosts explicitly and map "hidden" to `is_hidden`, not to `is_deleted`. |
| 8 | **Docking station / USB dongle MACs.** Falcon reports only one MAC (the current primary interface) **without adapter type**. Intune's `ethernetMacAddress` on notebooks without RJ45 is almost always the dock or dongle. Many docks use Realtek chips, the same OUI as onboard NICs, so OUI blocklisting does not work. With desk sharing, the same dock MAC appears on a different notebook every day. With MAC pass-through (Dell/HP/Lenovo BIOS option) the dock presents a notebook-specific MAC instead. | `usb_dock` exclusion only works if the source tells you the type. Falcon/Intune MACs are `unknown` and therefore matchable. "Assigned to more than one active device" only triggers after the second device has been seen, so the first binding is already wrong. | Wrong merges (MAC is the only key when serial is missing), and alerts flipping daily in hot-desk areas. | (a) Only MACs from sources **that classify adapters** (push agent) are matchable by default. Push agent classifies by bus, not by description: `Get-NetAdapter -Physical`, `HardwareInterface`, `ConnectorPresent`, PnP device ID prefix (`PCI\` vs `USB\`, Thunderbolt parent). (b) MACs from Falcon/Intune become matchable only if the same MAC is known as an onboard adapter of a device from the push agent. (c) **Stability learning:** a MAC is matchable only after it has been seen on one device for at least 14 days and never on another device in the last 90 days. A MAC ever seen on two devices is permanently `shared` until an admin clears it. |
| 9 | **MAC randomization.** Windows "random hardware addresses", iOS/Android private Wi-Fi addresses. | Covered by the locally administered bit. Good. | Note: Wi-Fi MAC on corporate SSIDs can be pinned to hardware by Wi-Fi profile, but do not rely on it. | Keep. Also store the LAA MACs (for diagnostics) but never index them for matching. |
| 10 | **Splashtop data quality.** In practice you get a computer name (set at streamer deployment, often renamed by users, often still the golden-image or a previous name, not updated after a Windows rename depending on streamer settings), group, OS, online state and last session. Serial/MAC are missing or unreliable. Re-installed streamers create a new client ID with the same name. | Always step 3. Corroborators available: OS family, maybe IP. Usually fewer than 2. | `hostname_uncorroborated` for most Splashtop records, and Splashtop is exactly the source the spec needs for ghost detection. | Treat Splashtop as a **weak attach-only source** (see 1.2). Best fix: the push agent reads the Splashtop client/computer ID from the streamer's registry and reports it, then the link is deterministic. |
| 11 | **AD computer account re-used for a replacement device** (same name, `djoin` / "reset account" / Autopilot hybrid join with existing object). The AD object then legitimately belongs to new hardware. | Sticky binding keeps the AD record on the **old** device. | Old device stays "active" through AD `lastLogonTimestamp`, so inactivity never fires; the new device lacks AD data. | For hostname-linked records (AD, Splashtop) add **handover re-evaluation**: when a strong-keyed device with the same hostname appears and the currently bound device has had no strong-source heartbeat for more than 7 days, move the binding to the new device and log it. If both are active, escalate. |
| 12 | **AD NetBIOS truncation.** `cn`/`sAMAccountName` are cut at 15 characters; Falcon/Intune report the full DNS name. | Normalization does not handle this. | Long hostnames never match. | Use `dNSHostName` from AD; compare first-15-characters when one side is exactly 15 characters long. |
| 13 | **Staging and default hostnames**: `MINWINPC`, `MININT-xxxx` (WinPE/OSD), `localhost`, `ubuntu`, `WIN-xxxx`, `DESKTOP-xxxx` before rename, `Johns-MacBook-Pro`. | Hostname is used as-is. | Wrong candidates during staging, noisy alerts. | Add a **hostname blocklist** (regex, analogous to the serial blocklist) and exclude these from step 3. |
| 14 | **Serial normalization collisions.** Removing separators is fine, but short generic serials across vendors (white boxes, some NUCs) can collide, and the manufacturer string differs per source (`HP`, `Hewlett-Packard`, `HP Inc.`; `LENOVO`; `Dell Inc.`). | Serial alone is the key. | Rare but nasty wrong merges. | Key = (normalized manufacturer, serial), with a manufacturer alias table. A serial match with **contradicting manufacturer** is a conflict, not a match. |
| 15 | **Record has a valid serial that matches nothing, but its MAC matches a device with a different serial.** | Step 2 is skipped because a valid serial exists. Result: unknown device. | Motherboard swap or MAC re-use goes unnoticed. | Keep the order (MAC is not used to *match*), but run the MAC lookup as a **diagnostic** and attach "possible hardware change of device X" to the `unknown_device` alert. |
| 16 | **Processing order dependency.** If the AD record of a new device is processed before its Falcon record, AD creates a pending device without serial; Falcon then cannot match it by serial. | Step 4 creates a `devices` row for every unmatched record of any source. | Two pending devices for one machine, result depends on job timing. This violates the "deterministic" and "idempotent" principles. | **Only sources with a hardware identifier (push agent, Intune, Falcon) may create devices.** AD and Splashtop records that do not match stay unbound (`device_id` null) and are retried on every run. Add an explicit automatic **merge of pending devices** when a strong key later unites them (pending devices have no TOPdesk link, so this is safe), with a `merged_into_device_id` tombstone. |

### 1.2 Source capability classes

Make the capabilities explicit per source instead of running the same pipeline for all:

| Source | Hardware ID | Can create device | Can master fields | Counts for inactivity | Notes |
|---|---|---|---|---|---|
| Push agent | serial, SMBIOS UUID, classified MACs, cross IDs | yes | yes | yes | Most trustworthy, but only where installed. |
| Intune | serial (corporate), IMEI, MACs (unclassified) | yes (corporate only) | yes | yes | Personal devices: store only. |
| Falcon | serial, one MAC (unclassified) | yes | yes | yes | Watch for duplicate AIDs. |
| AD | none (objectGUID only) | **no** | hostname, OS, domain/OU only | yes, if bound by identity anchor; otherwise no | Hostname-only, handover logic. |
| Splashtop | none | **no** | no (except `splashtop_last_seen`) | **no** (only for ghost detection) | Attach-only. |

### 1.3 Cross-source identity anchors (inside step 0, order unchanged)

The single most effective improvement: let the push agent report the **foreign IDs** it can read locally:

- Entra device ID (`dsregcmd /status`) and AD objectGUID (already in the payload),
- Intune device ID (`HKLM\SOFTWARE\Microsoft\Provisioning\OMADM\MDMDeviceID\DeviceClientId`),
- Falcon AID (`HKLM\SYSTEM\CurrentControlSet\Services\CSAgent\Sim\AG`),
- Splashtop client ID (streamer registry),
- SMBIOS UUID.

Then AD, Intune, Falcon and Splashtop records are linked **deterministically** to the device of that agent. Also: for hybrid-joined devices the Entra `deviceId` equals the AD `objectGUID`, so AD ↔ Intune links do not need a hostname at all.

This does not change serial > MAC > hostname: it is not a heuristic, it is a stated fact from the device itself, and belongs in step 0 ("deterministic link") rather than in the hostname corroboration table where the spec currently puts the Entra/AD ID. **Please confirm with the product owner that "explicit cross-ID reported by an agent on the device" counts as a deterministic link and not as a fourth heuristic.**

### 1.4 Smaller points in 4.1

- **"Values that appear on more than N (default 3) distinct devices"** is circular: matching merges records by serial, so a serial never ends up on more than one device. Define it as "the same serial is reported by more than N source records of the same source that are simultaneously active with different hostnames or SMBIOS UUIDs". N = 2 is enough.
- **Step 1 "more than one device"** should only happen through data corruption. Add a partial unique index on (manufacturer, serial) for valid serials. The real duplicate case is **in TOPdesk** (two assets with the same serial), which step 4 does not handle: TOPdesk lookup with more than one hit must go to `match_conflict`.
- **Step 0 re-validation** should trigger on: serial changes (also to invalid/empty), SMBIOS UUID changes, manufacturer changes, or more than 2 hostnames in 7 days. Not only on "different valid serial".
- `match_method = sticky` loses information. Keep the original method and add `last_validated_at`.
- Step 5 stores data for ignored devices: good. But ignored devices must still take part in **conflict detection**, otherwise a wrong serial on an ignored asset silently captures other records.

---

## 2. Hostname corroboration (step 3)

### 2.1 What is wrong with "at least two, none contradicts"

1. **Attributes are not independent in a standardized fleet.** If 80 % of devices are HP EliteBook 840 G9 with Windows 11, "manufacturer + model equal" and "OS family equal" are true for 80 % of *all* device pairs. Two corroborators are met without any real evidence.
2. **The classic wrong merge passes.** Break-fix replacement: same model, same hostname (hostname by user or by role), same user, OS equal. Three corroborators, no contradiction because the AD record has no serial.
3. **The Entra/AD ID is treated as one corroborator among others**, although it is effectively a key (see 1.3).
4. **AD and Falcon cannot corroborate each other** with this table: AD has no model, no user, no IP. Only OS family. Falcon reports `machine_domain` and `ou`, which are perfect corroborators for AD, but they are not in the table. Servers without push agent and without Intune will always be `hostname_uncorroborated`.
5. **IP within 24 h** is weak: DHCP leases, VPN pools and NAT re-use addresses within hours.
6. **Model contradiction is too strict**: Lenovo reports the MTM (`20XW0026MZ`) in Intune and Falcon and the friendly name (`ThinkPad X1 Carbon Gen 9`) via WMI `Win32_ComputerSystemProduct.Version`; HP adds "Notebook PC". Without a model alias table you get false contradictions.
7. **No temporal plausibility.** The most useful signal for "replacement vs. same device" is whether the candidate is *still active* from strong sources.

### 2.2 Proposed scoring

Keep step 3 as tertiary. Replace the count with a weighted score, with vetoes, a minimum score and a margin to the second-best candidate.

**Preconditions** (otherwise skip step 3): hostname not on the hostname blocklist, `device_class` not `mobile` / `vdi_nonpersistent`, and the hostname is **unique among active devices** (if two active devices carry the name, escalate directly).

**Vetoes** (any one → no match, escalate with reason):

| Veto | Condition |
|---|---|
| Serial | both sides have a valid serial, and they differ |
| Identity anchor | both sides have an Entra/AD/Intune/Falcon ID for the same source type, and they differ |
| Manufacturer | both known (after alias normalization), different |
| OS family | both known, different |
| Handover | the candidate's strong sources stopped reporting before the record's first activity, with gap > 7 days (looks like replacement, not the same device) |

**Weights** (rarity-weighted where it matters):

| Attribute | Points | Note |
|---|---|---|
| Domain + OU path equal (AD ↔ Falcon `ou` / push agent) | 15 | Main corroborator for servers. |
| Model family equal | 5 to 15 | `15 × (1 − share of fleet with that model)`, minimum 5. A model that 60 % of the fleet has is worth 6. |
| Hardware fingerprint equal (RAM ± 5 %, disk size ± 5 %, CPU model) | 10 | Only where both sides report it. |
| OS build equal (normalized, e.g. `26100`) | 5 | Weak in managed fleets. |
| Primary/last user equal (UPN) | 10 | 0 if the user is in a configured "shared / IT staff" group or the device is shared/kiosk. |
| Same private, non-VPN IP within ± 1 h | 10 | 0 for configured VPN/NAT ranges. |
| Temporal continuity: candidate seen by a strong source in the last 7 days **and** record active in the same window | 15 | Strongest non-ID signal. |
| Soft contradictions: model family different (after alias table) | −15 | Not a veto because of aliasing. |
| RAM or disk differ by more than 25 % | −10 | Upgrades exist. |

**Decision:**
- Score ≥ 40, no veto, and best − second-best ≥ 20 → match, `confidence = 60`.
- 25 to 39 → for attach-only sources (AD without anchor, Splashtop): bind as **weak link** (`match_method = hostname_weak`), use only for ghost detection and the `last_seen` of that source, never for field mastering or inactivity, no alert. For other sources: `match_candidates`, alert as today.
- < 25 → `match_candidates`, but only alert if the record is active within 14 days (see 7).

Store the full evidence (each attribute, value on both sides, points) as `match_evidence jsonb` on the binding, so the "explainable" principle also holds for matching, not only for fields. Calibrate weights in phase 0 against the dry-run data: export all step-3 decisions and have support label 100 of them.

---

## 3. Field mastering (4.2)

1. **Absolute timeouts make fields flap after every holiday.** With `timeout_days = 14`, a notebook that is off for 3 weeks loses its push agent as winner; Intune (`HP EliteBook 840 14 inch G9 Notebook PC`) or Falcon wins, the value is pushed to TOPdesk, then switches back when the device returns. That means TOPdesk churn, history noise and `respect_manual` conflicts. **Fix:** fallback only when another source has *fresher* data for the device by more than `timeout_days` (relative staleness). If all sources are stale, freeze the last winner.
2. **Source failures cause mass fallback.** If the Falcon job fails for 2 weeks, all Falcon-mastered fields fall back. **Fix:** do not evaluate timeouts for a source whose last successful full sync is older than 2× its interval (freeze instead).
3. **Volatile vs. stable fields.** Priority-wins is right for `model`, `serial`, `cpu`. For `ip`, `last_logged_on_user`, `os_version`, `bitlocker_state` it should be **freshest-wins among non-stale sources**. Add `mastering_mode` (`priority` / `freshest`) per field.
4. **`primary_user` mixes two meanings.** Intune primary user (assigned / enrolment user) and push agent "last logged-on user" are different facts. Make them two fields; map only one of them to the TOPdesk person, and resolve UPN → TOPdesk person explicitly (person not found → no write, not a wrong person).
5. **"Null never overwrites" should also cover sentinel values**: Graph `physicalMemoryInBytes` is `0` unless explicitly selected (beta, per device), Intune `totalStorageSpaceInBytes` 0, Falcon `Unknown`. Add per-field "treat as null" values.
6. **Value normalization per field before comparison**: OS version (`10.0 (26100)` in AD, `10.0.26100.2605` in Intune, `26100` in Falcon), model (MTM ↔ friendly name alias table), manufacturer alias table, disk in GB with consistent rounding (vendor GB vs. GiB). Without this, "changed value" detection pushes cosmetic changes to TOPdesk.
7. **AD timeout default.** `lastLogonTimestamp` replicates only every 9 to 14 days (`ms-DS-Logon-Time-Sync-Interval`). With 14 days AD will "time out" for active devices. Use `max(lastLogonTimestamp, pwdLastSet)` and an AD timeout of at least 45 days (machine password rotates every 30 days by default).
8. **Rule 5 has a known blind spot:** a value that legitimately disappears (second disk removed, user left) is never cleared. Acceptable, but document it and allow "explicitly empty" from the push agent (e.g. `"disks": []` with a completeness flag, same pattern as software).

---

## 4. Software reconciliation (4.3)

### 4.1 Pitfalls

**Name normalization across sources.** The same product appears as:

| Source | Example |
|---|---|
| Registry (push agent) | `Mozilla Firefox (x64 de)`, older builds `Mozilla Firefox 115.5.0 ESR (x64 de)` |
| Registry | `Microsoft 365 Apps for enterprise - de-de` and `- en-us` (language packs = separate entries), `Microsoft Office Proofing Tools 2016 - Deutsch` |
| Registry | `Java 8 Update 431 (64-bit)` with version `8.0.4310.11`; `7-Zip 24.08 (x64)` |
| Falcon Discover | vendor-normalized names, sometimes different version semantics (file vs. product version), plus executables it has seen running |
| Intune detected apps | Win32 inventory refreshed by the Intune Management Extension roughly every 7 days, includes MSIX/Store apps; on mobile, every app with its version |

Regex rules alone will not hold. Use a layered approach:
1. **Source-specific pre-cleaning**: strip architecture (`(x64)`, `(64-bit)`, `x86`), locale (`de-de`, `(x64 de)`), embedded version numbers, `Update N`.
2. **Publisher alias table** (`Microsoft Corporation`, `Microsoft Corp.`, `Microsoft` → `Microsoft`).
3. **Stable product keys where available**: MSI `UpgradeCode` (stable across versions of a product family) from the push agent, Appx `PackageFamilyName` for Store/MSIX, Falcon's normalized product/vendor fields. Prefer these over names.
4. **Persistent alias table** (source, raw name, raw publisher) → catalog entry, curated by an admin. Regex rules only *suggest* mappings; unmapped titles stay in a `pending_review` state.
5. **Keep the raw entries.** Today only the last `raw_payload` is stored (and only 180 days), so changing a name rule cannot be re-applied to historical data. Add `software_raw_entries` (see 5) and re-map from there.

**Union over sources inflates versions.** If the push agent reports Chrome `131.0.6778.86` and Intune (7-day refresh) still reports `131.0.6778.70`, the effective list contains both versions and the device is linked to two Chrome assets. **Fix:** the effective list is per (device, **product**), and the version is mastered like a field: freshest report among non-stale sources wins (push agent > Falcon > Intune on ties). The union applies to products, not to versions.

**Per-user installs.** Zoom, Teams (classic), Spotify, VS Code user installer, Chrome user installer live in `HKCU` / `%LOCALAPPDATA%`. A push agent running as SYSTEM only sees hives of logged-on users. Combined with "full state per source", the app disappears every time the user is logged off and reappears next time: TOPdesk link removed and re-added daily. **Fix:** (a) the agent loads all profile hives (`NTUSER.DAT`) or reports per-user entries with `scope = user` and `user_sid`, and a flag whether all profiles were enumerated; (b) **hysteresis for removals**: an installation is removed only after it is missing in at least 2 consecutive reports **and** for at least 7 days. The same hysteresis applies to 4.3.2 (source timeout).

**Store / MSIX apps.** Every Windows device has 60 to 100 provisioned Appx packages (`Microsoft.WindowsCalculator`, `Microsoft.ZuneMusic`, ...). New Teams and new Outlook are MSIX and do not appear in the Uninstall registry key, so a registry-only push agent misses them. **Fix:** the agent enumerates Appx/MSIX packages, but inbox/provisioned Windows packages are excluded by default (publisher `CN=Microsoft Corporation...` + provisioned + system), and only allow-listed Store apps are kept.

**Noise by default.** VC++ redistributables, .NET runtimes, drivers (`Realtek Audio Driver`, `Intel(R) ...`), vendor bloat (`HP Wolf Security`, `Dell SupportAssist`), SDKs, Linux packages (a server has 1'500 dpkg/rpm packages), browser extensions. `is_excluded` defaults to `false`, so everything not explicitly excluded goes to TOPdesk. **Invert this: allow-list by default, permanently, not only in phase 2.**

**Mobile apps.** Intune detected apps on phones: app versions change weekly, personal devices list only managed apps. Recommendation: no software sync for mobile by default (answers open question 4).

**Intune API cost.** Per-device `detectedApps` means 5'000 Graph calls per run. Use the Intune export API (report `AppInvByDevice` / `AppInvRawData` via `exportJobs`) once per day instead of per-device calls every 60 minutes.

### 4.2 "One TOPdesk asset per software + version"

Not wise as default. Numbers: the spec's own target is 20'000 versions. Chrome, Edge, Firefox, Teams, Zoom, Webex, M365 Apps, Acrobat Reader update every 1 to 4 weeks. With 5'000 devices and ~8 fast-moving products, that is roughly 40'000 link removals plus 40'000 link creations **per patch cycle**, each a separate TOPdesk API call, plus a new software asset per build. TOPdesk users will see asset lists with 300 Chrome entries, and the "unused" status after 90 days just moves the clutter around. Granularity per catalog entry (4.3.3 last bullet) helps, but changing granularity later leaves orphaned TOPdesk assets and is not specified.

**Recommendation:**

| Level | Use | TOPdesk object |
|---|---|---|
| **Product** (default) | all allow-listed software | one software asset per product (e.g. "Mozilla Firefox") |
| **Release / edition** (opt-in per product) | where licensing or support differs: Office 2016 vs. 2021 LTSC, Acrobat Pro vs. Standard vs. Reader, AutoCAD 2024 vs. 2025, SQL Server 2019 vs. 2022 | one software asset per product + release/edition |
| **Build** | never in TOPdesk | stays in TopFeed (and Falcon/Intune) |

The installed build per device goes into a **data grid on the hardware asset** (product, version, source, last seen), written as one update per device and changed only when something changes. That answers open question 2: data grid for the per-device view (one write per device, readable), asset links only at product/release level for reverse lookup ("who has Visio?"). Also note that **edition** often matters more than version (Acrobat Pro and Reader share installers; Visio/Project Standard vs. Pro) and usually needs a detection rule (registry value, license file), not the display name.

Software assets should not be created automatically for unknown titles even after phase 2: new titles go to `pending_review`, a weekly digest to the asset manager lists the top 20 new titles by install count.

---

## 5. Data model (section 3)

### 5.1 Structural changes

1. **New `device_identifiers` table** instead of single columns on `devices`:
   `device_id`, `id_type` (`serial`, `smbios_uuid`, `imei`, `mac`, `entra_device_id`, `ad_object_guid`, `intune_id`, `falcon_aid`, `splashtop_id`, `agent_id`), `value` (normalized), `manufacturer_norm` (for serial), `device_source_record_id`, `valid_from`, `valid_to`, `is_matchable`, `state` (`active`, `superseded`, `shared`, `blocked`).
   This gives serial history for motherboard swaps, several IMEIs, MAC stability learning, and replaces the stored `is_matchable` on `network_adapters`, which depends on global state ("assigned to more than one device") and therefore cannot be a stable per-row column. Partial unique index on (`id_type`, `manufacturer_norm`, `value`) where `state = 'active'` and `id_type` is a hardware key.
2. **`device_field_values` keyed by source record, not by source.** Unique (`device_id`, `field_key`, `source_id`) breaks as soon as a device has two Intune records or two Falcon AIDs (re-enrolment, reimage). Use `device_source_record_id` and pick the freshest non-superseded record per source during mastering.
3. **`devices.lifecycle_state` mixes two dimensions.** `pending_topdesk` is a TOPdesk link state, `inactive`/`disabled` are activity states. A pending device can also be inactive. Split into `topdesk_link_state` (`linked`, `pending`, `not_in_scope`) and `activity_state` (`active`, `inactive`, `disabled`, `orphan`).
4. **`devices` is missing**: `merged_into_device_id` (tombstone for merges, keeps old IDs resolvable), `ownership` (`corporate`, `personal`, `unknown`), `chassis_type`, `smbios_uuid` (or via identifiers), `is_vdi` / `persistence`, `expected_inactive_until` (or read from TOPdesk, see 7), `hostname_previous` (or history).
5. **`device_source_records` is missing**: normalized `hostname`, `serial`, `manufacturer` as real columns (needed for re-validation, conflict queries and the handover logic; jsonb queries over 5'000 × 5 records every run are avoidable), `first_seen_at`, `superseded_by`, `identity_unstable`, `is_hidden`, `bound_at`, `bound_by` (user for manual links), `match_evidence jsonb`, `last_validated_at`. `match_method` should drop `sticky` and add `identity_anchor`, `hostname_weak`.
6. **`network_adapters`**: add `bus_type` (`pci`, `usb`, `thunderbolt`, `virtual`, `unknown`), `is_physical`, `connector_present`, `first_seen_at`, `device_source_record_id`. Global index on `mac_address` (the uniqueness is per device, but matching needs a lookup across devices).
7. **`software_catalog` uniqueness with nullable publisher**: in PostgreSQL `NULL` is distinct by default, so (`normalized_name`, `NULL`) can exist many times. Use `UNIQUE NULLS NOT DISTINCT` (PG 15+) or a non-null canonical publisher. Better: a catalog key `product_key` (from UpgradeCode / PackageFamilyName / curated alias) plus a `software_publishers` alias table.
8. **Software levels**: split into `software_products` (catalog), `software_releases` (optional edition/major, carries `topdesk_software_asset_id`), and `software_versions` (raw normalized builds, no TOPdesk ID). Granularity changes then re-map versions to releases without orphaning TOPdesk assets.
9. **New `software_raw_entries`**: (`source_id`, `raw_name`, `raw_publisher`, `raw_version`, `product_code`/`upgrade_code`/`package_family_name`) → `software_version_id` (nullable while unmapped), `mapping_rule_id`, `first_seen_at`. `device_software_installations` references the raw entry and the mapped version.
10. **`device_software_installations`**: add `scope` (`machine`, `user`), `user_sid`/`user_upn` for per-user installs, `architecture`, `install_date`, `missing_since` (for removal hysteresis). Note: the PK will collapse x86 and x64 of the same version, which is fine if `architecture` is not needed in TOPdesk, otherwise include it.
11. **`notifications`** needs `status` (`open`, `acknowledged`, `suppressed`, `resolved`), `suppressed_until`, `suppressed_by`, `topdesk_incident_id`, `occurrence_count`, `last_seen_condition_at`. Without suppression, the 7-day re-notify will keep re-sending everything nobody acts on.
12. **`match_candidates`** needs a unique open entry per (`device_source_record_id`) for idempotency, and a link to the notification.
13. **Missing audit tables**: `device_merges` / `binding_history` (who linked, split or merged what, when, why). `device_field_history` covers fields only; changes of identity are more important to audit than field changes.
14. **Source health snapshot**: per sync run store `records_returned`, `records_missing_vs_previous`, so mass-deletion guards (section 7) can be evaluated.
15. **`raw_payload` retention**: 180 days of only the *last* payload is fine for debugging, but re-processing after rule changes needs the raw software entries (item 9), not the payload.

---

## 6. Inactivity and ghost detection (4.4)

1. **"CrowdStrike host hidden or containment-only" must not be a disable signal.** Network containment is an active incident response (the device was isolated on purpose). Mailing "Device inactive, check for retirement" for a contained host is wrong and could lead to someone retiring evidence. Remove containment. "Hidden" is a reasonable signal, but hidden hosts must be queried explicitly (they are not in the default host list).
2. **Hard-disable per source over the freshest record only** (see 1.1 #2). An old Intune record deleted after re-enrolment, or an old AD account disabled after a rename, must not mark the device as disabled.
3. **AD disabled is not a retirement signal for devices that left AD on purpose.** During a hybrid-join → Entra-join migration, organizations disable the old computer objects. Every migrated device then becomes a ghost (Falcon/Splashtop active, AD disabled). Only treat "AD disabled" as relevant if the device is still expected to be AD-joined (Intune `joinType` = hybrid, or push agent reports domain membership).
4. **Use the TOPdesk asset status.** Devices in stock, in repair, loan/spare pool, exam laptops, devices of people on long leave are expected to be offline for months. Inactivity alerts only for TOPdesk status "in use" (configurable list). Optionally an "expected inactive until" date field in TOPdesk, set by support, suppresses alerts without any TopFeed UI.
5. **Weak links must not keep devices alive.** `max(last_seen_at)` over all sources includes Splashtop and AD records matched by hostname; a re-used AD account or a Splashtop entry of a replacement device keeps the old device "active" forever. Inactivity uses only records bound by serial, MAC, identity anchor or strong hostname score.
6. **Source outage guard.** If a source's last successful full sync is older than 2× its interval, exclude it from timeout and inactivity evaluation (freeze). If a source run returns more than 5 % fewer records than the previous run, do **not** set `is_deleted` for the missing ones until 2 consecutive runs confirm it. Otherwise one broken pagination or a revoked Graph permission produces hundreds of `topdesk_only` and `ghost_device` alerts.
7. **Case B overlaps with `unknown_device`.** "Missing in TOPdesk but active in Falcon/Splashtop" is true for every unknown device. Ghost = TOPdesk status inactive/archived, or a confirmed disable/delete in AD/Intune, **and** activity in Falcon/Splashtop. Pending devices are handled by `unknown_device` only.
8. **Race conditions during reimage/handover.** Require the disabling condition to hold for at least 14 days and the agent activity to be at least 7 days later than the disable event before raising a ghost alert.
9. **Per-class thresholds.** Spec default 60 days, phones 30 days. Proposed: notebooks/desktops 60 days (90 for schools with semester breaks), corporate phones 45 days (30 days alerts on travel/holiday too often), **servers 7 days** (a silent server is a real signal, different recipient), persistent VMs 30 days, non-persistent VDI never.
10. **Case C (agent gap) is valuable**, more than its "disabled by default" suggests: a Windows device active in Intune but without Falcon for more than 7 days is a security finding. Keep it off at go-live, but plan to enable it as a weekly digest to security once data quality is confirmed, with class exclusions (mobile, appliances, Linux without license, VDI).
11. **Source hygiene report** (weekly, admins only, not alerts): duplicate Falcon AIDs per serial, superseded Intune records, Splashtop entries with names not matching any device, AD accounts without any other source. This is where the data quality work actually gets done; it does not belong in the support queue.

---

## 7. Alert fatigue (6)

### 7.1 Expected volume with current defaults

Rough estimate for 5'000 devices on the first productive day, from comparable projects:

| Type | Likely count day 1 | Why |
|---|---|---|
| `unknown_device` | 200 to 800 | phones (incl. personal), VMs, servers, test/lab devices, devices never entered in TOPdesk |
| `hostname_uncorroborated` | 500 to 3'000 | every Splashtop record, AD records without push agent/Intune |
| `device_inactive` | 300 to 1'000 | stale AD accounts (typically 10 to 20 % of computer objects), old Intune/Falcon records |
| `topdesk_only` | 100 to 500 | historical TOPdesk assets with wrong status |
| `ghost_device` | 50 to 300 | leftover Splashtop entries, migration side effects |

As daily digests this is several thousand lines, re-sent every 7 days. It will be filtered into a folder within a week and the important `match_conflict` mails will drown with it.

### 7.2 Proposals

1. **Baseline, then deltas.** The first productive run (and every run after enabling a new type) produces a **one-time cleanup report** (CSV/XLSX attachment or one TOPdesk incident per category) and no individual alerts. Afterwards alerts are sent only for **new state transitions**.
2. **Digest format**: grouped by type, "new since last digest" listed (max 25 per type, rest as count plus attachment), "still open" as a count only. No re-listing of old items.
3. **Re-notify**: not per item every 7 days. Replace by a weekly "open items" summary with counts and age buckets. Per-item re-notify only for `match_conflict` (7 days) and `ghost_device` (30 days).
4. **Volume circuit breaker**: if one run produces more new alerts of one type than max(25, 1 % of fleet), send nothing for that type and send one `anomaly` mail to the admins ("Falcon run produced 412 ghost devices, suppressed, check source"). Almost always this is a source or mapping problem, not 412 real ghosts.
5. **Grace periods**:
   - `unknown_device`: record seen for at least 3 days and active within the last 7 days (Autopilot/staging devices often exist for days before the asset is registered).
   - `topdesk_only`: no source for at least 30 days.
   - `ghost_device`: see 6.8.
   - `device_inactive`: per class thresholds from 6.9, TOPdesk status "in use" only.
6. **Out of scope, never alert**: personal devices, non-persistent VDI, hostname-blocklisted records, identity-unstable records (those go to admins once as conflict).
7. **`hostname_uncorroborated` is not a support alert.** It is a data quality item: weekly digest to the asset manager / TopFeed admin, and only for records that are active and could not be weak-linked.
8. **Suppression without an TopFeed UI**: if alerts become TOPdesk incidents, closing an incident with a specific closure code ("known, ignore") sets `suppressed_until = now + 180 days`. For mails, a TOPdesk asset field "TopFeed: suppress alerts until" does the same. Either keeps the zero-UI principle.
9. **Recipients by type**: support queue only for `unknown_device` and `match_conflict`; asset manager for `device_inactive`, `topdesk_only`, `hostname_uncorroborated`, software review; security for `ghost_device`, `agent_gap`, duplicate Falcon AIDs; admins for `sync_failure`, `anomaly`, hygiene report.
10. **Grouping into TOPdesk incidents**: one incident per type per week with the list as attachment for asset-manager types, one incident per item only for `match_conflict` and `unknown_device`.
11. **`sync_failure`**: also trigger on "source returned 0 records" or "more than 5 % fewer records than last run", not only on exceptions.
12. **Success measure**: track per type the share of alerts that led to a change in TOPdesk within 14 days. Types with less than 30 % action rate get reviewed (threshold, recipient or digest).

### 7.3 Proposed defaults

| Type | Mode | Recipient | Grace / threshold | Re-notify |
|---|---|---|---|---|
| `unknown_device` | daily digest, max 25 listed | support | seen ≥ 3 d, active ≤ 7 d, corporate only | none, weekly open count |
| `match_conflict` | immediate | support + admin | none | 7 d |
| `hardware_change` (new) | daily digest | support | none | none |
| `hostname_uncorroborated` | weekly digest | asset manager | active ≤ 14 d, not weak-linkable | none |
| `device_inactive` | weekly digest | asset manager | per class (6.9), TOPdesk status "in use" | 90 d |
| `topdesk_only` | weekly digest | asset manager | ≥ 30 d without source, status "in use" | 90 d |
| `ghost_device` | weekly digest | security | disable ≥ 14 d, activity ≥ 7 d later | 30 d |
| `agent_gap` | weekly digest (after phase 3) | security | > 7 d, class exclusions | 30 d |
| `sync_failure` | immediate | admin | 3 consecutive failures, or 0 / −5 % records | 24 h while open |
| `anomaly` (new) | immediate | admin | circuit breaker (7.2 #4) | per run |
| `manual_change_conflict` | off (weekly report if enabled) | asset manager | | |
| source hygiene report (new) | weekly | admin | | |

---

## 8. Change proposals by priority

**Must have before phase 0 ends**

1. Source capability classes (1.2): AD and Splashtop never create devices; Splashtop attach-only.
2. Cross-source identity anchors reported by the push agent (1.3) as deterministic links in step 0. Confirm with product owner that this does not conflict with the serial > MAC > hostname order.
3. `device_identifiers` table with history, multiple records per source per device, `superseded_by` (5.1 #1, #2, #5).
4. Identity instability detection for cloned agent IDs / duplicate AIDs; agent regenerates its GUID on SMBIOS UUID change (1.1 #3).
5. Hardware change detection on sticky records with serial/MAC change (1.1 #1).
6. Hostname scoring with vetoes, rarity weights, temporal continuity, margin, domain/OU corroborator, hostname blocklist, NetBIOS handling (2.2, 1.1 #12/#13).
7. MAC matchability: only classified adapters, stability learning, no Falcon/Intune unclassified MACs as keys (1.1 #8).
8. Source outage and mass-deletion guards (6.6).
9. Personal devices and non-persistent VDI out of scope by default (1.1 #5/#6).

**Must have before phase 2 (software)**

10. Product-level TOPdesk software assets, release/edition opt-in, builds only in a data grid (4.2).
11. Version mastering per (device, product) instead of union of versions (4.1).
12. Removal hysteresis and per-user scope for installations (4.1).
13. Allow-list by default, `pending_review` for new titles, raw entry table and alias table (4.1, 5.1 #7 to #10).
14. Intune app inventory via export API, not per-device calls.

**Must have before phase 3 (alerts)**

15. Remove Falcon containment as disable signal; hard-disable over freshest record; AD-disabled only when AD join is expected (6.1 to 6.3).
16. TOPdesk status filter and suppression field (6.4, 7.2 #8).
17. Baseline report, delta-only alerts, circuit breaker, defaults table 7.3.

**Should have**

18. Relative staleness fallback and freeze for field mastering; `freshest` mode for volatile fields; split primary vs. last-logged-on user; sentinel values as null; AD timeout ≥ 45 days (3).
19. Split `lifecycle_state`; notification suppression columns; binding history; match evidence (5.1).
20. Weekly source hygiene report (6.11).
