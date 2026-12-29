# Questions and answers

Short answers. Longer examples are under [Worked scenarios](./scenarios.md), problems with installing and connecting under [Troubleshooting](../install/troubleshooting.md).

## Does TopFeed create assets in TOPdesk on its own?

Not hardware assets. A device that is not in TOPdesk becomes an unknown device, and an admin decides: link it to an existing asset or create one. Software assets are created automatically for tracked products, once that kind of change is live.

## Does TopFeed delete or archive anything in TOPdesk?

Hardware assets: never. With "Set the status in TOPdesk" on, an archived hardware asset that a source still reports comes out of the archive (see [Inactivity](../install/configuration.md)). Software assets: only if you switch it on; an archived software asset that a device has again comes out of the archive, whoever archived it. By default a software asset that no device has any more only gets the "unused" status, at once. Under Software catalog, Names and settings, "Remove from TOPdesk" can archive or delete it after a number of days, by default only assets whose checkbox "Remove when unused" is ticked. See [Software no device has any more](./software.md#software-no-device-has-any-more).

## Someone set a device to inactive, but it is still running. What happens?

TopFeed does not change the status back. As soon as a source reports the device after the status change, the alert "Inactive or retired device still seen" is raised and names the sources and dates. It closes by itself when the status is set back to in use, or when no source has seen the device for 7 days. See [Status in TOPdesk and what the sources show](./alerts.md#status-in-topdesk-and-what-the-sources-show).

## When is a device inactive and when is it retired?

**Inactive**: the device is still in at least one source, but there is no fresh data. **Retired**: the device is in no source. TopFeed raises an alert when the TOPdesk status says something else, for example "in use" for a device no source knows, or "retired" for a device that Active Directory still lists.

## How do I keep TopFeed away from one asset?

Set the "exclude from sync" field on the asset in TOPdesk. TopFeed then never writes to it and raises no alerts for it. To silence alerts only for a while, set the "mute alerts until" date.

## Someone corrected a field in TOPdesk. Will TopFeed overwrite it?

Not by default. Fields are set to "Respect manual edits": if the value in TOPdesk differs from what TopFeed last wrote, TopFeed leaves it, until someone clears the field in TOPdesk. Switch the field to "TopFeed always wins" if the sources should be authoritative. See [protection of manual changes](./merging.md#protection-of-manual-changes).

## Why is a record only "linked by name only"?

It comes from Active Directory, which knows a device only by name, and nothing harder has confirmed it yet. Such a record only fills fields that no other source has. It becomes a full link when a push agent or Intune reports the matching directory ID. See [strong and weak links](../sources/overview.md#strong-and-weak-links).

## Why was a record not linked although the hostname matches?

Hostname is the last step and needs supporting evidence. Open the machine on the Devices page (tab Needs a decision): it lists the points and any veto, for example a different serial number on the asset. See [Matching](./matching.md#step-3-hostname-with-evidence).

## A source is down. What happens to my data?

Nothing is deleted and no values change because of the outage. The source's records are frozen and not treated as stale. After three failed reads a "Sync failure" alert is raised. See [source outage](./merging.md#source-outage).

## I changed a rule. When does it take effect?

Settings are read at the start of each run. Changes that only matter over time, such as timeouts, show their full effect with the next daily re-merge of all devices at the latest.

## Do agents need an API key?

No. Each agent authenticates with its own ID and secret. An enrollment key is optional and only skips the manual approval at registration.

## How do I trigger a run?

"Run sync now" on the dashboard, or "Sync now" on one integration. In Development also with `curl -X POST -H "X-Requested-With: curl" http://localhost:5080/api/v1/admin/run`.

## Why do the same planned changes appear again in every run?

On the History tab of the Changes page: in dry run nothing is written, so the difference to TOPdesk remains and is planned again whenever the device is merged. The same holds for planned e-mails. The Pending changes tab lists each change once, as the current state. See [Dry run](./dry-run.md#what-you-see).
