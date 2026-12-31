# API reference

TopFeed has a small HTTP API. Most of it exists for the push agent and for monitoring. All configuration is done in the admin UI.

Base URL in the examples: `https://topfeed.example.com`.

| Endpoint | Purpose | Authentication |
| --- | --- | --- |
| `POST /api/v1/agent/enroll` | Register a push agent | None, or an enrollment key |
| `POST /api/v1/agent/checkin` | Ask whether a report or an update is due (agent 1.3 and later) | Agent ID and secret |
| `GET /api/v1/agent/extensions/{name}` | Script of an extension (agent 1.5 and later) | Agent ID and secret |
| `POST /api/v1/ingest/device` | Deliver an inventory | Agent ID and secret |
| `GET /agent/windows`, `GET /agent/topfeed-agent.ps1` | Download the Windows agent script | None |
| `GET /agent/unix`, `GET /agent/topfeed-agent.sh` | Download the Linux and macOS agent script | None |
| `GET /health/live` | Liveness | None |
| `GET /health/ready` | Readiness | None |
| `GET /api/v1/health` | Health summary, details with a monitoring key | None, or a monitoring key |
| `GET /odata/v1/` | Tables for Excel and Power BI (OData v4, read-only) | A key for Excel and Power BI |
| `POST /mcp` | Tools for AI assistants (MCP, read-only, off by default) | A key for AI assistants |
| `POST /api/v1/admin/run` | Start a sync run | Signed-in admin |

General rules:

- JSON field names are in `snake_case` for the agent endpoints.
- Request bodies may be compressed (`Content-Encoding: gzip`).
- The maximum body size is 10 MB. The maximum JSON depth for an inventory is 16.
- API keys have the form `tf_<prefix>_<secret>`. There are four purposes: `ingest` (enrollment key), `monitoring`, `reporting` (Excel and Power BI) and `assistant` (AI assistants).

## POST /api/v1/agent/enroll

Registers an agent ID with a secret. Called by the agent on its first run.

**Headers**

| Header | Required | Meaning |
| --- | --- | --- |
| `Content-Type: application/json` | Yes | |
| `X-Enrollment-Key` | No | An API key with purpose `ingest`. With a valid key the agent is approved at once. `X-API-Key` is accepted as an alias. |

**Body**

```json
{
  "agent_id": "3f0c6a1e-5b7d-4c7e-9a44-0d5e6f1b2a90",
  "secret": "a-random-value-of-32-to-200-characters-created-by-the-agent",
  "hostname": "NB-1013",
  "serial_number": "PF3ABC12",
  "smbios_uuid": "4c4c4544-0042-3510-8054-b7c04f563533",
  "manufacturer": "LENOVO",
  "model": "ThinkPad T14 Gen 4",
  "os_name": "Windows 11 Pro",
  "agent_version": "1.7.0",
  "reason": "no saved credential in C:\\ProgramData\\TopFeed\\agent-secret. Running as NT AUTHORITY\\SYSTEM, agent 1.7.0."
}
```

