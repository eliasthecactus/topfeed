# Dry run and changes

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
| Remove unused software assets | Archives or deletes a software asset no device has any more, takes an archived one out of the archive when a device has it again, and ticks the "Remove when unused" checkbox on software assets TopFeed created before. Only when switched on in the Software catalog. |
| Update software device lists | Writes the "installed on" list of a software asset. |
| Link software assets to devices | Links a software asset to the devices that have it, when a link type is chosen. |
| Link virtual machines to hosts | Creates or removes the asset link between a VM and its host. |
| Update the list of sources on assets | Writes the "sources" grid of a hardware asset, if a grid field is configured. |
| Update the list of installed software on assets | Writes the "installed software" grid of a hardware asset, if a grid field is configured. |
| Update the list of network adapters on assets | Writes the "network" grid of a hardware asset, if a grid field is configured. |
| Update the list of drives on assets | Writes the "drives" grid of a hardware asset, if a grid field is configured. |
| Set assets to in use or inactive | Sets the status of a hardware asset by what the sources show, and takes an archived one that a source still reports out of the archive, if "Set the status in TOPdesk" is on (Rules, Inactivity). |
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
| **Global** | Dry run page (Settings), main switch. On by default. | Nothing leaves TopFeed. |
| **Per kind** | Dry run page (Settings), "Keep in dry run when live" | Go live step by step, for example field updates first, software and e-mails later. |
| **Per integration** | Integrations page, "Dry run" switch (sources only) or the Dry run page, "Sources in dry run" | Hold back every change that is based on data from a new or untrusted source, software assets and device lists included. A software version is held back by the sources that report it now; while nothing reports it any more, by the ones that last did. |

The integration level looks at the **cause** of a write. A field update of a device is caused by every integration that has a record linked to that device, not only by the integration that supplied the changed value.

> [!NOTE]
> **Example**
>
> Global dry run is off. Intune is live, the newly added CrowdStrike integration is in dry run. `NB-1013` has an Intune record and a CrowdStrike record. Its merged `model` differs from TOPdesk. The update is caused by Intune and CrowdStrike. Because one of them is in dry run, the update is recorded as planned and not written. `NB-1020`, which CrowdStrike does not know, is updated for real.

Baseline reports and digests separate alerts by recipient group, delivery channel, dry run state and already delivered channels. A digest that dry run only planned is not planned again that day. When dry run is switched off or changed on the same day, the digest of that day is still sent. If one channel fails, the next attempt skips channels that succeeded.

The header of the admin UI shows a "Dry run" pill while the global switch is on.

## Reviewing automatic writes

Before a live sync writes to TOPdesk, TopFeed calculates the planned changes in a temporary transaction. It rolls back that transaction and checks the [safety thresholds](../install/configuration.md). A large change pauses automatic writes to assets for the run. E-mails and incidents are still sent as configured, and a sync failure alert "Automatic writes to TOPdesk are paused" stays open until the review is approved. The run shows **partial** and the **Dry run** page shows a review summary and pending changes. The preview is skipped in a run that has nothing to merge and no review open. An unexpectedly empty pull also pauses writes and preserves the last good records. If TOPdesk itself returns an empty full inventory after a populated one, or a full read misses a large share of the known assets (`Safety__AbsentPercent`), the read fails and the previous inventory stays in place.

While the review is open, the pending changes show **Paused**; the badge's tooltip and the change's details give the review summary. "Fewer installations" counts the installations that would leave the TOPdesk software lists, against all installations TopFeed lists. Unlinking or removing a source from a device that has most of the software TopFeed knows (early on, when only a few devices send software) can therefore reach the threshold (`Safety__RemovalPercent`, 50 % by default) and needs an approval.

1. Check the summary, affected devices and sources. Check for source errors and unexpected mapping changes before approving.
2. An administrator can select **Approve once** on the Changes page or on Home while global dry run is off. The approval lasts one hour and covers one sync. Run a manual sync to use it immediately.
3. The sources are read again before the approved run, so its plan is rarely the exact one you saw. The approval holds while the plan is not larger than the reviewed one (serial replacements, creations and removed installations) and the setup is the same (TOPdesk target, mapping, dry run switches, empty sources). A larger plan or a changed setup requires a new review. The per-source and per-kind dry run switches still apply. The global switch stays as configured throughout the review. An approval given while a sync run is calculating its preview is kept: that run writes nothing, and the next run decides on the approved review.
4. If the review names an empty source and that source really has no records any more, approving accepts its empty result. The planned figures do not show this loss, because the records are still stored while the empty result is refused. The review summary therefore states for each empty source how many records it has and how many devices they are linked to. After the approval the records are removed two runs later (deletion guard), with what the devices have from them. In global dry run the second empty pull in a row is accepted without a review.

A large drop observed during global dry run also requires review on the first live preview. The guard covers automated syncs. Explicit one-off actions such as creating an asset from the Devices page still use their own confirmation and dry run checks.

## What you see

The **Changes** page (Operations) has two tabs. It shows what TopFeed changes in TOPdesk, in dry run and live alike; the switches are on the **Dry run** page under Settings.

