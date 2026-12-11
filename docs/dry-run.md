# Dry run

Dry run is the safety switch of TopFeed. In dry run every outgoing change is **recorded and shown, not executed**. A new installation starts with dry run on.

Reading is never affected. TOPdesk and all sources are read in dry run exactly as in live operation, and matching, merging and alerts work on real data. Only the writes are held back.

## What counts as a write

Every outgoing action has a kind:

| Kind (name in the UI) | What it does when live |
| --- | --- |
| Update asset fields in TOPdesk | Writes merged field values to a hardware asset. |
| Create hardware assets (manual) | Creates an asset that an admin requested, from an unknown device or an agent approval. TopFeed never creates hardware assets on its own. |
| Create software assets | Creates a software asset for a product and version. |
| Change software asset status | Sets a software asset to the unused status, or back. |
| Update software device lists | Writes the "installed on" list of a software asset. |
| Link virtual machines to hosts | Creates or removes the asset link between a VM and its host. |
| Update the list of sources on assets | Writes the "sources" grid of a hardware asset, if a grid field is configured. |
| Create TOPdesk incidents | Sends an alert as an incident. |
| Send e-mails | Sends alert e-mails, digests and the baseline report. |

## Three levels

A write is dry if **any** of the three levels says so.

```mermaid
flowchart TD
    W["Planned write of kind K,<br/>caused by integrations A and B"] --> G{"Global dry run on?"}
    G -->|"yes"| DRY["Dry: recorded as planned"]
    G -->|"no"| K{"Kind K kept in dry run?"}
    K -->|"yes"| DRY
    K -->|"no"| I{"A or B in dry run?"}
    I -->|"yes"| DRY
    I -->|"no"| LIVE["Live: executed,<br/>recorded as executed or failed"]
```

| Level | Where | Use |
| --- | --- | --- |
| **Global** | Dry run page, main switch. On by default. | Nothing leaves TopFeed. |
| **Per kind** | Dry run page, "Keep in dry run when live" | Go live step by step, for example field updates first, software and e-mails later. |
| **Per integration** | Integrations page, "Dry run" switch (sources only) or the Dry run page, "Sources in dry run" | Hold back every change that is based on data from a new or untrusted source, software assets and device lists included. |

The integration level looks at the **cause** of a write. A field update of a device is caused by every integration that has a record linked to that device, not only by the integration that supplied the changed value.

!!! example
    Global dry run is off. Intune is live, the newly added CrowdStrike integration is in dry run. `NB-1013` has an Intune record and a CrowdStrike record. Its merged `model` differs from TOPdesk. The update is caused by Intune and CrowdStrike. Because one of them is in dry run, the update is recorded as planned and not written. `NB-1020`, which CrowdStrike does not know, is updated for real.

The header of the admin UI shows a "Dry run" pill while the global switch is on.

## What you see

The **Dry run** page lists every action with its state:

| State | Meaning |
| --- | --- |
| Planned | Held back by dry run. |
| Executed | Written successfully. |
| Failed | The write was attempted and failed, or could not be attempted (for example an empty recipient group). |

For each action you can open a before and after comparison, filter by kind, state and integration, and export the list as CSV. The dashboard shows the number of planned changes.

## What dry run changes inside TopFeed

- The "last written value" of a field is only stored after a real write. In dry run TopFeed therefore keeps planning the same field update in every run in which the device is merged, until you go live or the difference disappears.
- A requested asset creation (unknown device or agent approval) stays planned and is tried again after one day.
- The stored state of a software device list is only updated when the list was really written.
- E-mails are not sent. The baseline report and immediate notifications are planned again in every run, because they are only marked as sent after a real send. See [Status and known limitations](status.md#behaviour-you-might-not-expect).

The one exception is the **test e-mail** on the Notifications page. It is sent regardless of dry run.

## Going live

A sensible order:

1. Run with global dry run on until matching is clean: no unexpected candidates, conflicts or unknown devices.
2. Read the planned field updates. Sort out wrong mappings and wrong source priorities.
3. Mark all kinds except "Update asset fields in TOPdesk" as "Keep in dry run when live". Do this while the global dry run is still on: the switches can be set beforehand and apply from the first live run, so nothing goes live in between. The confirmation in the next step lists what stays in dry run.
4. Switch the global dry run off. The UI asks for confirmation ("Go live").
5. Watch the next runs on the Dry run and Sync runs pages, then release further kinds one by one.

Switching an integration from dry run to live also asks for confirmation.

!!! warning
    Before going live, take a TOPdesk export or backup of the asset fields you mapped. TopFeed keeps a field history of its own values, but it cannot restore what was in TOPdesk before the first write, except for the "before" value stored with each executed action.
