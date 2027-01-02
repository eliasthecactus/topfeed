# Lists on the asset (data grids)

TopFeed can write lists into data grid fields of an asset: its sources, software, network adapters, drives and local accounts, and on a software asset the devices that have it. Each grid is off until you choose a field for it under [Special fields](./special-fields.md).

## How TopFeed writes a grid

In TOPdesk each row of a data grid is a small asset of its own, and the asset lists the IDs of its rows. TopFeed reads the rows and columns of the grid, keeps the rows that are still right, updates a row whose key is the same but whose other values changed (a network adapter with a new IP address, say), deletes the rows no longer wanted, creates the new ones and then saves the list of rows on the asset, as the asset card does. A grid that is already right is only read. Should TOPdesk refuse to update a row, TopFeed replaces it instead. The first write of a grid creates all its rows, so it takes one request per row; after that only changes are written. Columns are found by their ID, else by their name: TOPdesk gives a column named "name" the ID `name-1`, and that works. Columns TopFeed does not know stay empty, values longer than the column are cut. In the Special fields list, choose the grid itself (its ID starts with `@gridwidgetfield_`); its title works too.

## The sources grid

The **Sources** grid lists the systems a device is in, one row per linked record. It is off until you choose a grid field. Create a data grid field on your hardware templates with these column IDs (or names):

| Column ID | Content |
| --- | --- |
| `source` | Push agent, Intune, CrowdStrike Falcon, SentinelOne, vCenter, Azure, Active Directory, Splashtop or Tenable OT Security |
| `integration` | Name of the integration in TopFeed |
| `record_id` | ID of the record in that system |
| `name` | Name of the device as that system reports it |
| `link` | `by identifier` or `by name` (a link by name only) |
| `since` | Date TopFeed first received the record |
| `details` | Active Directory: domain and OU. vCenter: VM name, host and cluster. Azure: VM name, subscription, resource group and region. Intune: join type and management state. Also a disable reason, if any. |
| `url` | Intune: the device page. CrowdStrike: the host page of the console for your API region. vCenter: the vSphere client. Azure: the VM in the Azure portal. SentinelOne and Tenable OT Security: the console. Empty for the others. |

The grid is written only when its rows change. The last-seen date is left out on purpose, because it would cause one write per device per day. The grid has its own dry run switch, "Update the list of sources on assets". For assets that are archived or excluded from sync, nothing is written.

## The installed software grid

