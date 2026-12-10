# TopFeed spec v0.2: Integration and security review

Reviewer role: integration and security engineering
Reviewed: `spec.md` (Draft v0.2, 2026-12-09)
Date: 09.12.2026

## 0. Verdict in short

The matching, mastering and "never guess" principles are solid and better than most inventory projects. The weak spots are elsewhere:

1. **The push agent is the biggest security hole.** It is untrusted input, but the spec lets it match by serial with `confidence = 100`, write security posture fields into TOPdesk, and trigger automatic creation of TOPdesk software assets. With a shared API key on every endpoint, any local admin (or malware) can impersonate any device.
2. **Several API assumptions are wrong or optimistic**: Intune has no `managedDevices` delta, `detectedApps` per device is not viable at 5'000 devices, Splashtop has a usable "Open API" only on some plans and `last_seen` is not confirmed, AD `uSNChanged` delta is per DC, TOPdesk "application password limited to Assets" is not a thing (permissions come from the operator account), and TOPdesk optimistic locking is not something to rely on.
3. **Service security** is described in one bullet (9.2). For a service holding read credentials to the EDR, Intune and AD plus write access to the CMDB, it needs an explicit threat model, credential types (certificates, gMSA), and network separation of ingest vs. admin.

Legend used below:
- **[verified]** checked against vendor docs or reliable sources during this review (links at the end).
- **[believed]** my working knowledge, not re-verified today. Treat as "verify in a PoC".

---

## 1. API-specific realities

### 1.1 TOPdesk Asset Management API

| Topic | Reality | Spec impact |
|---|---|---|
| Endpoints | `/tas/api/assetmgmt/assets` (list with `fields`, `$filter`, paging), `GET /assets/{id}`, create `POST /assets`, **update is `POST /assets/{id}`** (partial update, not PUT/PATCH). Templates via `/assetmgmt/templates`. [verified for path and POST-update via third-party clients; official explorer is a JS SPA and could not be fetched] | Fine, but name the endpoints in the spec so the stub (9.5) matches reality. |
| Templates and fields | Fields are template-specific and referenced by internal field IDs, not display names. Dropdown fields need the option ID, not the text. [believed] | 4.2 "field mapping per template" is correct. Add: mapping stores field **IDs** and dropdown **option IDs**, validated against `/templates/{id}` at startup and on config save. |
| Links vs. capabilities vs. data grids | Three different concepts: **asset links** (asset ↔ asset, parent/child or peer), **capabilities** (a separate object type linked to assets, often used for "software/licence" style entries) and **assignments** (persons, locations, branches). Data-grid style fields exist in templates, but bulk-writing them via API is clumsy and in my experience not well supported. [believed] | 4.3.3 says "asset links (or data grid rows)". Decide in a PoC; I would **not** offer data grids as a configurable alternative. Use asset links (device → software asset), which support reverse lookup. Consider capabilities only if TOPdesk consultants recommend it for your tenant. |
| Volume of links | 5'000 devices × ~100-200 non-excluded titles = 0.5-1M links. Each link is one REST call. Initial load alone is hours to days at a polite request rate. [believed, arithmetic] | Phase 2 must start with an allow-list (the spec already says so, good). Add a hard cap: link only software on an allow-list in TOPdesk; keep the full list in TopFeed. |
| Optimistic locking | I am not aware of ETag / If-Match support on assetmgmt. Assume **no** server-side concurrency control. [believed; could not verify] | 4.5 "compare against the current TOPdesk value" is the right approach. State explicitly that this is a read-compare-write with a race window, and that there is no lock. Use `modificationDate` (if exposed in the asset payload) as a cheap change detector. |
| Paging | Offset paging (`pageStart`/`pageSize`) with a server-side maximum page size. Offset paging over a changing set can skip or duplicate rows. [believed] | The 15-min full read of all assets is the heaviest load you put on TOPdesk. Read only the fields needed (`fields=`), and prefer `$filter` on modification date for the 15-min run, with a nightly full read. |
| Rate limits | No published fixed limit. TOPdesk API terms state a fair-use policy and reserve the right to limit requests without notice. [verified] SaaS tenants do return 429 under load in practice. [believed] | Spec says "respect 429 / Retry-After" (good). Add a **client-side** token bucket (e.g. 5-10 req/s, configurable) and a concurrency limit of 2-4. Do not rely on server 429 alone. |
| Application passwords | Basic auth with operator login name + application password. An application password **inherits the full permissions of the operator** it belongs to; it cannot itself be "limited to Assets". Default expiry is one year; needs "REST API" read and "Use application passwords" permissions. Recommended: one dedicated operator per integration. [verified] | Rewrite 9.2: "dedicated API operator account whose permission groups allow only Asset Management read/write (and incident create if 6.1 option is used)". Add expiry monitoring (alert 30 days before) and a rotation runbook. Also: TOPdesk operator filters can silently reduce what the API returns [verified]: the API operator must not have category/branch filters, otherwise Case A of 4.4.2 produces false "only in TOPdesk" results or misses assets. |
| Ignore flag | Open question 11.1. | It must be a field on **every** hardware template in scope, with the same semantic. If it is missing on a template, treat as "not ignored" only after an explicit config decision; default should be fail-safe (do not write). |
| Archived assets | Archived assets are excluded from default list queries. [believed] | Matching in 4.1 step 4 must also search archived assets, otherwise a reactivated device creates an "unknown device" alert instead of a "device in archive" alert. |

