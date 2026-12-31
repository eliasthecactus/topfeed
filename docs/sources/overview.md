# Sources at a glance

A source is an integration that delivers records. This page describes each source: what is read, which identifiers it provides, how often it is read, what counts as "disabled" and how its records may be linked.

> [!WARNING]
> **Not every source has met a real system**
>
> Intune, Active Directory, CrowdStrike, vCenter, a Splashtop On-Prem gateway and the push agent have been used in one real environment. SentinelOne, Tenable OT Security, Azure, the Splashtop cloud and the Lenovo warranty lookup were only tested with sample data. See [Status and known limitations](../status.md#used-with-real-systems).

## Comparison

| Source | Direction | Hardware identifiers | Can form an unknown device | Supplies field values | Counts for "last seen" | Link by name only |
| --- | --- | --- | --- | --- | --- | --- |
| Push agent | Push | Yes | Yes | Yes | Yes | No |
| Intune | Pull | Yes | Yes | Yes | Yes | No |
| CrowdStrike Falcon | Pull | Yes | Yes | Yes | Yes | No |
| vCenter | Pull | Yes | Yes | Yes | Yes | No |
| Azure | Pull | Yes | Yes | Yes | Yes | No |
| SentinelOne | Pull | Yes | Yes | Yes | Yes | No |
| Tenable OT Security | Pull | Serial number, where it could read one | Yes | Yes | Yes | No, confirmed by hand |
| Active Directory | Pull | No | Yes | Yes | Yes | Yes |
| Splashtop | Pull | Serial number, if the gateway sends it | Yes | Yes | Yes | No, confirmed by hand |

[Lenovo warranty](./lenovo.md) is not in this table: it reports no devices, it only adds the warranty to those of the sources.

A source in a network that TopFeed does not reach, for example the OT network, is read by an [integration proxy](../admin/integration-proxies.md) there.

What the columns mean:

- **Hardware identifiers**: the source reports a serial number, SMBIOS UUID or MAC addresses. Active Directory knows a device only by name and by its own object ID, and so does Splashtop without the gateway's inventory.
- **Can form an unknown device**: every source does. A record without a TOPdesk asset appears on the Devices page (tab Not in TOPdesk). Active Directory and Splashtop records without a serial number join the group of a hardware record with the same hostname; two hardware records are never grouped by name alone.
- **Supplies field values**: the source takes part in [merging](../guide/merging.md).
- **Counts for "last seen"**: the source's last-seen date feeds the device's last-seen date.
- **Link by name only**: see [Strong and weak links](#strong-and-weak-links).

## Strong and weak links

A **strong** link is backed by a device ID, a serial number, a stable MAC address or a hostname with enough supporting evidence. Records with a strong link take part in merging, activity and alerts.

A **weak** link ("Linked by name only") is granted only to Active Directory, which often cannot offer anything better than a name. If the hostname of such a record matches exactly one active asset and nothing contradicts it, the record is attached weakly. A weak link:

- shows the record on the device page
- lets the source's "disabled" signal and last-seen date be used by alert rules that look at that source
- fills only fields that no strongly linked source has, for example the OU path of an asset that only Active Directory reports, or that no other source reports the OU for. It never overrides a strongly linked source, never supplies the hostname, and such values are not used as matching evidence.
- does **not** count for the device's last-seen date
- does not take part in the superseded logic

Once the record gains real evidence (for example the push agent reports the Active Directory object GUID of the same computer account), the link becomes strong through the device ID step.

## How often sources are read

Each integration has an interval in minutes (minimum 5, maximum 10'080). The demo setup uses:

| Integration ID | Type | Interval (minutes) |
| --- | --- | --- |
| `topdesk` | TOPdesk | every sync run (15) |
| `push-agent` | Push agent | every sync run (data arrives by push) |
| `ad` | Active Directory | 240 |
| `intune` | Intune | 60 |
| `crowdstrike` | CrowdStrike | 60 |
| `splashtop` | Splashtop | 240 |
| `vcenter-1` | vCenter | 60 |
| `azure` | Azure | 60 |
| `sentinelone` | SentinelOne | 60 |
| `tenable-ot` | Tenable OT Security | 240 |
| `lenovo` | Lenovo warranty | every sync run (only devices that are due) |

You can add several integrations of the same type, for example a second vCenter with the ID `vcenter-2`.

## Outage

A pull integration counts as **in outage** when it is enabled and its last successful read is older than twice its interval (or twice the scheduler interval, if that is longer), or when it has never succeeded. The outage applies to that integration only: with two vCenters, one failing does not freeze the records of the other. During an outage:

- the integration's records keep their values and are not treated as stale (see [outage freeze](../guide/merging.md#source-outage))
- nothing is deleted
- after three failed reads in a row a "Sync failure" alert is raised

The push agent integration is never in outage as a whole. A single silent agent simply ages.

## Demo data

Every integration has a "Demo data" switch. With it on, the integration does not contact the real system and delivers a generated fleet instead: 120 clients named `nb-1000` and up or `pc-1000` and up, 6 mobile devices, 3 ESXi hosts `esx-01` to `esx-03`, 19 virtual machines and one bare-metal server. The fleet contains deliberate problem cases: an unknown device, a device with a dummy serial number, a retired device that is still active, an asset that exists only in TOPdesk, a device that has been inactive for 95 days, two assets with the same serial number, a personal phone, an unknown VM and a VM without VMware Tools, which has no hostname.

In the Production environment you cannot switch demo data on for an integration. You can only switch it off.