`agent_id` (a UUID) and `secret` (32 to 200 characters) are required. `reason` (optional, up to 1'000 characters, agent 1.6.1 and later) says why the agent registers: no saved credential, one it cannot read, or one TopFeed did not accept. The Agent approvals page shows it as "Why the agent registered"; it is only the agent's claim.

**Responses**

| Code | `status` | Meaning |
| --- | --- | --- |
| 200 | `approved` | Registered and approved (valid enrollment key, or already approved). |
| 200 | `pending` | Registered. Waits for an admin. |
| 400 | `invalid` | The request is not valid, or the body is not valid JSON. |
| 401 | `invalid_enrollment_key` | A key was sent and it is not valid. |
| 403 | `rejected` | This agent was rejected by an admin. |
| 429 | `throttled` | Too many pending requests in total or from this address, or the rate limit was hit. |

All bodies have the form:

```json
{ "status": "pending", "message": "..." }
```

Sending the same agent ID and secret again returns the current state and creates nothing new.

Rate limit: 30 requests per source address per hour by default (`Ingest:EnrollPerAddressPerHour`).

## POST /api/v1/agent/checkin

The installed agent (1.3 and later) asks every 10 minutes whether it should send its inventory. Headers `X-Agent-Id` and `X-Agent-Secret`, as for the inventory. The body is optional:

```json
{
  "agent_version": "1.7.0",
  "server": "https://topfeed.example.com",
  "nonce": "5f0c1e9a7d3b44c2a1e8b6d4f2a90c17",
  "key_id": "c504c2b334b5787e",
  "update_mode": "signed",
  "platform": "windows",
  "allow_update": false,
  "allow_extensions": true,
  "collect_access": false
}
```

| Field | Meaning |
| --- | --- |
| `server` | The address the agent used. The device page shows it under "Reaches TopFeed at". |
| `nonce` | Random value (16 to 64 letters and digits) the signed answer repeats, so an old answer cannot be played again (agent 1.4+) |
| `key_id` | ID of the TopFeed signing key the agent trusts, empty without one (agent 1.4+) |
| `update_mode` | `signed` (checks TopFeed's signature), `tls` (no key: updates only over a verified connection) or `none` (no key and the certificate check is off) (agent 1.4+) |
| `platform` | `windows`, `linux` or `macos` (agent 1.5+) |
| `allow_update` | The device allows updates started by TopFeed (agent 1.5+; TopFeed then offers updates only when it is `true`) |
| `allow_extensions` | The device runs extensions from TopFeed (agent 1.5+) |
| `collect_access` | The device was installed with "Collect accounts and access" (agent 1.8+) |

Answer (200):

```json
{
  "status": "ok",
  "report": true,
  "reason": "requested by admin",
  "check_minutes": 10,
  "update": false,
  "latest_version": "1.4.0",
  "servers": ["https://proxy.example.com"],
  "agent_id": "e316a9fb-72b9-4b07-9bf6-9de62c5bb165",
  "nonce": "5f0c1e9a7d3b44c2a1e8b6d4f2a90c17",
  "signing_key": null,
  "extensions": "risk:9f2c…e41a;bitlocker:07ad…9b3c",
  "access": false
}
```

| Field | Meaning |
| --- | --- |
| `status` | `ok`, or `pending_approval` while the device waits for approval |
| `report` | Collect and send the inventory now (no report received yet, report interval passed, data requested on the device page, or faster reports). From 1.9 an approved agent also reports on `false` when the installed software changed since its last report |
| `reason` | Why, for the agent's log |
| `check_minutes` | The agent skips scheduled runs until this many minutes have passed |
| `update` | Replace the script with the one from `GET /agent/windows` or `/agent/unix`, then report |
| `latest_version` | Version of the script the server hands out |
| `servers` | Other addresses the agent tries when its own does not answer (Agent deployment page, "Also as fallback") |
| `agent_id`, `nonce` | Repeated from the request; the agent checks both |
| `signing_key` | TopFeed's current public key (base64 SubjectPublicKeyInfo) when the agent sent another key ID or none; otherwise `null` |
| `extensions` | For an approved agent that sent `allow_extensions: true`: the extensions for this device as `name:sha256` separated by `;` (empty when none apply). Otherwise `null`. |
| `access` | `true` while TopFeed takes accounts and access (Agent deployment page). Agents collect them only then, and only when the device allows it. |

The answer is signed: header `X-TopFeed-Signature` holds an RSA signature (PKCS#1 v1.5, SHA-256, base64) over the line `topfeed-agent-checkin-v1`, a line feed, and the exact bytes of the body. TopFeed signs with the key named in `key_id` while it still has that key, otherwise with its current key; `X-TopFeed-Key-Id` names the key used. See [Signed updates and answers](../agent/updates.md#signed-updates-and-answers).

Other answers: 401 `enrollment_required` or `revoked` (the agent sends its inventory, which registers it again), 403 `rejected`, 413 when the body is larger than 16 KB, 400 when it is not valid JSON, 429 when the rate limit is hit: 30 check-ins per agent and hour (`Ingest:CheckInsPerAgentPerHour`) and 20'000 per client address and hour (`Ingest:CheckInPerAddressPerHour`). The limit per agent counts only requests with a valid agent ID and secret; requests without one are held by the limit per address, so nobody can use up an agent's check-ins by sending its ID.

A check-in also sets the agent's last contact.

## GET /api/v1/agent/extensions/{name}

The script of one extension, for agents from 1.5. Headers `X-Agent-Id` and `X-Agent-Secret`. TopFeed answers 200 with the script (Windows: UTF-8 with byte order mark; Linux and macOS: UTF-8, line feeds) only when the agent is approved, its last check-in said `allow_extensions: true` and the extension applies to its platform and name; otherwise 404 (401 / 403 as for the check-in). The response is not signed: the agent checks it against the SHA-256 in the signed check-in answer. Rate limit: 120 downloads per agent and hour (`Ingest:ExtensionDownloadsPerAgentPerHour`); the agent downloads only new and changed scripts. A server before TopFeed 0.5 answers 404; the agent then reports on its own interval.

## POST /api/v1/ingest/device

Delivers one inventory.

**Headers**

| Header | Required | Meaning |
| --- | --- | --- |
| `Content-Type: application/json` | Yes | |
| `X-Agent-Id` | Yes | The agent ID used at registration. |
| `X-Agent-Secret` | Yes | The secret used at registration. |

No API key is needed or used.

**Body**

```json
{
  "schema_version": "1.0",
  "agent_id": "3f0c6a1e-5b7d-4c7e-9a44-0d5e6f1b2a90",
  "agent_version": "1.0.0",
  "collected_at": "2026-11-05T08:30:00Z",
  "hostname": "NB-1013",
  "serial_number": "PF3ABC12",
  "smbios_uuid": "4c4c4544-0042-3510-8054-b7c04f563533",
  "manufacturer": "LENOVO",
  "model": "ThinkPad T14 Gen 4",
  "chassis_type": "laptop",
  "is_virtual": false,
  "vdi": null,
  "os": { "family": "windows", "name": "Windows 11 Pro", "version": "10.0.26100", "build": "26100.2033" },
  "hardware": {
    "cpu": "Intel(R) Core(TM) i7-1365U",
    "ram_mb": 32768,
    "disks": [
      { "name": "Disk 0", "model": "NVMe SSD", "size_gb": 477, "type": "nvme",
        "volumes": [ { "name": "C:", "size_mb": 486400, "used_mb": 301568, "encrypted": true } ] }
    ]
  },
  "security": {
    "bitlocker": { "os_volume": "on", "method": "XtsAes256", "protectors": ["tpm", "recoverypassword"] },
    "secure_boot": "enabled",
    "tpm": { "present": true, "version": "2.0", "enabled": true, "activated": true },
    "bios_password": { "admin": "set", "poweron": "not_set", "method": "hp_wmi" }
  },
  "identity": {
    "entra_device_id": "0b6f8f52-1111-2222-3333-444455556666",
    "ad_object_guid": null,
    "intune_device_id": "9a1d2c3b-aaaa-bbbb-cccc-ddddeeeeffff",
    "falcon_aid": "0123456789abcdef0123456789abcdef",
    "splashtop_id": null,
    "domain": null,
    "last_user_upn": "EXAMPLE\\user1"
  },
  "network_adapters": [
    {
      "mac": "3C:52:82:11:22:33",
      "type": "ethernet",
      "bus": "pci",
      "physical": true,
      "description": "Intel(R) Ethernet Connection",
      "ips": ["10.20.30.40"],
      "gateways": ["10.20.30.1"],
      "dns_servers": ["10.20.1.10", "10.20.1.11"],
      "dhcp": true
    }
  ],
  "software_inventory_complete": true,
  "all_user_profiles_enumerated": true,
  "software": [
    {
      "name": "7-Zip 24.08 (x64)",
      "version": "24.08",
      "publisher": "7-Zip",
      "scope": "machine",
      "upgrade_code": null,
      "package_family_name": null,
      "architecture": "x64",
      "installed_on": "2026-11-03"
    }
  ],
  "custom_values": {
    "risk_score": "42"
  },
  "access": {
    "accounts": [
      { "name": "Administrator", "full_name": null, "enabled": false, "admin": true, "last_logon": null, "password_last_set": "2026-01-12T09:00:00Z", "password_never_expires": true, "id": "S-1-5-21-1000-1000-1000-500" }
    ],
    "groups": [ { "name": "Administrators", "admin": true, "members": ["PC-0042\\Administrator", "CORP\\Domain Admins"] } ],
    "profiles": [ { "user": "CORP\\user042", "path": "C:\\Users\\user042", "last_used": "2026-05-04T07:55:00Z", "loaded": true } ],
    "ssh_keys": [ { "user": "administrators", "file": "C:\\ProgramData\\ssh\\administrators_authorized_keys", "type": "ssh-ed25519", "bits": 256, "fingerprint": "SHA256:Xq3…m0E", "comment": "ops@example.test", "options": null } ],
    "remote": { "rdp": true, "rdp_nla": true, "rdp_port": 3389, "ssh_server": false, "winrm": true, "firewall_enabled": true, "firewall_profiles_off": [] },
    "complete": true,
    "unread": []
  },
  "agent_notes": [
    { "level": "error", "message": "Extension backup.ps1 ended with exit code 1", "first_at": "2026-05-04T06:10:02Z", "last_at": "2026-05-04T08:10:03Z", "count": 3 }
  ]
}
```

**Validation**

| Rule | Limit |
| --- | --- |
| `agent_id` | Required, must equal the agent ID of the credential |
| `hostname` | Required, at most 255 characters |
| `collected_at` | At most 5 minutes in the future, at most 30 days old |
| `hardware.disks` | At most 16, each with at most 32 `volumes`. `name` and `volumes` are optional (agents before 1.7 do not send them). `volumes` is null when the agent cannot tell which volumes are on the drive; `size_mb`, `used_mb` (MiB) and `encrypted` are null when unknown. |
| `security.*` | Each value at most 4'000 characters as JSON |
| `network_adapters` | At most 32, each with at most 16 `ips`, 8 `gateways` and 8 `dns_servers`. `gateways`, `dns_servers` and `dhcp` are optional (agents before 1.6 do not send them). An adapter without a `mac`, or with one of more than 40 characters, is left out and does not refuse the inventory. |
| `software` | At most 5'000. `installed_on` is optional (agent 1.10 and later): the day of the installation or the last update. A text that is no date counts as unknown. |
| `custom_values` | Optional. At most 50 entries; names of 1 to 40 lower-case letters, digits or underscores; values text, a number, true or false, at most 1'000 characters. Stored as custom fields (`custom_` plus the name), see [Custom fields](../admin/fields.md). |
| `access` | Optional (agent 1.8 and later, only with "Collect accounts and access" on the device and in TopFeed). Lists `accounts`, `groups`, `profiles`, `ssh_keys`, the object `remote` (`rdp`, `rdp_nla`, `rdp_port`, `ssh_server`, `ssh_running`, `ssh_password_login`, `ssh_root_login`, `ssh_port`, `winrm`, `firewall_enabled`, `firewall_profiles_off`, `screen_sharing`, `remote_management`), `complete` and `unread`. Never refuses the inventory: a value of the wrong kind counts as unknown, an entry without a name is left out, lists are cut at 500 entries and 50 SSH keys per account. Dropped unless TopFeed takes accounts and access. See [Accounts and access](../agent/accounts-and-access.md). |
| `agent_notes` | Optional (agent 1.8 and later). The warnings and errors the agent logged since its last accepted report: `level` `warn` or `error`, `message`, `first_at`, `last_at`, `count`. Never refuses the inventory: TopFeed keeps the 20 newest, errors first, with messages cut to 500 characters, and leaves out empty ones. See [Warnings and errors in TopFeed](../agent/troubleshooting.md#warnings-and-errors-in-topfeed). |

**Responses**

| Code | `status` | Meaning |
| --- | --- | --- |
| 202 | `accepted` | Stored in the queue. The body also has `ingest_id`. |
| 202 | `duplicate` | The same payload (agent ID and `collected_at`) was already received, also when two copies arrive at the same moment. |
| 202 | `pending_approval` | Received and held. The agent is not approved yet, or it reports another serial number or UUID than the approved one. |
| 422 | `identity_missing` | The agent is approved, but the payload has neither the serial number nor the UUID of the approved machine (both missing or placeholders). Not processed; the approval stays. Run the agent as root or administrator. |
| 400 | (problem details) | Invalid JSON, a damaged gzip body, missing or wrong `agent_id`, validation errors, too many entries, or `collected_at` out of range. |
| 413 | (problem details) | The body is larger than 10 MB (after decompression). |
| 401 | `enrollment_required` | Unknown agent ID or secret. Register first. |
| 401 | `revoked` | The credential was revoked. Register again. |
| 403 | `rejected` | The agent was rejected by an admin. |
| 429 | | Rate limit: 10 requests per agent and hour by default (`Ingest:PerAgentPerHour`), and 1'000 per client address and hour on all ingest paths (`Ingest:PerAddressPerHour`). The limit per agent counts only requests with a valid agent ID and secret. |

Example:

```bash
curl -sS -X POST https://topfeed.example.com/api/v1/ingest/device \
  -H "Content-Type: application/json" \
  -H "X-Agent-Id: 3f0c6a1e-5b7d-4c7e-9a44-0d5e6f1b2a90" \
  -H "X-Agent-Secret: $AGENT_SECRET" \
  --data @inventory.json
```

```json
{ "status": "accepted", "ingest_id": "0193a5b2-7c1e-7d3a-9f10-2b6c8d4e5f60" }
```

An accepted inventory is processed in the next sync run, not at once.

## Integration proxies

`/api/v1/proxy/*` is the interface between TopFeed and its own [integration proxies](../admin/integration-proxies.md). It is not meant for other programs and can change with every version. The two sides say which version they speak (`X-Proxy-Protocol`), and the types are in `src/TopFeed.Sources/Proxies/ProxyProtocol.cs`.

| Request | Purpose |
| --- | --- |
| `POST /api/v1/proxy/enroll` | Registers a proxy, which then waits for an admin |
| `POST /api/v1/proxy/checkin` | Every 30 seconds: the state of the integrations; the answer says what is approved, paused or to be read now |
| `POST /api/v1/proxy/snapshots` | Announces the records of a read; the answer names the parts that are missing |
| `PUT /api/v1/proxy/snapshots/{id}/parts/{n}` | One part, compressed. With the last one the delivery counts. |
| `/api/v1/proxy/agents/...` | The requests of push agents that the proxy passes on |

## Agent script downloads

| Path | Returns |
| --- | --- |
| `GET /agent/windows` | The PowerShell script as `text/plain`, for `irm ... | iex` |
| `GET /agent/topfeed-agent.ps1` | The same script under its file name |
| `GET /agent/unix` | The bash script as `text/plain`, for `curl ... | bash` |
| `GET /agent/topfeed-agent.sh` | The same script under its file name |

The server writes its own address into the script: an address from the Agent deployment page if the download came in under it (for example through a reverse proxy, with `ForwardedHeaders` set), otherwise the value of `Agent:PublicUrl` if set, otherwise the address of the request when its host name is one the server is known under: `localhost`, the machine name, a name from `Tls:Hostnames`, a name in the server certificate, or the host of an address on the Agent deployment page. For any other host name the script is served without an address and asks for `-Server` or `--server`. The downloads are anonymous and signed, so a made-up `Host` header never ends up in a signed script. These anonymous downloads never contain an enrollment key. They contain TopFeed's current public signing key, and the response is signed: `X-TopFeed-Signature` over the line `topfeed-agent-script-v1`, a line feed and the exact bytes of the script, with the key given as `?key=<key ID>` while TopFeed has it, otherwise (also for a value that is not a key ID) with the current key (`X-TopFeed-Key-Id`). The one-liners on the Agent deployment page also pass the address to the script (`TOPFEED_SERVER`, `--server`), so it does not depend on this.

## Health

### GET /health/live

Returns 200 as soon as the process answers.

```json
{ "status": "Healthy" }
```

### GET /health/ready

Returns 200 when the database is reachable and all migrations are applied. Otherwise 503:

```json
{ "status": "Unhealthy", "reason": "pending migrations" }
```

The other reason is `database unreachable`.

### GET /api/v1/health

Without a key, only the overall state:

```json
{ "status": "Healthy" }
```

| Status | Condition |
| --- | --- |
| `Unhealthy` | An enabled integration has failed 3 or more times in a row. |
| `Degraded` | An enabled integration has never succeeded, its last run ended with an error, or its last success is older than twice its interval (or twice the scheduler interval, if that is longer). |
| `Healthy` | Otherwise. |

With the header `X-API-Key` and a key of purpose `monitoring`, the answer has details:

```bash
curl -sS https://topfeed.example.com/api/v1/health -H "X-API-Key: $MONITORING_KEY"
```

| Field | Meaning |
| --- | --- |
| `status` | As above |
| `running` | A sync run is active right now |
| `lastRun` | Start, end, status and dry run flag of the last run |
| `integrations` | Per enabled integration: ID, name, type, last success, last record count, consecutive failures, last error, dry run flag |
| `ingestBacklog` | Inventories waiting in the queue |
| `dirtyDevices` | Devices waiting to be merged |
| `openMatchCandidates` | Open candidates and conflicts |
| `openAlerts` | Open alerts |

## GET /odata/v1/

A read-only [OData v4](https://www.odata.org/) feed. Excel and Power BI use it, and any other OData client or script can. The tables, their meaning and the limits are described under [Excel and Power BI](../guide/excel-and-power-bi.md).

| Address | Answer |
| --- | --- |
| `/odata/v1/` | List of the tables |
| `/odata/v1/$metadata` | Columns, types and keys of all tables (XML) |
| `/odata/v1/<table>` | Rows of a table (JSON) |
| `/odata/v1/<table>/$count` | Number of rows |

**Sign-in:** a key with purpose `reporting`, as the password of HTTP Basic (any user name) or in the header `X-API-Key`. Over plain HTTP the feed answers 403, except in Development.

**Options:** `$select`, `$filter`, `$orderby`, `$top`, `$skip` and `$count=true`. An answer holds up to 5'000 rows; when there are more, `@odata.nextLink` is the address of the next ones. Follow it as it is.

```bash
curl -sS -G https://topfeed.example.com/odata/v1/Devices -H "X-API-Key: $REPORTING_KEY" \
  --data-urlencode '$select=AssetId,Template,LastSeen' \
  --data-urlencode "\$filter=Archived eq false and contains(tolower(AssetId),'nb-')"
```

| Code | Meaning |
| --- | --- |
| 200 | The rows |
| 400 | An option is not valid, for example a column that does not exist |
| 401 | No key, a revoked key, or a key for another purpose |
| 403 | Plain HTTP |
| 404 | No such table |
| 429 | More than 1'200 requests per client address and minute (`Reporting__RequestsPerAddressPerMinute`) |
| 501 | Not supported: `$expand`, `$apply`, `$search`, single rows, functions and batches |

## POST /mcp

A read-only server for the [Model Context Protocol](https://modelcontextprotocol.io/) with the transport Streamable HTTP. It keeps no sessions: every request stands alone, and `GET` and `DELETE` answer 405. The tools, and how to connect an assistant, are described under [AI assistants](../guide/ai-assistants.md).

**Sign-in:** a key with purpose `assistant`, in `Authorization: Bearer` or in `X-API-Key`. Over plain HTTP it answers 403, except in Development.

```bash
curl -sS https://topfeed.example.com/mcp -H "Authorization: Bearer $ASSISTANT_KEY" \
  -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_status","arguments":{}}}'
```

| Code | Meaning |
| --- | --- |
| 200 | The answer. A question that is not valid, for example with a field that does not exist, is answered with `isError` and the reason. |
| 401 | No key, or a wrong one |
| 403 | Plain HTTP, or a request from a page of another site (`Origin`) |
| 404 | AI assistants are switched off |
| 413 | A request larger than 256 KB |
| 429 | More than 300 requests per client address and minute (`Assistants__RequestsPerAddressPerMinute`) |

## POST /api/v1/admin/run

Starts a sync run and returns when it has finished.

| Parameter | Meaning |
| --- | --- |
| `integration` (query, optional) | ID of one integration. Only this source is pulled. Without it all enabled sources are pulled. |

The request needs the header `X-Requested-With` (any value). It protects the signed-in browser session against requests other websites start (CSRF).

```bash
curl -X POST -H "X-Requested-With: curl" http://localhost:5080/api/v1/admin/run
curl -X POST -H "X-Requested-With: curl" "http://localhost:5080/api/v1/admin/run?integration=intune"
```

Response:

```json
{ "runId": "0193a5b2-7c1e-7d3a-9f10-2b6c8d4e5f60", "status": "ok", "dryRun": true, "summary": "..." }
```

If another run is active, `status` is `skipped` and `summary` is "another run is in progress" or "another TopFeed instance is running a sync".

> [!NOTE]
> This endpoint requires the admin role. In the Development environment every request is the local admin, so the `curl` commands above work as shown. In Production the caller needs a signed-in browser session as the local administrator or with the role `TopFeed.Admin`. There is no API key for this endpoint. Use "Run sync now" on the dashboard instead.
