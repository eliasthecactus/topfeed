# FAQ and scenarios

Worked examples for situations that come up in practice. The first three scenarios describe behaviour that was checked against the code and its tests. All device names and values are examples.

## Scenarios

### Which value wins when sources disagree?

**Situation.** `NB-1013` is linked to four records. Today is 05.11.2026.

| Source | Last seen | `model` | `os_build` | `hostname` |
| --- | --- | --- | --- | --- |
| Push agent | 10.10.2026 | ThinkPad T14 Gen 4 | 26100.1742 | NB-1013 |
| Intune | 05.11.2026 | 21HD | 26100.2033 | NB-1013 |
| CrowdStrike | 04.11.2026 | ThinkPad T14 Gen 4 | 26100.2033 | nb-1013 |
| Active Directory | 01.10.2026 | (none) | (none) | NB-1013 |

**Step 1: one record per source.** Each source has one record here. If Intune had two objects for this laptop, only the fresher one would count and the other would be superseded.

**Step 2: which sources are stale?** The freshest record of any source is Intune's (05.11.2026).

| Source | Behind the freshest | Timeout | Stale |
| --- | --- | --- | --- |
| Push agent | 26 days | 14 | Yes |
| Intune | 0 days | 14 | No |
| CrowdStrike | 1 day | 14 | No |
| Active Directory | 35 days | 45 | No |

**Step 3: pick per field.**

| Field | Kind | Order | Result | Reason shown |
| --- | --- | --- | --- | --- |
| `model` | Priority | Push agent, vCenter, Intune, CrowdStrike | `21HD` from Intune | fallback (Push agent stale) |
| `os_build` | Freshest wins | newest non-stale source | `26100.2033` from Intune | freshest |
| `hostname` | Priority | Active Directory, Intune, Push agent, vCenter, CrowdStrike | `NB-1013` from Active Directory | priority |

The agent stopped reporting 26 days ago while other sources kept seeing the device. Its values are no longer trusted, and `model` falls back to Intune, although the agent's value looks better to a human. That is the price of not trusting old data. Fix the agent and the value returns.

**What if all sources are stale?** That cannot happen in the strict sense, because the freshest source is never stale against itself. But for a single field, all sources that could supply it can be stale. Example: only the push agent and vCenter can supply `server_role`. If both are stale, the field keeps its previous value with the reason "frozen (all sources stale)".

**What if the device is simply switched off?** All sources stop at about the same time. None is far behind the freshest, so none is stale and nothing changes. After 60 days the "Inactive device" alert is raised.

### A device was wiped and reinstalled

**Situation.** `NB-1042` (serial `PF3XYZ99`) is wiped on 02.11.2026 and set up again with the same name. Sources before the wipe: push agent, Intune, CrowdStrike.

```mermaid
sequenceDiagram
    participant D as NB-1042
    participant AM as TopFeed
    participant U as Admin
    Note over D: 02.11. wipe and reinstall
    D->>AM: New Intune object and new Falcon sensor ID appear (pulled)
    Note over AM: Both match the same asset by serial.<br/>Old Intune and CrowdStrike records become superseded.
    D->>AM: New agent registers (new ID, new secret)
    AM->>U: Request with warning: another approved agent<br/>already reports this serial number and UUID
    Note over AM: Old agent record still linked.<br/>It keeps supplying agent-priority fields and software.
    U->>AM: Approve
    Note over AM: Old agent is revoked
    D->>AM: New agent delivers its first inventory
    Note over AM: New agent record matches by serial.<br/>Old agent record becomes superseded.
```

**Intune and CrowdStrike.** After the reinstall, Intune has a new managed device object and CrowdStrike a new agent ID. Both carry the same serial number, so both match the **same TOPdesk asset** in the serial step. Now there are two Intune records and two CrowdStrike records on the device. Per integration, the record with the **most recent activity wins** and the older one is **superseded**: it is ignored for values, for the last-seen date and for alerts. No conflict is raised and nobody has to act.

