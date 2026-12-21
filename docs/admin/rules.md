# Rules

Path `/rules`. Four tabs: **Source priority** (default order, per-field order and mode, staleness timeouts), **Matching** (thresholds, points, time windows, ignore lists, shared MAC addresses), **Inactivity** (thresholds and status lists), **Virtual machines** (which asset a VM is linked to, and how long its placement must be stable). Every number shows its default.

## Source priority

| Setting | Default |
| --- | --- |
| Default source order | vCenter, Azure, Push agent, Intune, CrowdStrike, SentinelOne, Active Directory, Splashtop, Tenable OT Security |
| Per field: mode | "By priority" or "Freshest wins" |
| Per field: own order, or the default order | See [Merging](../guide/merging.md#two-kinds-of-fields) |
| Staleness timeout per source | 14 days, Active Directory 45, Splashtop 30 |
| Hostname written to TOPdesk: DNS suffixes removed | empty. `*` removes any domain. See [Merging](../guide/merging.md#hostname-with-a-domain) |

## Matching

| Label in the UI | Default | Meaning |
| --- | --- | --- |
| Link threshold | 40 | Minimum score for a link by hostname |
| Weak link threshold | 0 | Minimum score for "linked by name only". Only for sources that know a device by name alone (Active Directory without a hardware ID), and only if exactly one device has the hostname. |
| Required lead | 20 | Lead over the second-best asset |
| Same domain and OU | 15 | Both domain and organisational unit are the same |
| Same model, rare | 15 | Upper bound for a model match (rare model) |
| Same model, common | 5 | Lower bound for a model match (very common model) |
| Same hardware | 10 | |
| Same OS build | 5 | |
| Same user | 10 | Compared by account name, so `DOMAIN\jdoe` and `jdoe@example.com` count as the same user |
| Same IP address | 10 | |
| Same network card | 40 | Azure, vCenter and Splashtop: another source of the asset reports the same MAC address |
| Both recently active | 15 | Asset and record both seen within the hand-over window |
| Different model | -15 | |
| Different hardware | -10 | |
| Hand-over window | 7 days | Window for "Both recently active" |
| Maximum gap | 7 days | A longer gap between the asset's last report and the record's first report is a veto |
| IP address window | 1 hour | |
| MAC address stability | 14 days | |
| Ignored serial numbers | empty | Added to the built-in placeholder list |
| Ignored MAC prefixes | empty | Added to the built-in list of virtual adapter vendors |
| Ignored hostnames (patterns) | empty | Regular expressions, added to the built-in list of generic names |
| Ignored IP ranges | empty | CIDR ranges where the same IP proves nothing, for example VPN pools |

> [!NOTE]
> Saving the rules applies them to existing data at the next sync run: every device is merged again, and records without a link or with only a weak link are matched again. Strong links (serial number, hardware ID, MAC address, manual) stay as they are.

## Inactivity

| Label in the UI | Default |
| --- | --- |
| Notebooks and desktops | 60 days |
| Phones and tablets | 45 days |
| Physical servers | 7 days |
| Virtual servers | 30 days |
| Only in TOPdesk | 30 days |
| Unknown device grace period | 3 days |
| Statuses that mean "in use" | `in use`, `in gebrauch`, `active`, `aktiv` |
| Statuses that mean "inactive" | `inactive`, `inaktiv` |
| Statuses that mean "retired" | `archived`, `archiviert`, `retired`, `disposed`, `ausgemustert` |
| Set the status in TOPdesk | off |
| Status for inactive devices | one of the "inactive" statuses |
| Status for devices seen again | one of the "in use" statuses |

With **Set the status in TOPdesk** on, TopFeed keeps the status of hardware assets in line with what the sources show:

- An asset with an "in use" status that the sources show as **inactive** (not seen for longer than the days above, or reported as disabled) gets the status for inactive devices.
- An asset that TopFeed set inactive gets the status for devices seen again as soon as a source reports it as active. A status that someone else set, even an inactive one, is left as it is; the alert "Inactive or retired device still seen" asks about it instead.
- An asset **archived** in TOPdesk that a source has reported within the days above comes out of the archive and gets the status for devices seen again: it is still in use. Being linked is not enough, a source must have reported the device. In dry run this is only planned, like the other status writes.
- Never changed: retired assets that are not archived, assets excluded from sync, devices that no source knows any more ("Only in TOPdesk" stays an alert), and statuses in none of the three lists, for example "in stock".
- Right before the write TopFeed reads the asset again. If its status changed in the meantime, nothing is written.
- A device TopFeed sets inactive raises no "Inactive device" alert. In dry run the change is only planned, and the alert stays.
- An asset someone sets back to in use while the sources still show it as inactive is set to inactive again in the next run. To keep an asset out, use the "Exclude from sync" field.

The writes have their own dry run switch, "Set assets to in use or inactive". To see first which assets would change, put that switch in dry run, then turn the setting on and look at the planned changes on the Changes page.

To keep the asset status as it is and show the activity in a field of its own instead, map the TopFeed value **Activity** to that field on the TOPdesk mapping page. Its value is `Active` or `Inactive`, by the same rule as above; a device no source knows any more is `Inactive`. For a dropdown, name its options Active and Inactive, or add a translation. When a device becomes inactive or active, the field is written in the sync run after the one that noticed it. The two can also be used together.

## Virtual machines

| Label in the UI | Default |
| --- | --- |
| Link virtual machines to | Host |
| Placement stable after | 24 hours |
