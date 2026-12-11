# API reference

TopFeed has a small HTTP API. Most of it exists for the push agent and for monitoring. All configuration is done in the admin UI.

Base URL in the examples: `https://topfeed.example.com`.

| Endpoint | Purpose | Authentication |
| --- | --- | --- |
| `POST /api/v1/agent/enroll` | Register a push agent | None, or an enrollment key |
| `POST /api/v1/ingest/device` | Deliver an inventory | Agent ID and secret |
| `GET /agent/windows`, `GET /agent/topfeed-agent.ps1` | Download the Windows agent script | None |
| `GET /agent/unix`, `GET /agent/topfeed-agent.sh` | Download the Linux and macOS agent script | None |
| `GET /health/live` | Liveness | None |
| `GET /health/ready` | Readiness | None |
| `GET /api/v1/health` | Health summary, details with a monitoring key | None, or a monitoring key |
| `POST /api/v1/admin/run` | Start a sync run | Signed-in admin |

General rules:

- JSON field names are in `snake_case` for the agent endpoints.
- Request bodies may be compressed (`Content-Encoding: gzip`).
- The maximum body size is 10 MB. The maximum JSON depth for an inventory is 16.
- API keys have the form `tf_<prefix>_<secret>`. There are two purposes: `ingest` (enrollment key) and `monitoring`.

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
  "agent_version": "1.0.0"
}
```

`agent_id` (a UUID) and `secret` (32 to 200 characters) are required.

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
    "disks": [ { "model": "NVMe SSD", "size_gb": 512, "type": "ssd" } ]
  },
  "security": {
    "bitlocker": { "os_volume": "on", "method": "XtsAes256", "protectors": ["tpm", "recoverypassword"] },
    "secure_boot": "enabled",
    "tpm": { "present": true, "version": "2.0", "enabled": true, "activated": true },
    "bios_password": null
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
      "ips": ["10.20.30.40"]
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
      "architecture": "x64"
    }
  ],
  "custom_values": {
    "risk_score": "42"
  }
}
```

**Validation**

| Rule | Limit |
| --- | --- |
| `agent_id` | Required, must equal the agent ID of the credential |
| `hostname` | Required, at most 255 characters |
| `collected_at` | At most 5 minutes in the future, at most 30 days old |
| `hardware.disks` | At most 16 |
| `security.*` | Each value at most 4'000 characters as JSON |
| `network_adapters` | At most 32, each with at most 16 `ips` |
| `software` | At most 5'000 |
| `custom_values` | Optional. At most 50 entries; names of 1 to 40 lower-case letters, digits or underscores; values text, a number, true or false, at most 1'000 characters. Stored as custom fields (`custom_` plus the name), see [Custom fields](fields.md). |

**Responses**

| Code | `status` | Meaning |
| --- | --- | --- |
| 202 | `accepted` | Stored in the queue. The body also has `ingest_id`. |
| 202 | `duplicate` | The same payload (agent ID and `collected_at`) was already received, also when two copies arrive at the same moment. |
| 202 | `pending_approval` | Received and held. The agent is not approved yet, or it reports another serial number or UUID than the approved one. |
| 422 | `identity_missing` | The agent is approved, but the payload has neither the serial number nor the UUID of the approved machine (both missing or placeholders). Not processed; the approval stays. Run the agent as root or administrator. |
| 400 | (problem details) | Invalid JSON, missing or wrong `agent_id`, validation errors, too many entries, or `collected_at` out of range. |
| 401 | `enrollment_required` | Unknown agent ID or secret. Register first. |
| 401 | `revoked` | The credential was revoked. Register again. |
| 403 | `rejected` | The agent was rejected by an admin. |
| 429 | | Rate limit: 10 requests per agent and hour by default (`Ingest:PerAgentPerHour`), and 1'000 per client address and hour on all ingest paths (`Ingest:PerAddressPerHour`). |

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

## Agent script downloads

| Path | Returns |
| --- | --- |
| `GET /agent/windows` | The PowerShell script as `text/plain`, for `irm ... | iex` |
| `GET /agent/topfeed-agent.ps1` | The same script under its file name |
| `GET /agent/unix` | The bash script as `text/plain`, for `curl ... | bash` |
| `GET /agent/topfeed-agent.sh` | The same script under its file name |

The server writes its own address into the script: the value of `Agent:PublicUrl` if set, otherwise the address of the request. These anonymous downloads never contain an enrollment key.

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

## POST /api/v1/admin/run

Starts a sync run and returns when it has finished.

| Parameter | Meaning |
| --- | --- |
| `integration` (query, optional) | ID of one integration. Only this source is pulled. Without it all enabled sources are pulled. |

```bash
curl -X POST http://localhost:5080/api/v1/admin/run
curl -X POST "http://localhost:5080/api/v1/admin/run?integration=intune"
```

Response:

```json
{ "runId": "0193a5b2-7c1e-7d3a-9f10-2b6c8d4e5f60", "status": "ok", "dryRun": true, "summary": "..." }
```

If another run is active, `status` is `skipped` and `summary` is "another run is in progress" or "another TopFeed instance is running a sync".

!!! note
    This endpoint requires the admin role. In the Development environment every request is the local admin, so the `curl` commands above work as shown. In Production the caller needs a signed-in browser session as the local administrator or with the role `TopFeed.Admin`. There is no API key for this endpoint. Use "Run sync now" on the dashboard instead.