**Push agent.** The wipe deleted the agent ID and the secret. The reinstalled agent registers as a **new agent**:

- without an enrollment key it **waits for approval again**
- with an enrollment key it is approved at once

The request is flagged: "Another approved agent already reports this serial number and UUID. Expected after a wipe or reinstall of the device (approving replaces the old agent); otherwise another machine may be impersonating it." Approving **revokes the old agent**.

**The time in between.** Until the new agent delivers its first inventory, the **old** agent record stays linked and is the only push agent record of the device:

| Field group | Behaviour until the new agent reports |
| --- | --- |
| Fields where the push agent ranks first (`model`, `manufacturer`, and fields on the default order such as CPU and RAM) | Still come from the old agent record, for up to 14 days. Then the old record is stale against the fresh Intune and CrowdStrike records and the fields fall back to the next source. |
| Software list | The old agent's software list is kept for up to 14 days if another source (Intune or CrowdStrike with software enabled) also reports software for the device. After that the old record is stale for software and titles that only it listed start to age out. Without another software source the list stays until the new agent reports. |
| `hostname` | Switches to Intune or Active Directory at once, because they rank before the agent for this field. |
| `primary_user` | Switches to Intune at once, same reason. |
| Freshest-wins fields (`ip_address`, `last_logged_on_user`, `os_version`, `os_build`, `bitlocker`, `is_encrypted`) | Switch to the newest source at once, which is now Intune or CrowdStrike. |

Once the new agent reports, its record matches by serial, becomes the current push agent record, and the old one is superseded.

**What you should do.** Approve the new agent promptly, or roll out with an enrollment key. Nothing else.

### Why is this software still listed, and when does it go away?

**Situation.** `NB-1013` reports software through the push agent and Intune.

**Case A: the two sources disagree about the version.** The agent reported "Contoso Reader 24.2" on 05.11.2026 at 08:00, Intune reported "Contoso Reader 24.1" on 04.11.2026. There is no source priority for software. The **newest report wins**: version 24.2. Only if both reports had the same time would the tie order decide (push agent, CrowdStrike, Intune, vCenter).

This only works if both sources mean the same product, which is the case when the product keys match (same MSI upgrade code, same package family name) or the cleaned name and publisher do. If Intune reports the publisher as "Contoso" and the agent as "Contoso Software Ltd." and there is no upgrade code, they are two products, and both appear in the list. Add a publisher name rule on the Software catalog page to unify them.

**Case B: one source no longer lists it.** Intune's app list no longer contains "Contoso VPN", the agent still lists it. The product stays. A source cannot say "not installed", so a missing entry in one list proves nothing.

**Case C: no source lists it any more.** The user uninstalls "Contoso VPN" on 01.11.2026 and all sources drop it. It stays on the device until it has been missing in at least **two merges** and for at least **7 days**. With the daily re-merge that means removal on or shortly after 08.11.2026.

**Case D: upgrade.** The agent reports "7-Zip 24.08" where it reported "7-Zip 23.01" before. Another version of the same product is present, so 23.01 is removed **at once**.

**Case E: the agent stops reporting.** What happens depends on whether another source reports software for this device.

- Intune does **not** read software: the agent's record is the only one with software data, so it is never stale for software. Its list is kept until the agent reports again.
- Intune **does** read software and keeps syncing: after 14 days the agent's record is stale against Intune's. Products that only the agent listed are now listed by no non-stale source. They are removed after two merges and 7 days, as in case C.

### An agent suddenly reports a different machine

**Situation.** The agent approved for `NB-1013` (serial `PF3ABC12`) sends an inventory with serial `PF3QQQ77`.

The approval covers the serial number and SMBIOS UUID from the time of approval. The payload is **held, not processed**. The agent goes back to **pending** with the warning "Approved as NB-1013, but now reports a different machine", and the administrators are notified again.