### 1.2 Microsoft Graph / Intune

| Topic | Reality | Spec impact |
|---|---|---|
| Delta | `managedDevice` in v1.0 has **no delta function** (methods: list, get, create, update, delete and actions). [verified] | Section 8 "delta query where available": remove for Intune. Use full list with `$select` every 60 min (5'000 devices = ~5 pages at 1'000, cheap). Optionally `$filter=lastSyncDateTime gt …` for an incremental pass. |
| Non-default properties | `ethernetMacAddress`, `physicalMemoryInBytes`, `notes`, `udid`, `iccid` are **null/0 in list calls** and require a per-device GET with `$select`. [verified] | The spec lists "Wi-Fi/Ethernet MAC" from Intune. Wi-Fi MAC comes in the list; Ethernet MAC needs 5'000 extra calls. Fetch Ethernet MAC only for devices without a valid serial, or drop it. |
| detectedApps | In v1.0 `detectedApps` is **not** a relationship on `managedDevice` (only under `/deviceManagement/detectedApps/{id}/managedDevices`); per-device detected apps is a beta path. [verified for v1.0 relationship list] Per-device iteration = 5'000+ calls per run, plus paging per app. | Use the Intune **reports export API** (`/deviceManagement/reports/exportJobs`, async job, poll, download ZIP/CSV), report `AppInvRawData` (discovered apps raw data). [verified that the API and report exist] Run daily, not hourly. Note: discovered apps on Windows only covers Win32/MSI apps from the Intune Management Extension and Store apps; it is refreshed roughly every 24h, so hourly polling is pointless. [believed] |
| Throttling | Intune-specific limits documented around 2'000 requests / 20 s per app per tenant and higher per tenant; global Graph limits apply on top; honour `Retry-After`. [verified via MS Q&A referencing docs; numbers may change] | No issue at this scale if you avoid per-device calls. |
| Permissions | `DeviceManagementManagedDevices.Read.All` (application) covers managedDevices. Report export needs `DeviceManagementConfiguration.Read.All` and/or `DeviceManagementApps.Read.All` depending on the report. [believed] | Add the second permission to 9.2. Use a **certificate credential**, not a client secret, for the app registration. |
| Entra ID ↔ AD | For hybrid-joined Windows devices the Entra `deviceId` equals the on-prem computer `objectGUID`. [believed, widely documented] | 4.1 step 3 corroboration via `azureADDeviceId` = `objectGUID` is valid for hybrid join only. Entra-joined devices have no AD object. |
| Useful extras | `deviceHealthAttestationState` (bitLockerStatus, secureBoot, tpmVersion) and `isEncrypted` exist on `managedDevice`. [verified property exists] DHA content is often empty on modern devices since DHA is being replaced by MAA. [believed] | Use Intune `isEncrypted` as an independent corroboration of the push agent's BitLocker claim (see 2.5). |

### 1.3 CrowdStrike Falcon

