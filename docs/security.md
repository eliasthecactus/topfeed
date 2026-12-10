# Security

This page describes the security model as it is implemented: who can do what, how secrets are stored, and which paths need to be reachable from where.

!!! warning
    The Entra ID sign-in has not been exercised against a real tenant. Verify role assignment and sign-out in your environment before you rely on them. See [Status and known limitations](status.md).

## Trust boundaries

```mermaid
flowchart LR
    subgraph Outside["Device networks"]
        AG["Push agents"]
    end
    subgraph Internal["Admin network"]
        AD["Admins and viewers"]
        MON["Monitoring"]
    end
    PX["Reverse proxy (TLS)"]
    subgraph Stack["TopFeed stack"]
        APP["Application"]
        DB[("PostgreSQL")]
        KEY[("Key ring")]
    end
    AG -->|"/api/v1/ingest/*, /api/v1/agent/enroll, /agent/*"| PX
    AD -->|"Admin UI, Entra ID sign-in"| PX
    MON -->|"/health/*, /api/v1/health"| PX
    PX --> APP
    APP --> DB
    APP --- KEY
```

## Who authenticates how

| Caller | Mechanism | Scope |
| --- | --- | --- |
| Admins and viewers | Entra ID sign-in (OpenID Connect) with app roles | Admin UI and `POST /api/v1/admin/run` |
| Push agent, reporting | `X-Agent-Id` and `X-Agent-Secret`, one credential per device | `POST /api/v1/ingest/device` |
| Push agent, registering | Nothing, or an enrollment key | `POST /api/v1/agent/enroll` |
| Monitoring | API key with purpose `monitoring` | Details of `GET /api/v1/health` |
| Anyone | None | `/health/live`, `/health/ready`, the state field of `/api/v1/health`, the agent script downloads |

### Admin UI

- Roles: `TopFeed.Viewer` can read, `TopFeed.Admin` can change. An admin is also a viewer.
- Every page requires at least the viewer role.
- Every change action checks the admin role in server-side code (Blazor Server runs page logic on the server). The read-only state of inputs is not the only protection.
- Outside the Development environment the application does not start without an Entra ID client ID.

!!! danger "Development mode has no sign-in"
    With `ASPNETCORE_ENVIRONMENT=Development` and no Entra ID configuration, every request is treated as a local admin. This mode exists for local work and demos. Never use it on a server that others can reach.

### Push agents

- Each agent creates its own secret (32 to 200 characters). The server stores only a SHA-256 hash and compares in constant time.
- **Push agents need no API key.** A report is authenticated by the agent's own ID and secret.
- A credential only works after approval, by an admin or through an enrollment key.
- The approval is pinned to the machine's serial number and SMBIOS UUID. A report with different values is held and the agent goes back to pending. See [identity pinning](agent-enrolment.md#identity-pinning).
- Approving a new agent for a machine revokes the old agent of that machine.
- A stolen secret therefore allows one thing: sending inventory that claims to be that same machine, until the agent is revoked.

### Enrollment keys

- Form `tf_<prefix>_<secret>`, stored as a SHA-256 hash, shown once.
- Anyone with the key can register devices that are approved without review. Keep the key out of public scripts and repositories, use a separate key per rollout, and revoke it when the rollout is done.
- The agent removes the key from its configuration after the first successful registration.
- The anonymous script downloads (`/agent/windows`, `/agent/unix`) never contain a key.

## What a hostile sender can and cannot do

| Attempt | Result |
| --- | --- |
| Send inventory without a credential | `401 enrollment_required` |
| Register many fake devices without a key | Requests wait as pending. Limits: 50 pending per address, 2'000 in total, 30 registrations per address and hour. Nothing is processed without approval. Pending requests without contact expire after 30 days. |
| Reuse an approved agent's secret for another machine | The serial number or UUID differs, the payload is held and the agent returns to pending. |
| Register a new agent that claims the serial of an existing machine | The request carries a warning. If an admin approves it, the old agent is revoked. The decision is in the audit log. |
| Send huge or deeply nested payloads | Rejected: 10 MB body limit, JSON depth 16, limits on list sizes. |
| Flood the ingest endpoint | Rate limit per agent ID. Note that the limit is keyed on the `X-Agent-Id` header before authentication, so it does not stop a sender that varies the header. Put a rate limit on the reverse proxy as well. |

Inventory data is **claims made by a device**. TopFeed treats it accordingly: matching needs hard identifiers, hostname alone never creates a full link, and everything can be reviewed in dry run.

## Secrets at rest

| Secret | Storage |
| --- | --- |
| Integration passwords, tokens, client secrets, the SMTP password | Encrypted with ASP.NET Data Protection in the database. Write-only in the UI. Masked in the audit log. |
| Data Protection key ring | Files in `DataProtection:KeyDirectory` (`/keys` volume). Optionally encrypted with a certificate (`DataProtection:CertificateThumbprint`). |
| Agent secrets | SHA-256 hash only |
| API keys | SHA-256 hash and a visible prefix |
| Database password, Entra ID client secret | The `.env` file on the host. Keep it at mode 600. |

Consequences:

- A database dump alone does not reveal integration passwords. A dump **plus** the key ring does. Protect the backup folder, which contains both.
- If the key ring is lost, stored integration secrets cannot be decrypted. Enter them again.

## Network exposure

- The application speaks plain HTTP on port 8080, bound to `127.0.0.1` by default. TLS ends at the reverse proxy.
- If forwarded headers are enabled, only the proxies and networks you list are trusted for `X-Forwarded-*`. Without that, rate limits and the recorded source address would see the proxy's address or a forged one.
- If agents report from outside, publish only `/api/v1/ingest/*`, `/api/v1/agent/enroll` and `/agent/*`. Keep the admin UI on the internal network. See [Deployment](deployment.md#publish-only-what-agents-need).
- The application redirects HTTP to HTTPS and, outside Development, sends HSTS.

Outbound connections go to TOPdesk, Microsoft Graph, the Falcon API, Splashtop, vCenter, your domain controllers (LDAPS) and your mail server. TOPdesk is only accepted over HTTPS. vCenter certificate validation is on by default.

## Least privilege for integrations

Give each integration account read access only, with one exception:

| Integration | Access needed |
| --- | --- |
| Active Directory | Read computer objects below the base DN |
| Intune | Graph application permission to read managed devices (and reports, if software is read) |
| CrowdStrike | API client with read access to hosts (and Discover, if software is read) |
| Splashtop | API token with read access |
| vCenter | Read-only role |
| TOPdesk | Operator with an application password. Read and write on asset management for the mapped templates. Create incidents only if you use that channel. |

## Audit

- Every settings change, every integration change and every manual decision (link, unlink, accept, dismiss, approve, reject, revoke, mute) is stored with user, time, old and new value.
- Every write to the outside is stored as an action with its state: planned, executed or failed.
- Field values keep a history per device.

## Not implemented

Planned in the specification and not in the code: device certificates for agents, a signed compiled agent, separate listeners for agent and admin traffic, separate database roles. See [Status and known limitations](status.md#planned-not-built).