### Pending changes

The current list of what TopFeed would change in TOPdesk: the difference between TopFeed's data and TOPdesk, as of the last sync run. It is a state, not a log: each change appears once, however many runs looked at it.

- Every sync run replaces the entries of what it looked at (the devices it merged, all software assets, the asset creations after agent approvals) with their current difference. A change that is no longer needed leaves the list, for example because someone entered the value in TOPdesk by hand. With incremental reads enabled, run a manual sync to force a full refresh.
- A change stays on the list while dry run holds it back or while its write fails. The status says why: **Dry run**, **Kept in dry run** (its kind), **Source in dry run** (with the source), **Failed, tried again** (with the error) or **Next sync run** (nothing holds it back any more).
- When you go live, or release a kind or a source, the next sync run writes what is pending. It does not wait for the daily re-merge.
- E-mails and incidents are events, not changes to TOPdesk. They are not on this list; see History.

In dry run the list shows everything TopFeed would do after going live. Live, it is usually short: the kinds and sources still kept in dry run, and writes that failed. Each entry opens a before and after comparison and the list can be exported as CSV. The dashboard and the device page (History tab) show the pending changes too.

### History

What each sync run did, kept for 90 days (`Safety__HistoryDays`, see [Configuration](../install/configuration.md)). One entry per action and run:

| State | Meaning |
| --- | --- |
| Planned | Held back by dry run. |
| Executed | Written successfully. |
| Failed | The write was attempted and failed, or could not be attempted (for example an empty recipient group). |

Filter by run, kind, state and text, open a before and after comparison, and export as CSV. Planned e-mails and incidents appear here.

**Lists** (installed software, devices of a software asset, sources, network adapters, drives, local accounts): an executed change shows only the rows that differ, with what TOPdesk had before and has now. "(not in the list)" on one side means that the row was added or removed. A product that another source reports now is one row, with the source before and after. The last-seen date does not count. A long change is cut after about 4'000 characters, and its last row says how many more there are. TopFeed reads the list in TOPdesk only when it writes it: a planned or failed change therefore shows the whole new list, and "(not read)" as before. Changes written by versions up to 0.27.0 show "(none)" as before, whatever was in TOPdesk.

## What dry run changes inside TopFeed

- The "last written value" of a field is only stored after a real write. In dry run the field update therefore stays on the pending list, and the History tab records it again in every run in which the device is merged, until you go live or the difference disappears.
- An asset creation requested with an agent approval stays on the pending list and is created in the first sync run that may write it. An asset creation from the Devices page is done at once, or recorded as planned in dry run; request it again after going live.
- The stored state of a software device list is only updated when the list was really written.
- E-mails are not sent. The baseline report and immediate notifications are planned again in every run, because they are only marked as sent after a real send. See [Status and known limitations](../status.md#behaviour-you-might-not-expect).

The one exception is the **test e-mail** on the Notifications page. It is sent regardless of dry run.

## Going live

A sensible order:

1. Run with global dry run on until matching is clean: no unexpected candidates, conflicts or unknown devices.
2. Read the planned field updates. Sort out wrong mappings and wrong source priorities.
3. Mark all kinds except "Update asset fields in TOPdesk" as "Keep in dry run when live". Do this while the global dry run is still on: the switches can be set beforehand and apply from the first live run, so nothing goes live in between. The confirmation in the next step lists what stays in dry run.
4. Switch the global dry run off. The UI asks for confirmation ("Go live").
5. The next sync run writes the pending changes that are no longer held back. Watch the Pending changes and Sync runs pages, then release further kinds one by one.

Switching an integration from dry run to live also asks for confirmation.

> [!WARNING]
> Before going live, take a TOPdesk export or backup of the asset fields you mapped. TopFeed keeps a field history of its own values, but it cannot restore what was in TOPdesk before the first write, except for the "before" value stored with each executed action.

## The Changes page

Path `/changes`. What TopFeed changes in TOPdesk, in dry run and live.

- A banner says whether TopFeed writes (live, dry run, writes paused, approved), with a link to the dry run settings.
- **Writes paused for review**: the review summary and, for admins, **Approve once** (also on Home).
- **Pending changes** tab: what TopFeed would change in TOPdesk now, one entry per change, with why it is still pending, filters, a before and after view and **Export CSV**.
- **History** tab: the planned, executed and failed actions per sync run, with filters, a before and after view and **Export CSV**. It opens with the newest sync run; runs that planned nothing are listed as "no changes".

## The Dry run page

Path `/dry-run`, under Settings.

- The global switch. Turning it off asks for confirmation with a "Go live" button.
- "Keep in dry run when live": one switch per kind of change.
- The sources and whether each is in dry run.

See [Dry run](#dry-run-and-changes).

## Defaults

Edited on the **Dry run** page and, per integration, on the Integrations page.

| Setting | Default |
| --- | --- |
| Global dry run | On |
| Kinds kept in dry run when live | None |
| Integration dry run | On for every new integration |