| Topic | Reality | Spec impact |
|---|---|---|
| Auth | OAuth2 client credentials (`POST /oauth2/token`), token valid ~30 min; cache and refresh. [believed] | Fine. |
| Regions | Separate base URLs per cloud: US-1 `api.crowdstrike.com`, US-2 `api.us-2.crowdstrike.com`, EU-1 `api.eu-1.crowdstrike.com`, US-GOV-1 `api.laggar.gcw.crowdstrike.com`. Token endpoint returns `X-Cs-Region` on the wrong cloud. [believed] | Make the region a config value; egress firewall must allow only that host. |
| Hosts | `GET /devices/queries/devices/v1` (offset+limit capped at 10'000) or `/devices/queries/devices-scroll/v1` (string offset cursor, expires after ~2 min), then `POST /devices/entities/devices/v2` with up to 5'000 IDs. [verified: 10'000 cap and scroll cursor] Hidden hosts do **not** appear in normal queries; there is a separate hidden-devices query. [verified endpoint exists] | Use the scroll endpoint. To detect "hidden" (4.4.1), you must call the hidden-devices query explicitly; otherwise hidden hosts just look "deleted". |
| "Containment-only" | Network containment is an incident-response state, not a decommission signal. A contained host is very much alive and probably compromised. | **Remove "containment-only" as a hard-disable signal** in 4.4.1. If anything, containment should raise a security notification, never "check for retirement". |
| Fields | `serial_number`, `mac_address` (primary only), `local_ip`, `external_ip`, `last_seen`, `first_seen`, `hostname`, `system_manufacturer`, `system_product_name`, `chassis_type`, `product_type_desc`. [believed] | Only one MAC per host; adjust expectations for MAC matching. `last_seen` is a good heartbeat. Note: Falcon can have **multiple AIDs per physical device** after reinstall/reimage; old AIDs linger until cleanup. Sticky binding per AID is fine, but expect several AIDs per serial (do not treat as serial conflict if one AID is stale). |
| Applications | Falcon Discover: `/discover/queries/applications/v1`, `/discover/entities/applications/v1`, `/discover/combined/applications/v1` (FQL filter, `after` cursor). Requires Discover / Exposure Management licence. Scope is named differently across sources ("Assets: Read" vs. "discover:read"). [verified endpoint; scope name ambiguous] | Open question 11.3 stays. Volume: one row per (host, app), easily 500k+ rows; use the combined endpoint with cursor and filter on `last_updated_timestamp` for incremental pulls. |
| Rate limits | Per-CID rate limit (headers `X-RateLimit-Limit` / `-Remaining`), roughly thousands per minute. [believed] | Not a constraint at hourly polling if you use the bulk endpoints. |
| Least privilege | API client must have **only** `Hosts: Read` and `Assets/Discover: Read`. No `Hosts: Write` (containment), no `Real Time Response`. | State this explicitly; a leaked Falcon key with RTR is a remote-code-execution primitive on every endpoint. |

### 1.4 Splashtop

| Topic | Reality | Spec impact |
|---|---|---|
| API existence | Splashtop offers an "Open API" (`https://webapi.splashtop.com/api/open/v1/...`, team-scoped, e.g. `/teams/{team_id}/computers`) with a bearer token created under team settings "Integration & API", including read-only tokens. On-prem (Splashtop On-Prem) has a separate `/api/open/v1/computers` endpoint returning hostname, MAC, private IP, UUID. [verified via Splashtop support article titles/snippets; full docs returned 403] | The spec says "Splashtop API" without detail. Check **which Splashtop product and plan** you run (Business Access vs. Enterprise vs. Remote Support); availability of the Open API differs by plan. [believed] |
| `last_seen` | Splashtop marketing mentions cleanup based on "last online" time, but I could **not confirm a `last_seen`/`last_online` field** in the computer list response. [not verified] | Mark as open question. If not available, Splashtop can only give "present / not present" and online status at poll time. Then Splashtop is useless for timeouts and only usable for Case B ("still has a Splashtop streamer installed"). |
| Identifiers | Streamer has its own UUID; hostname and possibly MAC. No serial. [believed] | Splashtop records will almost always go through hostname matching, i.e. `hostname_uncorroborated` digests. Plan for a dedicated rule: Splashtop is **never** used to create matches, only to attach to an already matched device by hostname + MAC. Otherwise the digest will be dominated by Splashtop noise. |
| Fallback | If no usable API: CSV export from the Splashtop console, dropped on a share and ingested. | Add as fallback in the spec. |

### 1.5 Active Directory (LDAPS)

| Topic | Reality | Spec impact |
|---|---|---|
| `lastLogonTimestamp` | Replicated, but only updated when older than `msDS-LogonTimeSyncInterval` minus a random 0-5 days (default 14 → effectively 9-14 days lag). [believed, well known] | The AD `timeout_days = 14` default is too tight: an active device can look 14 days stale. Set AD timeout ≥ 21 days and inactivity ≥ 30. Never use `lastLogon` (not replicated). |
| `uSNChanged` delta | USNs are **per DC**. A delta needs: fixed DC, stored `highestCommittedUSN` **plus** the DC's `invocationId`; if the DC changes or is restored, do a full sync. Deleted objects are not returned unless you query with the Show Deleted control (and have rights to the Deleted Objects container). [believed, well known] | Spec 8 "uSNChanged-based delta" needs these rules. Honest opinion: at 5'000 computer objects a full LDAP read with paged results takes seconds. **Drop the delta, do a full read every 4 h.** Deletions are then detected by absence. Much less code, no DC affinity issues. |
| Data quality | AD has no serial, no MAC. Matching relies on hostname + `objectGUID` corroboration (via push agent `ad_object_guid` or Intune hybrid `azureADDeviceId`). | Fine if push agent or Intune covers the device. Otherwise AD records end up in `hostname_uncorroborated`. Consider treating AD as **attribute-only** source (disabled flag, OS) attached via GUID, never matched by hostname alone. |
| Disabled flag | `userAccountControl & 0x2` correct. Also consider objects moved to a "disabled computers" OU (common practice) as a config option. | Minor. |
| LDAPS | Validate the DC certificate chain (no "trust all"); use Kerberos/gMSA bind on Windows hosting or a service account with a long random password otherwise. Channel binding / LDAP signing requirements on DCs must be supported by the .NET LDAP client on Linux (`System.DirectoryServices.Protocols` on Linux uses OpenLDAP; test SASL/GSSAPI or simple bind over LDAPS). [believed] | Mention the Linux container + LDAPS + Kerberos complexity under open question 11.7. |
| Read rights | Authenticated users can read computer objects by default, but the service account must **not** be able to read `ms-Mcs-AdmPwd` / `msLAPS-Password` or BitLocker recovery objects. Request only the needed attributes. | Add to least privilege. |

### 1.6 Other spec statements that are wrong or unrealistic

- **5.1 "Rate limit per key (default 60 requests/min)"** combined with a shared ingest key: 5'000 devices booting at 08.00 with 0-30 min jitter = ~170 req/min on one key → mass 429. Rate limits only make sense per device credential. With per-device credentials, 60/min is far too high (1-2 per hour is normal).
- **5.2 idempotency by `collected_at`**: `collected_at` is client-controlled. A payload with `collected_at = 2099-01-01` makes every later genuine payload for that `agent_id` "older than the last processed" → never merged. Use server `received_at` for ordering; reject `collected_at` more than a few minutes in the future or older than N days.
- **4.4.1 "CrowdStrike host hidden or containment-only"**: see 1.3, containment is not a disable signal.
- **8 "Intune 60 min (delta query where available)"**: no delta (1.2).
- **9.2 "TOPdesk: application password limited to Assets"**: not possible as stated (1.1).
- **9.2 Falcon "read-only Hosts + Discover scopes"**: correct intent, name the scopes exactly.
- **9.1 "Full merge in < 15 min"** is realistic for the merge. It is **not** realistic for the TOPdesk write-back of software links on first run; add a separate target for outbox throughput.
- **4.1 step 1 "values that appear on more than N (default 3) distinct devices"**: combined with untrusted push input this is a DoS lever (see 2.6).

---

## 2. Push agent design

### 2.1 PowerShell vs. compiled agent

| | PowerShell (Win) + Bash (Linux) | Compiled .NET agent (single-file, self-contained) |
|---|---|---|
| Effort | Low, fast MVP | Medium |
| Code integrity | Must be signed; breaks under WDAC/AppLocker if not; Constrained Language Mode on locked-down clients | One signed binary, WDAC-friendly via publisher rule |
| EDR noise | WMI/registry enumeration from PowerShell as SYSTEM often triggers EDR heuristics | Less noisy, still needs a Falcon exclusion review |
| Secret handling | Key in a file or script, readable by any admin | Same problem, but can use machine cert store / TPM-backed key cleanly |
| Cross-platform | Two code bases with different bugs | One code base, one payload schema implementation |
| Deployment | Intune script / GPO scheduled task | MSI/Win32 app via Intune, deb/rpm on Linux |

Recommendation: **compiled .NET agent** (same language as the service, share the payload DTOs and JSON schema), signed, deployed as Win32 app via Intune and deb/rpm on Linux, running as SYSTEM / root via scheduled task / systemd timer. PowerShell is acceptable for a Phase 0 pilot only.

Also reconsider whether a custom agent is needed for everything: Intune already gives serial, model, encryption flag, and (via device inventory / properties catalog) increasingly hardware details; Falcon gives serial, model, apps. The agent's unique value is **BIOS password state, detailed BitLocker/LUKS/TPM/Secure Boot, Linux devices not in Intune, and non-Intune Windows servers**. Keeping the agent narrow reduces attack surface and maintenance.

### 2.2 Collection on Windows (runs as SYSTEM)

- **Serial / model / chassis**: `Win32_BIOS.SerialNumber`, `Win32_ComputerSystem` (Manufacturer, Model), `Win32_SystemEnclosure.ChassisTypes`. VMs: detect via `Win32_ComputerSystem.Model` / hypervisor flag, set `is_virtual`.
- **BitLocker**: `root\cimv2\Security\MicrosoftVolumeEncryption`, class `Win32_EncryptableVolume` (admin required): `ProtectionStatus`, `ConversionStatus`, `EncryptionMethod`, `GetKeyProtectors` (TPM, TPM+PIN, recovery password). Report **per volume** and derive OS-volume state. "on" is not enough: "encrypted but protection suspended" is a real and security-relevant state (after BIOS updates). Never send recovery keys.
- **Secure Boot**: `Confirm-SecureBootUEFI` throws on legacy BIOS; more robust: registry `HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State\UEFISecureBootEnabled` plus firmware type (`GetFirmwareType` / `$env:firmware_type`). Report tri-state: `enabled`, `disabled`, `unsupported_legacy_bios`.
- **TPM**: `root\cimv2\Security\MicrosoftTpm` class `Win32_Tpm`: `SpecVersion`, `IsEnabled_InitialValue`, `IsActivated_InitialValue`, `IsOwned_InitialValue`, `ManufacturerIdTxt`, firmware version (relevant for known TPM vulnerabilities, e.g. ROCA on old Infineon firmware).
- **BIOS password state**: no generic Windows API. Vendor-specific WMI:
  - HP: `root\HP\InstrumentedBIOS`, class `HP_BIOSSetting` / `HP_BIOSPassword`, setting "Setup Password", property `IsSet`. Requires HP BIOS WMI (present on business models).
  - Dell: newer models (approx. 2018+) expose `root\dcim\sysman\wmisecurity`, class `PasswordObject`, property `IsPasswordSet` for `Admin`/`System`; older models need Dell Command | Monitor (`root\dcim\sysman`, `DCIM_BIOSPassword`).
  - Lenovo: `root\WMI`, class `Lenovo_BiosPasswordSettings`, property `PasswordState` (bitmask: supervisor, power-on, HDD, system management).
  - Others / VMs: `unknown`.
  These class names are from my knowledge **[believed]**; verify per model generation in a PoC. Answer to open question 11.6: **no, not uniformly**. Model it as `bios_password: { admin: set|not_set|unknown, poweron: …, method: "hp_wmi"|"dell_wmi"|"lenovo_wmi"|"none" }`, never as a plain boolean, because `false` and "cannot determine" must not look the same in TOPdesk.
- **Software**: registry `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`, the `WOW6432Node` equivalent, and per-user hives (`HKU\<SID>\...\Uninstall`) for user-installed apps (Teams classic, Zoom etc.). Filter `SystemComponent=1` and entries with `ParentKeyName` (patches). **Never use `Win32_Product`** (triggers MSI consistency checks/repairs). Optionally Appx packages (`Get-AppxPackage -AllUsers`).
- **Network**: `Get-NetAdapter` with `PhysicalMediaType`, `InterfaceDescription`, `Virtual`, `HardwareInterface` flags to classify adapter type; this is what makes the `is_matchable` logic in 4.1 step 2 work.

### 2.3 Collection on Linux (runs as root)

- **Serial / model / chassis**: `/sys/class/dmi/id/product_serial` (root only), `sys_vendor`, `product_name`, `chassis_type` (SMBIOS numeric).
- **LUKS**: `lsblk -J -o NAME,TYPE,FSTYPE,MOUNTPOINTS` and check that `/` (and swap) sit on a `crypt` device whose parent has `FSTYPE=crypto_LUKS`; `cryptsetup luksDump` for LUKS1/2 and whether a TPM2 token (systemd-cryptenroll) is enrolled. Report "root encrypted", not "some LUKS volume exists".
- **Secure Boot**: `mokutil --sb-state`, or read EFI variable `SecureBoot-8be4df61-93ca-11d2-aa0d-00e098032b8c` under `/sys/firmware/efi/efivars` (last byte 1 = enabled). No `/sys/firmware/efi` → legacy BIOS.
- **TPM**: `/sys/class/tpm/tpm0/` exists; `tpm_version_major` (kernel ≥ 5.x) gives 1 or 2.
- **BIOS password**: the kernel **firmware-attributes** class: `/sys/class/firmware-attributes/<driver>/authentication/Admin/is_enabled` (and `System`/`Power-on`). Drivers: `dell-wmi-sysman` (Dell), `think-lmi` (Lenovo), `hp-bioscfg` (HP, kernel ≥ 6.6). [believed] Older kernels: `unknown`.
- **Software**: `dpkg-query -W` / `rpm -qa --queryformat`, plus snap and flatpak lists. Expect huge lists (2'000+ packages on a desktop); apply exclusion on the server, but consider sending only "top-level" packages (apt-mark showmanual) to reduce noise.

### 2.4 Authentication: API key vs. mTLS

A single shared `X-API-Key` baked into the agent package means: the secret is on 5'000 machines, any local admin or malware running as admin can read it, it cannot be revoked without redeploying everywhere, and the server cannot tell which device sent a payload. Subnet scoping does not help for roaming notebooks behind VPN/NAT.

Recommendation (in order of preference):

1. **mTLS with machine certificates you already have.**
   - Domain / hybrid-joined Windows: AD CS computer certificate via autoenrollment, private key non-exportable, ideally in the TPM (Microsoft Platform Crypto Provider). The certificate's subject/SAN carries the DNS name and can be mapped to the AD `objectGUID`.
   - Entra-joined Windows: Intune SCEP/PKCS certificate profile to the device store.
   - Linux: certmonger/SCEP or a short-lived cert from an internal ACME CA, key in a root-only file or TPM2 (tpm2-pkcs11).
   - Server side: terminate mTLS at the reverse proxy or Kestrel, validate the chain against the internal CA, check revocation (CRL/OCSP), and **bind the certificate identity to the device**: on first contact store (cert thumbprint/subject ↔ agent_id ↔ AD GUID/hostname). Payloads whose `identity.ad_object_guid` / hostname does not match the certificate are rejected or quarantined.
2. **Per-device enrolment token** (if PKI is not available for all devices): a bootstrap secret (short-lived, per deployment wave) is exchanged once for a per-device credential (random key, stored DPAPI machine-scope / root-only file, hashed server-side, bound to `agent_id`). Per-device revocation and per-device rate limit become possible. Still extractable by local admin, but blast radius is one device.
3. Shared API key: acceptable **only** in Phase 0 with dry-run, and the spec should say so.

Also define how roaming devices reach the ingest endpoint (VPN only, Always On VPN, or published via a reverse proxy / WAF with mTLS). The spec is silent; this decides whether the ingest endpoint is internet-facing.

### 2.5 Spoofing: impact

Assume an attacker with admin rights on one client (or the shared key). Today's spec allows:

| Attack | Effect |
|---|---|
| Send payload with victim's serial | Step 1 matches the victim device with confidence 100 and creates a **sticky binding** from attacker's `agent_id` to the victim. Attacker now controls push-sourced fields of the victim in TOPdesk (primary user, model, security posture). |
| Report `bitlocker: on`, `secure_boot: true`, `bios_password_set: true` for a non-compliant device | Compliance evidence in TOPdesk is falsified. Auditors and security team trust TOPdesk. Especially dangerous if push agent has high priority for security fields. |
| Report victim's serial from many fake `agent_id`s | Serial appears on > N devices → serial lands on the "dummy" auto-blocklist → **victim can no longer be matched by serial** (matching DoS), falls back to MAC/hostname. |
| Report random serials and hostnames at scale | Flood of `unknown_device` / `hostname_uncorroborated` alerts, digest becomes useless. With per-key rate limit 60/min that is 86'400 fake devices per day. |
| Send arbitrary software names | TopFeed **auto-creates TOPdesk software assets** (4.3.3) with attacker-controlled names: CMDB pollution, possible stored XSS/HTML injection in TOPdesk or in e-mails, unbounded growth. |
| `collected_at` in the future | Blocks all future genuine payloads for that `agent_id` (1.6). |
| Large or deeply nested JSON, gzip bomb | 2 MB compressed can be > 1 GB decompressed; memory exhaustion. |

### 2.6 Spoofing: mitigation

1. **Authenticate devices individually** (2.4) and bind certificate identity to device identity.
2. **Push agent cannot establish a match alone.** A new push `agent_id` may bind to an existing device only if the serial is corroborated by at least one independent pull source (Intune, Falcon) for the same device, or the cert identity matches the AD/Entra object of that device. Otherwise: `match_candidates`.
3. **Re-binding alert**: if a second active `agent_id` binds to a device that already has a live one, raise `match_conflict` instead of silently linking.
4. **Mark security posture fields as self-reported** and corroborate where possible: BitLocker vs. Intune `isEncrypted`; Secure Boot/TPM vs. Intune hardware info or Falcon Zero Trust Assessment. Disagreement → alert, not silent winner.
5. **Do not let push data create TOPdesk software assets.** Create software assets only for titles on an allow-list, or seen on ≥ N devices from ≥ 1 pull source. Strict length and charset limits on name/version/publisher; HTML-encode everywhere (e-mail, TOPdesk).
6. Auto-blocklisting of serials (> N devices) should count only devices backed by pull sources, and should raise an alert rather than silently blocklisting.
7. Server-side ordering by `received_at`; clamp `collected_at`.
8. Limits: decompressed body size (e.g. 10 MB), max array lengths (adapters ≤ 32, software ≤ 5'000), max string lengths, JSON depth. Validate with the published JSON schema before deserialising into domain objects.
9. Per-device rate limit (e.g. 10 payloads/hour), plus a global ingest circuit breaker for unknown-device creation (e.g. > 50 new unknown devices per hour → stop creating, alert).

---

## 3. Security of the service itself

### 3.1 Threat model highlights

Assets worth protecting, by impact:

1. **Source credentials.** Falcon API client (if mis-scoped: containment / RTR = code execution on all endpoints), Graph app (if mis-scoped: Intune wipe/retire = mass device destruction), AD account, TOPdesk operator (CMDB write, possibly persons/incidents), SMTP. TopFeed concentrates these in one place, making it a high-value target.
2. **Inventory data.** Complete map of devices, IPs, OS versions, missing security controls (which devices have no BitLocker, no EDR): ideal reconnaissance for an attacker. Plus personal data (`last_user_upn`, primary user, IPs) under the Swiss DSG (revDSG): needs a processing record, purpose limitation and the stated retention.
3. **TOPdesk integrity.** TopFeed writes to the system humans trust.

Main threat actors and paths:

- Compromised client / insider with local admin → spoofed ingest (section 2.5).
- Network attacker → ingest endpoint (unauthenticated parsing surface, DoS).
- Compromised admin account → Admin UI changes priorities, mappings, recipients (redirect security alerts), API keys.
- Compromise of the host/container → all secrets (Data Protection keys on the same host decrypt everything).
- Supply chain → agent binary update channel (signed packages only, no self-update from the service).
- E-mail as exfiltration channel: alerts contain inventory details; recipients are configurable by any admin.

### 3.2 Secret storage

- "ASP.NET Data Protection, key in Key Vault or file system with restricted ACL": file system key on the same VM as the DB means encryption at rest protects only against a DB-dump-only attacker. Acceptable, but say so.
- Prefer, in order:
  - **No secret at all**: gMSA (Windows hosting) for AD; **managed identity / workload identity federation** for Graph if hosted in Azure; otherwise **certificate credential** for the Entra app (private key non-exportable in the Windows cert store or Key Vault), never a client secret.
  - Key Vault (or HashiCorp Vault, or Windows DPAPI-NG / Credential Manager) for Falcon client secret, TOPdesk application password, SMTP password; TopFeed reads them at runtime, the Admin UI only writes them.
- Data Protection key ring itself protected with a certificate or Key Vault key (`ProtectKeysWithAzureKeyVault` / `ProtectKeysWithCertificate`), not plain files.
- Rotation and expiry: TOPdesk app password expires after 1 year by default [verified], Entra certificates expire, Falcon secrets should be rotated. The health endpoint should expose "credential expires in N days" and `sync_failure` should fire early.
- No secrets in `raw_payload`, logs, traces or exceptions (Serilog destructuring policies, redact `Authorization` headers in HTTP client logging, OpenTelemetry must not record request headers).

### 3.3 Least privilege per integration (proposed text for 9.2)

| Integration | Credential | Permissions |
|---|---|---|
| Graph | App registration, certificate credential | Application: `DeviceManagementManagedDevices.Read.All`; plus the minimum needed for the reports export (likely `DeviceManagementApps.Read.All` or `DeviceManagementConfiguration.Read.All`, verify). **No** `PrivilegedOperations`, no `ReadWrite`. |
| Falcon | API client | `Hosts: Read`, Discover/`Assets: Read`. **No** `Hosts: Write`, no RTR, no Prevention/Response policies. |
| AD | gMSA or dedicated account, LDAPS | Default read on computer objects; explicitly denied read on LAPS and BitLocker recovery attributes; not member of any privileged group; "deny interactive logon". |
| Splashtop | Read-only API token | Only if the plan supports read-only tokens [verified that read-only tokens exist]. |
| TOPdesk | Dedicated operator + application password | Asset management read/write only on hardware/software templates in scope; incident create only if 6.1 option enabled; no operator/person management; no operator filters. |
| SMTP | Dedicated relay account or IP-restricted relay | Fixed sender address; no arbitrary From. |
| PostgreSQL | Two roles | `topfeed_app` (DML only), `topfeed_migrate` (DDL, used only during deployment). |

### 3.4 Network and hosting

- **Separate the ingest endpoint from the Admin UI and admin API**: different listeners/hostnames, ideally different processes (the `Api` vs. `Admin` projects already suggest this). Ingest may need to be reachable by roaming clients; Admin UI must be internal only and behind Conditional Access (MFA, compliant device).
- Egress allow-list: only TOPdesk, Graph/login.microsoftonline.com, Falcon region host, Splashtop API host, DCs (636), SMTP relay.
- Run as non-root container / non-admin Windows service account.
- Admin UI: Blazor Server is fine; enforce group membership server-side on every admin endpoint (not only UI hiding), anti-forgery on state-changing calls, audit log immutable (append-only table, not editable via Admin UI), and consider four-eyes or at least notification on changes to notification recipients, priorities and API keys.

### 3.5 Other points

- **E-mail content**: hostnames, software names and model strings from push agents go into e-mail subjects/bodies. Use a proper mail library (MailKit) to prevent header injection, HTML-encode all values, no clickable links built from untrusted data.
- **TOPdesk incident creation (6.1)**: same encoding concern; incidents are visible to more people.
- **raw_payload retention 180 days** includes UPNs and IPs: justify or shorten (30 days is usually enough for debugging), and restrict DB access.
- **Health endpoint**: `monitoring` scope API key must be separate from ingest keys; anonymous `status` only (as specified, good).
- **Dependency hygiene**: pin and scan NuGet packages (MudBlazor, Polly, Npgsql), sign the agent, SBOM for both.

---

## 4. Concrete change proposals for the spec

Priority A (must change before implementation):

1. **5.1 / 5.2**: Replace "API key or mTLS" with "mTLS with device certificates (AD CS autoenrolment / Intune SCEP/PKCS / Linux SCEP or ACME); shared API key only for Phase 0 dry-run". Bind cert identity to `agent_id` and AD/Entra ID. Rate limit per device, not per key.
2. **4.1**: New rule "push agent records can bind to an existing device only when corroborated by a pull source or by certificate identity". Re-binding of a device to a second live `agent_id` → `match_conflict`.
3. **4.3.3**: Software assets in TOPdesk only for allow-listed titles (or titles corroborated by ≥ 1 pull source and ≥ N devices). Push-only titles never create TOPdesk objects.
4. **5.2**: Order payloads by server `received_at`; reject `collected_at` in the future (> 5 min skew) or older than 30 days. Add decompressed size, array and string length limits.
5. **4.4.1**: Remove "containment-only" as a hard-disable signal. Use the hidden-hosts query explicitly for "hidden".
6. **9.2**: Rewrite least privilege as in 3.3 (TOPdesk operator permissions instead of "application password limited to Assets"; exact Falcon scopes; Graph certificate credential; no LAPS/BitLocker read in AD).
7. **3.4 / field model**: Security fields as structured, tri-state values with `method`/`source`: `bitlocker: {os_volume: on|off|suspended|unknown, method}`, `secure_boot: enabled|disabled|unsupported|unknown`, `tpm: {present, version, enabled, activated}`, `bios_password: {admin, poweron, method}`. `unknown` must never overwrite a known value and must never be shown as `false`.

Priority B (correct API assumptions):

8. **8 / 2**: Intune: no delta, full list with `$select` hourly; Ethernet MAC and RAM need per-device GET (only fetch where needed). Software via reports export API (`AppInvRawData`), daily.
9. **8**: AD: replace `uSNChanged` delta with a full paged read every 4 h (simpler, no DC affinity). If delta is kept, document DC pinning, `invocationId` tracking and deletion detection.
10. **3.1**: AD `timeout_days` ≥ 21 (lastLogonTimestamp lag up to 14 days).
11. **2 / 11**: Splashtop: name the product and plan; verify Open API access and whether a last-online field exists; CSV fallback; Splashtop never establishes matches on its own.
12. **4.3.3 / 11.2**: Decide on asset links (not data grids) after a TOPdesk PoC; remove the "configurable" alternative. Estimate link volume and add an outbox throughput target.
13. **4.5**: State explicitly that TOPdesk has no optimistic locking (unless the PoC proves otherwise); add client-side rate limiting (token bucket, concurrency ≤ 4) in addition to 429 handling.
14. **4.1 step 4**: Also search archived TOPdesk assets.
15. **1.1**: TOPdesk API operator must have no operator filters, otherwise reverse checks give false results.

Priority C (hardening and operations):

16. New section "Threat model" with the content of 3.1.
17. Secrets: certificate credentials / gMSA / managed identity first, Key Vault for the rest, Data Protection keys protected by certificate; credential expiry in health and alerts.
18. Separate ingest and admin listeners; egress allow-list; two DB roles.
19. Agent: compiled, signed .NET agent (PowerShell only for pilot); document collection methods per OS as in 2.2/2.3; never `Win32_Product`.
20. Data protection (revDSG): processing record, retention of `raw_payload` reduced to 30 days, access restriction to inventory data.
21. Notification safety: MailKit, HTML encoding, changes to recipients audited and notified.
22. Ingest circuit breaker for unknown-device creation and alert flooding.

---

## 5. Open questions to add

- Which Splashtop product and plan, and does its API return a last-online timestamp?
- Is a PKI (AD CS / Intune SCEP) available for all device classes including Linux?
- How do roaming clients reach the ingest endpoint (VPN, internet-facing reverse proxy)?
- Does the TOPdesk tenant (SaaS or on-prem, version) support writing asset links at the needed volume? PoC with 10'000 links, measure throughput.
- Is TOPdesk on-prem? Then rate limits and TLS certificates are your own problem; if SaaS, agree on expected request volume with TOPdesk.

---

## Sources consulted during this review

- Microsoft Learn, managedDevice resource type (v1.0): methods, relationships, non-default properties: https://learn.microsoft.com/en-us/graph/api/resources/intune-devices-manageddevice?view=graph-rest-1.0
- Microsoft Learn, Intune reports export via Graph: https://learn.microsoft.com/en-us/intune/device-management/reports/export-graph-apis and available reports: https://learn.microsoft.com/en-us/intune/device-management/reports/ref-graph-available-reports
- Microsoft Q&A on Intune throttling limits: https://learn.microsoft.com/en-us/answers/questions/5784629/throttling-limits-for-graph-api-(beta)-manageddevi and https://learn.microsoft.com/en-us/graph/throttling-limits
- TOPdesk API terms (fair use, right to limit requests): https://developers.topdesk.com/legal.html
- TOPdesk blog on application passwords: https://www.topdesk.com/en/blog/protect-data-with-application-passwords and tutorial https://developers.topdesk.com/tutorial.html
- TOPdesk assetmgmt usage in third-party clients: https://libraries.io/packagist/qurplus%2Ftopdesk-asset-management-php-client, https://www.powershellgallery.com/packages/PSTopdeskFunctions/1.3.5/Content/PSTopdeskFunctions.psm1
- CrowdStrike Discover API collection: https://developer.crowdstrike.com/api-reference/collections/discover/ ; Hosts: https://developer.crowdstrike.com/api-reference/collections/hosts/ ; FalconPy discussion on 10'000 offset cap: https://www.github.com/CrowdStrike/falconpy/discussions/1146
- Splashtop Open API support articles (titles/snippets only, full pages returned 403): https://support-splashtopbusiness.splashtop.com/hc/en-us/articles/52521431405467-Read-only-APIs , https://support-splashtopbusiness.splashtop.com/hc/en-us/articles/19330164174107 , https://www.splashtop.com/blog/simplify-remote-management-rest-apis

Not verifiable today (official TOPdesk explorer is a JS app, Splashtop docs blocked): TOPdesk ETag/If-Match, max page size, capabilities semantics; Splashtop response fields. These are flagged [believed] or [not verified] above.