The **Installed software** grid lists the software of a device on its asset, as the device page in TopFeed shows it: one row per title and version, sorted by name, without the excluded titles. It is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `product` | Product name, as in the software catalog |
| `version` | Version, with the version detail of the product |
| `publisher` | Publisher |
| `source` | Source of the version: Push agent, Intune, CrowdStrike Falcon, SentinelOne or vCenter |
| `status` | `Installed`, or `Not reported since 2026-11-03` while the newest reports no longer list the software and it waits to be removed (see [When a product disappears](../guide/software.md#when-a-product-disappears)) |

As for the sources grid, dates are left out, and the grid is written only when a title, version, publisher, source or status changes. A row is known by its title and source, so a browser update changes that one row on each device that has the browser; "Version detail" on the Software catalog page (major version, say) keeps this down. Its dry run switch is "Update the list of installed software on assets". Nothing is written for archived or excluded assets.

## The network grid

The **Network** grid lists the network adapters of a device: one row per adapter (MAC address), physical adapters first, like the Network tab of the device page. It is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `mac` | MAC address, as `00:50:56:A2:5E:1B` |
| `type` | Ethernet, Wifi, Virtual, Vpn and so on; "(virtual)" when the source says the adapter is not physical |
| `description` | Name of the adapter, for example "Intel(R) 82574L Gigabit Network Connection" |
| `ip_addresses` | IP addresses of the adapter, separated by commas |
| `source` | Sources that report the adapter, separated by commas |
| `gateway` | Default gateways of the adapter, separated by commas |
| `dns_servers` | DNS servers the adapter uses, separated by commas |
| `dhcp` | `Yes` when the adapter takes its address from DHCP, `No` for a fixed address, empty when the source does not say |
| `network` | Network (port group) a virtual adapter is connected to, from vCenter |

When several sources report an adapter, each value comes from the best source that has it: push agent, vCenter, Azure, CrowdStrike, SentinelOne, Splashtop, Intune, Tenable OT Security, in this order. A source last seen more than 7 days before the newest one only fills what the others leave empty. Values of two sources are never mixed in one column.

| Source | What it knows about an adapter |
| --- | --- |
| Push agent (1.6 and later) | Everything except the network |
| vCenter | Name and type of the virtual adapter and its network. IP addresses, gateway, DNS servers and DHCP only while VMware Tools run; the values read last stay while the VM is off. |
| Azure | IP addresses |
| CrowdStrike Falcon | IP address and gateway of its one adapter |
| SentinelOne | Name, IP addresses and gateway |
| Tenable OT Security | IP addresses |
| Intune | The Wi-Fi adapter, without addresses |
| Splashtop | MAC addresses only. It lists the IP addresses without saying which adapter has which, so they are filled in only when there is a single adapter. |

An adapter whose type no source knows is listed as "Virtual" when its MAC address belongs to VMware, Hyper-V, VirtualBox, KVM or similar, otherwise as "Unknown". A row is known by its MAC address, so a new IP address from DHCP updates that one row. Leave out the columns you do not want: a value in a column the grid does not have causes no write. Its dry run switch is "Update the list of network adapters on assets". Nothing is written for archived or excluded assets.

## The drives grid

The **Drives** grid lists the built-in drives of a device, one row per drive. It is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `drive` | Name of the drive: `Disk 0` (Windows), `nvme0n1` (Linux), `disk0` (macOS), `Hard disk 1` (vCenter), the name of the disk (Azure), `Drive 1` (Splashtop) |
| `model` | Model of the drive; for Azure the kind of disk, for example `Premium SSD` |
| `type` | `NVMe`, `SSD`, `HDD` or `Virtual` |
| `size` | Size, for example `932 GB`. The agent on Windows and Linux counts as the operating system does: a drive sold as 1 TB has 932 GB |
| `volumes` | Volumes on the drive, separated by commas: `C:, D:` |
| `used` | Used space of these volumes together, in steps of 5 %: `60 %` |
| `encrypted` | `Yes`, `No`, or `Partly` when some volumes of the drive are encrypted and others are not |
| `source` | Source the list comes from |

- **One source.** The same drive has another name in each source, so the list comes from one of them: the push agent, else vCenter, Azure, Splashtop. A source that was last heard from more than 30 days before the most recent one is used only when there is no other.
- **Used space** changes all the time. TopFeed shows the exact value on the Drives tab and writes it to TOPdesk in steps of 5 %. A step changes only when the value is clearly past the middle between two steps, so a drive at 62 or 63 % is not written again and again.
- **Who knows what.** Volumes, used space and encryption come from the push agent 1.7 and later. vCenter reports the volumes and used space of a running VM with VMware Tools, Azure and Splashtop only the drives and their size. Values a source does not have stay empty. While a VM is off, the values read last stay.
- **Volumes over several drives** (RAID, storage pools, LVM over several drives) are on none of the drives, and `used` stays empty there. On Linux `/boot` is left out: it is never encrypted.
- **Only the system drive.** To have one number on the asset instead of a list, map the value [System drive used (%)](../guide/merging.md#system-drive) to a field.

A row is known by its `drive`. Leave out the columns you do not want, but keep `drive`. The dry run switch is "Update the list of drives on assets". Nothing is written for archived or excluded assets.

## The local accounts grid

The **Local accounts** grid lists the local accounts of a device, administrators first. It comes from push agents that collect [accounts and access](../agent/accounts-and-access.md) and is off until you choose a grid field. Columns:

| Column ID | Content |
| --- | --- |
| `account` | Name of the account |
| `full_name` | Full name, when the device has one |
| `can_log_on` | `Yes` or `No`: Windows, the account is enabled; Linux and macOS, it is not disabled or expired and has a shell to log on with. Empty when unknown. |
| `administrator` | `Yes` for members of Administrators (Windows), of sudo, wheel or admin, and UID 0 |
| `password_never_expires` | `Yes`, `No`, or empty when unknown (macOS, Linux without root) |
| `password_set` | Date the password was last set, `2026-11-11` |

The last logon is not in the grid: it changes with every logon and the grid would be written each time. The device page shows it on the tab "Accounts and access". A row is known by its `account`. Leave out the columns you do not want, but keep `account`. The dry run switch is "Update the list of local accounts on assets". Nothing is written for archived or excluded assets.

## The installed on grid

The **Installed on** grid is on the software template and lists the devices that have the version. Columns:

| Column ID | Content |
| --- | --- |
| `device` | Asset-ID of the device |
| `hostname` | Hostname of the device |
| `source` | Source that reports the software on the device |
| `last_seen` | When the source last reported it, as of the last time the list was written |
| `status` | `Installed`, or `Not reported since 2026-11-03`, as for the installed software |

## Rows changed by hand

TopFeed owns the rows of the four grids. It compares them with TOPdesk about once an hour and corrects what someone changed: a deleted row comes back, a changed one gets its value again, an added one goes. The change says what was different, for example "the list was changed in TOPdesk: 1 missing, 1 changed". The dates in `last_seen` do not count as a difference. In a run, TopFeed compares the grids of at most 100 devices and 100 software assets (more from 2'400 on, so that each has its turn within a day), the longest unchecked first. With 2'000 devices and a sync every 15 minutes, each device has its turn every 5 hours. Use text columns: when TOPdesk shows a value in another form right after TopFeed wrote it (in a date column, say), that grid is compared again only after 7 days, and the log of the run says so. The first sync after an update of TopFeed that merges every device lifts this wait.

A grid can also show a row that the asset itself does not list, for example after an interrupted write: the same program twice, once with the source it had before. TopFeed deletes such a row when it next writes or corrects the grid. If TOPdesk refuses that, the other rows are written all the same, the change does not count the row as deleted, and the log has a warning with the ID of the row.

## Grid columns

TopFeed finds a column by its ID, or else by its name. Case, spaces, dashes, underscores and a plural "s" do not matter, so a column named "DNS server", "DNS-Servers" or with the ID `dns_servers` all get the DNS servers. A column that matches none of the IDs above stays empty.

## Columns added later

After reading TOPdesk, each sync run looks at the columns of every grid you chose (on one asset that has it). When they differ from the last run, because you added or renamed a column, every asset gets its grid written again in that run. Rows that are already right are kept, and only the new values are filled in. These writes appear under pending changes with the reason "the columns of the TOPdesk grid ... changed" (for the Installed on grid: "the list was changed in TOPdesk"). The first run after updating to TopFeed 0.12.3 writes every grid once, because there are no columns from an earlier run to compare with.