Possible causes: the disk or the installation was moved to other hardware, the mainboard was replaced, or someone copied the agent's files to another computer. Check which it is, then approve or reject on the Agent approvals page.

### A new source floods the alerts page

**Situation.** You enable CrowdStrike and the first run finds 180 devices that TOPdesk does not know.

- If this is the first time the alert type is evaluated, all findings are **baseline**: shown in the UI, sent once as a baseline report, not as single notifications.
- If the type was evaluated before, the **circuit breaker** steps in: more new alerts than 25 or 1 % of the fleet in one run are held back for a day and one "Too many alerts at once" alert goes to the administrators.

Either way, nobody gets 180 e-mails.

### Two assets have the same serial number

A record with that serial cannot be linked by serial alone. If the manufacturer singles out one asset, that one is taken. Otherwise a conflict "serial belongs to more than one device" is opened and a "Matching conflict" alert is raised. Fix the duplicate in TOPdesk, or decide on the Candidates and conflicts page. If the serial is a meaningless placeholder, use "Ignore this serial number".

## Questions

### Does TopFeed create assets in TOPdesk on its own?

Not hardware assets. A device that is not in TOPdesk becomes an unknown device, and an admin decides: link it to an existing asset or create one. Software assets are created automatically for tracked products, once that kind of change is live.

### Does TopFeed delete or archive anything in TOPdesk?

