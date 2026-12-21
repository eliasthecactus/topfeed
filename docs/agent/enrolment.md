# Enrolment and approval

Every push agent has its own credential. Before the server processes data from an agent, the agent must be **enrolled** (registered) and **approved**. There is no shared key that all agents use to send data.

## The idea in short

1. On its first run the agent invents an agent ID and a secret and registers both with the server.
2. The server stores a hash of the secret and the facts the agent states about its machine: hostname, serial number, SMBIOS UUID, manufacturer, model, OS.
3. An admin approves the request on the **Agent approvals** page. Or the agent presented a valid **enrollment key** and is approved at once.
4. From then on the agent authenticates every report with `X-Agent-Id` and `X-Agent-Secret`.
5. The approval is tied to the machine: serial number plus SMBIOS UUID.

## Sequence

```mermaid
sequenceDiagram
    autonumber
    participant A as Push agent
    participant S as TopFeed
    participant U as Admin

    A->>A: Create agent ID and secret
    A->>S: POST /api/v1/agent/enroll (agent ID, secret, machine facts)
    alt Valid enrollment key in X-Enrollment-Key
        S-->>A: 200 status approved
    else No key
        S-->>A: 200 status pending
        S->>U: Alert "Push agent waiting for approval"
    end
    A->>S: POST /api/v1/ingest/device (X-Agent-Id, X-Agent-Secret)
    alt Agent is pending
        S-->>A: 202 pending_approval
        Note over S: Newest payload is held, not processed
        U->>S: Approve on the Agent approvals page
        Note over S: Held payload goes to the queue
    else Agent is approved
        S->>S: Check serial and UUID against the approval
        S-->>A: 202 accepted
    end
    Note over S: Next sync run processes the queue
```

## States of an enrolment

```mermaid
stateDiagram-v2
    [*] --> Pending: registered without key
    [*] --> Approved: registered with enrollment key
    Pending --> Approved: admin approves
    Pending --> Rejected: admin rejects
    Pending --> [*]: no contact for 30 days
    Approved --> Revoked: admin revokes, or replaced by a new enrolment
    Approved --> Pending: reports a different machine
```

| State | What the agent experiences | What the server does with its data |
| --- | --- | --- |
| Pending | Reports are answered with `202 pending_approval`. | The newest payload is held. Nothing is processed. |
| Approved | `202 accepted` | Payloads go to the queue and are processed in the next run. |
| Rejected | `403` | Nothing is accepted. |
| Revoked | `401`, the agent registers again and waits for a new approval. | Nothing is accepted with the old secret. |

## With or without an enrollment key

| | Without key | With enrollment key |
| --- | --- | --- |
| Suited for | Single devices, small numbers | Mass rollout through Intune, GPO, Ansible |
| Approval | By an admin, per device | Automatic |
| Risk | None from the key | Anyone who has the key can register devices. Treat it like a password. |

An enrollment key is an API key with the purpose "ingest". Create it on the **Agent deployment** page or under **API keys**. It has the form `tf_<prefix>_<secret>`, is shown once and stored only as a hash. Revoke it under API keys when the rollout is done. Agents that are already approved keep working, because they no longer use the key.

The key is **only** used for registration. It is never part of a report, and the server never writes a key into the script it serves at `/agent/windows` or `/agent/unix`. Only the download from the Agent deployment page, made by a signed-in admin, contains the key.

## Approving a request

The **Agent approvals** page has four tabs: Waiting, Approved, Rejected, Revoked. Each waiting request shows the stated machine facts, the address it came from and a preview of what approval would lead to:

| "Would write to" | Meaning |
| --- | --- |
| Existing asset | The held inventory was run through the matching steps and leads to one TOPdesk asset. The text names the asset and the method, for example "matched by serial number". |
| New (not in TOPdesk yet) | No asset matches. After approval the device shows up as an unknown device, unless you tick "Create the TOPdesk asset in the next sync run". |
| Needs review | Matching found only a hostname candidate, or a conflict. Decide on the Devices page (tab Needs a decision) after approval. |

The preview is built from the held inventory, so it appears once the agent has delivered its first report.

Actions:

- **Approve**, optionally with a note and with "Create the TOPdesk asset in the next sync run". The asset creation respects [dry run](../guide/dry-run.md): while it is held back it is listed under [pending changes](../guide/dry-run.md#pending-changes), and the first sync run in which creating hardware assets and the device's sources are live creates it. The held inventory is processed in the next sync run with the time it was collected, so "last seen" can show hours. Approving also asks the agent for a fresh inventory at its next check-in (every 10 minutes by default).
- **Reject**. The agent's data is not accepted.
- **Revoke access** (on the Approved tab). The agent must register again.

Waiting requests of the same device: an agent can register again while an older request of the same device still waits (same agent ID, or the same serial number and UUID). That happens after a reinstall or when the agent lost its secret. What happens then depends on how the new request arrives:

- **Without an enrollment key, from the same address** as the older request: the newer request replaces the older one. The older request moves to the Revoked tab with the note "replaced by a newer request from the same device"; its secret no longer works. The newer request carries a warning that it replaced an earlier one.
- **Without an enrollment key, from a different address** (or when one of the addresses is not known): nothing is replaced. Both requests stay on the Waiting tab, each with a warning, and each keeps its held inventory. A registration without a key proves nothing: the agent ID, serial number and UUID in it are only claims, so a request from elsewhere must not remove the request of the real device. Check both, then decide.
- **With an enrollment key**: the request is approved at once and the other waiting requests of the device are closed, as before.

Approving or rejecting a request settles the other waiting requests of the same device as well (revoked, or rejected with it).

Every decision is written to the audit log (area "agent").

### Warnings

| Warning text | When | What to do |
| --- | --- | --- |
| "This agent ID is already enrolled with another secret. Expected after a reinstall; otherwise another machine may be impersonating it." | The agent ID is known and approved, but the secret is new. | Normal when the agent lost its secret but kept its ID. If you did not expect it, check the machine first. |
| "Another approved agent already reports this serial number and UUID. Expected after a wipe or reinstall of the device (approving replaces the old agent); otherwise another machine may be impersonating it." | A different agent ID claims a machine that already has an approved agent. | Normal after a wipe. Approving **revokes the old agent**. |
| "Approved as X, but now reports a different machine: ..." | An approved agent sent a payload with another serial number or UUID. | See [Identity pinning](#identity-pinning). |
| "This request replaced an earlier waiting request for the same device. Expected after a reinstall; otherwise another machine may be impersonating it." | The device registered again from the same address while its older request still waited. | Normal after a reinstall. The older request is on the Revoked tab. |
| "Another waiting request from a different address claims the same device (same agent ID, or same serial number and UUID). Expected after a reinstall from another network; otherwise one of them may be impersonating the device. Check both before approving one." | Two requests without an enrollment key state the same device and came from different addresses. Both wait. | Compare address, time and stated values of both. Approve the right one; that revokes the other. |

When a request is approved, older approvals of the **same agent ID** and of the **same machine** (serial number and UUID, both real values) are revoked. With an enrollment key this happens automatically at registration.

## Identity pinning

An approval is given to one machine, not to whoever holds the secret. The approval covers the **serial number and SMBIOS UUID** the agent stated when it was approved. If they were not known at that time, they are pinned from the first inventory.

Each later report is checked against the pinned values. If the payload states a **different serial number or UUID**:

- the payload is **held, not processed**
- the agent goes **back to pending** with the warning "Approved as X, but now reports a different machine"
- the administrators are **notified again**

This stops a copied secret from being used to feed data for another machine. If the change is legitimate, for example a mainboard replacement, approve the request again.

Values are compared after normalization. Placeholders such as "To be filled by O.E.M.", "Default string" or an all-zero or all-F UUID count as "not reported", so two machines with the same placeholders are never treated as the same machine, and approving one does not revoke the other.

A report **without** serial number and UUID (for example a run without root on Linux, where the agent cannot read them) is not a change: the approval stays. But such a report cannot be checked against the approved machine, so it is **not processed** either. The server answers HTTP 422 with the status `identity_missing`, and the agent log says to run it as root or administrator. One matching value is enough: a report with the right UUID and no serial number is processed.

## Limits and housekeeping

| Rule | Value |
| --- | --- |
| Secret length | 32 to 200 characters |
| Pending requests in total | at most 2'000 |
| Pending requests per source address | at most 50 |
| Registration attempts per address | 30 per hour by default (`Ingest:EnrollPerAddressPerHour`) |
| Pending request without contact | removed after 30 days |
| Repeated registration with the same ID and secret | answered with the current state, nothing new is created |
| New registration of a device that already waits | from the same address: replaces the older waiting request. From a different or unknown address: both wait, each with a warning. With an enrollment key: approved, the others are closed |
| Waiting request that a newer request replaced | removed 30 days after it was replaced |

## What happens after a wipe

1. The wipe deletes the agent ID and the secret.
2. The reinstalled agent creates a new ID and secret and registers.
3. Without an enrollment key the request waits for approval, with the warning that another approved agent already reports this serial number and UUID. With an enrollment key it is approved at once.
4. Approval revokes the old agent.
5. Until the new agent delivers its first inventory, the old agent's record stays linked to the device and keeps supplying values. See the [wiped device scenario](../guide/scenarios.md#a-device-was-wiped-and-reinstalled).

## The Approvals page

Path `/agent-approvals`. Tabs **Waiting**, **Approved**, **Rejected**, **Revoked**.

A waiting request shows what the agent states about its machine, any warning, and under "Would write to" what approval would lead to. Actions: **Approve** (optional note, optional "Create the TOPdesk asset in the next sync run"), **Reject**, and on approved agents **Revoke access**. A newer request of the same device replaces the older waiting one when it comes from the same address (Revoked tab, "replaced by a newer request from the same device"). From a different address both stay waiting, each with a warning. A decision on one settles the others.