Hardware assets: never. With "Set the status in TOPdesk" on, an archived hardware asset that a source still reports comes out of the archive (see [Inactivity](configuration.md)). Software assets: only if you switch it on; an archived software asset that a device has again comes out of the archive, whoever archived it. By default a software asset that no device has any more only gets the "unused" status, at once. Under Software catalog, Names and settings, "Remove from TOPdesk" can archive or delete it after a number of days, by default only assets whose checkbox "Remove when unused" is ticked. See [Software no device has any more](software.md#software-no-device-has-any-more).

### Someone set a device to inactive, but it is still running. What happens?

TopFeed does not change the status back. As soon as a source reports the device after the status change, the alert "Inactive or retired device still seen" is raised and names the sources and dates. It closes by itself when the status is set back to in use, or when no source has seen the device for 7 days. See [Status in TOPdesk and what the sources show](alerts.md#status-in-topdesk-and-what-the-sources-show).

### When is a device inactive and when is it retired?

**Inactive**: the device is still in at least one source, but there is no fresh data. **Retired**: the device is in no source. TopFeed raises an alert when the TOPdesk status says something else, for example "in use" for a device no source knows, or "retired" for a device that Active Directory still lists.

### How do I keep TopFeed away from one asset?

Set the "exclude from sync" field on the asset in TOPdesk. TopFeed then never writes to it and raises no alerts for it. To silence alerts only for a while, set the "mute alerts until" date.

### Someone corrected a field in TOPdesk. Will TopFeed overwrite it?

Not by default. Fields are set to "Respect manual edits": if the value in TOPdesk differs from what TopFeed last wrote, TopFeed leaves it. Switch the field to "TopFeed always wins" if the sources should be authoritative. See [protection of manual changes](merging.md#protection-of-manual-changes).

### Why is a record only "linked by name only"?

It comes from Active Directory, which knows a device only by name, and nothing harder has confirmed it yet. Such a record only fills fields that no other source has. It becomes a full link when a push agent or Intune reports the matching directory ID. See [strong and weak links](sources.md#strong-and-weak-links).

### Why was a record not linked although the hostname matches?

Hostname is the last step and needs supporting evidence. Open the machine on the Devices page (tab Needs a decision): it lists the points and any veto, for example a different serial number on the asset. See [Matching](matching.md#step-3-hostname-with-evidence).

### A source is down. What happens to my data?

Nothing is deleted and no values change because of the outage. The source's records are frozen and not treated as stale. After three failed reads a "Sync failure" alert is raised. See [source outage](merging.md#source-outage).

### I changed a rule. When does it take effect?

Settings are read at the start of each run. Changes that only matter over time, such as timeouts, show their full effect with the next daily re-merge of all devices at the latest.

### Do agents need an API key?

No. Each agent authenticates with its own ID and secret. An enrollment key is optional and only skips the manual approval at registration.

### How do I trigger a run?

"Run sync now" on the dashboard, or "Sync now" on one integration. In Development also with `curl -X POST -H "X-Requested-With: curl" http://localhost:5080/api/v1/admin/run`.

### I forgot the administrator password

Start TopFeed once with `LocalAdmin__Reset=true`. The local administrator is removed and the setup form opens again for 5 minutes. Choose the new password, then remove the setting and restart. If you leave it in place, every start removes the account again. Nothing else is lost.

### The setup page says the time has passed

The administrator password can only be chosen in the first 5 minutes after TopFeed starts. Restart the container (`docker restart topfeed`) and open the page again. This is deliberate: an installation nobody set up cannot be claimed later.

### The browser warns about the certificate

A fresh installation uses a self-signed certificate. That is expected. On the **Certificates** page, create a signing request and have it signed by your certificate authority, or upload an existing certificate. See [Deployment](deployment.md#certificates). Push agents refuse a self-signed certificate, so do this before the rollout. For a test they can skip the check, see [Push agent](agent.md#untrusted-server-certificate).

### The Active Directory test fails

The message names the cause. The usual ones:

- **Port 389 does not speak LDAPS**: LDAPS uses port 636. For port 389 choose StartTLS, or no encryption.
- **Issued by an authority TopFeed does not trust**: upload your company root CA under Certificates, see below.
- **Issued to other names**: enter the domain controller's DNS name, not its IP address or short name.
- **Only accepts encrypted sign-ins**: the domain controller requires LDAP signing, so unencrypted LDAP is refused. Use LDAPS or StartTLS.
- **User name or password is wrong, account locked out, disabled or expired**: Active Directory reports the reason, and TopFeed shows it.

### A connection test fails with a certificate error

The system TopFeed connects to (TOPdesk, vCenter, a domain controller, the mail server under Notifications) probably uses a certificate from your company certificate authority, or a proxy inspects TLS. A container does not know that authority. Upload its root certificate on the **Certificates** page under "Trusted certificate authorities" and test again. If the error is about the name, the address in the integration does not match the names in that system's certificate. An uploaded authority does not change that.

### Do I need a reverse proxy?

No. The application serves HTTPS itself. A reverse proxy is optional, see [Deployment](deployment.md#reverse-proxy-optional).

### Why do the same planned changes appear again in every run?

On the History tab of the Changes page: in dry run nothing is written, so the difference to TOPdesk remains and is planned again whenever the device is merged. The same holds for planned e-mails. The Pending changes tab lists each change once, as the current state. See [Dry run](dry-run.md#what-you-see).

### How do I start again from scratch?

On the **Reset** page under System. "Reset the data" forgets the devices, links, software and alerts and keeps the settings; "Reset everything" also clears the settings. See [Reset](ui.md#reset). You need not delete the data folder. Nothing is deleted in TOPdesk, and assets that exist there are found again instead of created twice.

### How do I move to another TOPdesk?

Do not just replace the integration: TopFeed would look for the assets of the old TOPdesk in the new one. Instead:

1. Take a backup.
2. On the **Reset** page, tick "TOPdesk connection and mapping" and reset the data.
3. Add the new TOPdesk under Integrations and set up the TOPdesk mapping.
4. Check the statuses under Rules and the incident settings under Notifications: they name values of the old TOPdesk.
5. Switch the integrations on, start a sync in dry run, look at the Changes page, then go live.

Removing the integration and adding the same TOPdesk again needs no reset: TopFeed finds everything as before.

### Can I run two instances for availability?

No. Run exactly one application container per database.
