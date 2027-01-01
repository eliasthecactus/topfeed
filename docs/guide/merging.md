# Merging

Once records are linked to a device, merging decides **which value each field gets**. The result, including the source and the reason, is shown on the device page under **Properties**, and every change is kept in the **History** tab.

Before records are matched and merged, the [value rules](../admin/fields.md#value-rules) may have changed their values. Merging works with the result; the device page shows the value as sent next to it.

## Which records take part

For each device, TopFeed takes **one record per source**: the freshest record of that source that is

- not superseded (see [superseded records](./matching.md#superseded-records))
- strongly linked (not "linked by name only")
- not unstable
- from a source that supplies field values (all sources)

Everything else is ignored for field values, with one exception: a record **linked by name only** (Active Directory) fills the fields that none of these records has, for example the OU path. The reason then reads "only source (linked by name)". The hostname is never taken from such a record, and these values are not used as matching evidence, since they would only confirm the name link they came from.

## Stale sources

A source can be linked and still be out of date, for example an Intune object of a device that no longer checks in. Such a source must not overrule fresher ones.

**Rule:** a source is **stale** for a device when the freshest record of *any* source is newer than this source's record by more than this source's timeout.

A value with an older date of its own counts by that date. Splashtop can see a computer online today while its inventory is from months ago: the hardware values from that inventory are then stale, and another source with a current value wins, whatever the order says. If no other source has the value, the old one is still used.

| Source | Timeout (default) |
| --- | --- |
| Push agent | 14 days |
| Intune | 14 days |
| CrowdStrike | 14 days |
| SentinelOne | 14 days |
| Tenable OT Security | 14 days |
| vCenter | 14 days |
| Azure | 14 days |
| Active Directory | 45 days |
| Splashtop | 30 days |

Staleness is relative to the freshest source, not to today. A laptop that has been in a drawer for two months has no stale source: all sources stopped at about the same time, so the best-ranked one still supplies the values.

> [!NOTE]
> **Example**
>
> Device `NB-1013` on 05.11.2026:
>
> | Source | Last seen | Age behind the freshest | Stale? |
> | --- | --- | --- | --- |
> | Intune | 05.11.2026 | 0 days | No |
> | CrowdStrike | 04.11.2026 | 1 day | No |
> | Push agent | 10.10.2026 | 26 days | Yes (more than 14) |
> | Active Directory | 01.10.2026 | 35 days | No (limit is 45) |
>
> The push agent normally wins `model`. Here it is stale, so `model` comes from the next source in the list, with the reason "fallback (Push agent stale)".

The timeouts are set under **Rules > Source priority**.

## Two kinds of fields

### Priority fields

For a priority field, the sources are tried in a fixed order. The first source that is not stale and has a usable value wins.

The default order for any field without its own list is:

**vCenter, Azure, Push agent, Intune, CrowdStrike, SentinelOne, Active Directory, Splashtop, Tenable OT Security**

An order saved before a source existed does not list it. That source then comes last until you move it.

Fields with their own order:

| Field | Order |
| --- | --- |
| `hostname` | Active Directory, Intune, Push agent, vCenter, Azure, CrowdStrike |
| `model` | Push agent, vCenter, Azure, Intune, CrowdStrike |
| `manufacturer` | Push agent, vCenter, Azure, Intune, CrowdStrike |
| `primary_user` | Intune, Push agent |
| `compliance_state` | Intune |
| `description` | Intune (only with "Import device notes as description"), Active Directory |
| `server_type` | vCenter, Azure, Push agent, CrowdStrike |
| `server_role` | vCenter, Push agent |
| `cluster` | vCenter |
| `hypervisor_host` | vCenter |
| `power_state` | vCenter, Azure |

A source that is not in a field's list still counts, ranked after all listed sources. If you saved the Rules page before Azure was added, Azure is such a source in your lists until you put it in.

### Description

`description` is the description of the computer object in Active Directory or, if switched on, the notes of the device in Intune. Notes win; a device without notes gets the Active Directory description. The notes of a virtual machine in vCenter, if switched on, and the description in Tenable OT Security come after both. An Active Directory record that is linked by name only comes last, though: switching the notes on can then replace the Active Directory description in a TOPdesk field that `description` is mapped to. To see all of them, use [Descriptions of all sources](#descriptions-of-all-sources). Line breaks become spaces, because TOPdesk may store them in another form, which would look like a change made by hand.

Installations that saved their rules before this field existed use their default source order for it. Intune comes before Active Directory there unless you changed it, and vCenter before both; check **Rules > Source priority**.

TOPdesk refuses a text that is longer than the field allows. The other fields are still written, and the device page shows the refused one. Map it to a field that is long enough, or shorten it with a [value rule](../admin/fields.md) (Extract, pattern `^.{0,100}`).

Emptying the description in every source does not empty the TOPdesk field: TopFeed writes no empty values, except for [DNS names](../sources/active-directory.md#in-topdesk) that are gone.

### Descriptions of all sources

`all_descriptions` ("Descriptions of all sources") puts the descriptions of all sources into one text, each with the name of its source:

`vCenter: Moved to cluster 2 | Intune: Room 12 | Active Directory: File server`

It is not in the default mapping: add it on the [TOPdesk mapping](../admin/topdesk-mapping.md) page, per template, and choose a text field. If `description` is mapped to a field already, either change that row to "Descriptions of all sources" or give the new value a field of its own.

| Source | What is taken |
| --- | --- |
| [Active Directory](../sources/active-directory.md) | Description of the computer object |
| [Intune](../sources/intune.md) | Notes of the device, with "Import device notes as description" switched on |
| [vCenter](../sources/vcenter.md) | Notes of the virtual machine, with "Import notes of virtual machines as description" switched on |
| [Tenable OT Security](../sources/tenable-ot.md) | Description of the asset |

- The order is the source order of this field under **Rules > Source priority**, otherwise the default order.
- The same text in two sources is there once: `vCenter, Active Directory: File server`.
- A text counts as long as the source lists the device, however long ago the source last saw it. Timeouts do not apply here, because an administrator wrote the text.
- The text gets long quickly, and TOPdesk refuses one that is longer than the field allows. Choose a field that is long enough, or shorten the description of single sources with a [value rule](../admin/fields.md) on the field Description (Extract, pattern `^.{0,100}`). A rule on "Descriptions of all sources" itself has no effect, because no source sends it.
- When the last description is gone, the TOPdesk field keeps its text, as above.

### System drive

`system_drive_used` ("System drive used (%)") says how full the drive with the operating system is. It is not in the default mapping: add it on the [TOPdesk mapping](../admin/topdesk-mapping.md) page and choose a number or text field. TopFeed works it out from the drives a source reports:

| Device | System drive | Where the value comes from |
| --- | --- | --- |
| Windows | `C:` | Push agent 1.7 and later |
| Linux | `/` | Push agent 1.7 and later |
| macOS | The volume the Mac started from | Push agent 1.7 and later |
| Virtual machine in vCenter | `C:` or `/` | vCenter, while the VM runs with VMware Tools, or the push agent |
| Phone, tablet, and any device without one of these two sources | | No value |

Intune, Active Directory, CrowdStrike, SentinelOne, Azure, Splashtop and Tenable OT Security give TopFeed no used space.

- The value is a whole number in steps of 5, for example `65`. It moves only when the use is clearly past the middle between two steps, as in the [Drives grid](../admin/topdesk-grids.md#the-drives-grid), so the asset is not written at every report. Explore shows the exact number.
- There is no value when the system lies on several drives together (software RAID, Storage Spaces, LVM or ZFS over several drives, a Fusion Drive), when Windows is not on `C:`, and on a Mac with volumes on more than one internal drive.
- While a VM is off, the last value stays.

### Operating system

Every source writes the operating system in its own way. The same Windows 11 is "Microsoft Windows 11 Enterprise" for the push agent, "Windows 11 Enterprise" in Active Directory, "Windows 11" for CrowdStrike and just "Windows" for Intune. TopFeed gives each system **one name**:

| Sources say | `os_name` | `os_version` | `os_release` |
| --- | --- | --- | --- |
| Push agent: Microsoft Windows 11 Enterprise, 26100.2605 | Windows 11 Enterprise | 26100.2605 | 24H2 |
| Intune: Windows, 10.0.26200.1742 | Windows 11 | 26200.1742 | 25H2 |
| vCenter: Microsoft Windows Server 2022 (64-bit); push agent: Microsoft Windows Server 2022 Standard | Windows Server 2022 Standard | 20348.2966 | |
| vCenter: Ubuntu Linux (64-bit); push agent: Ubuntu 24.04.1 LTS | Ubuntu 24.04 | 24.04 | |
| Push agent: Red Hat Enterprise Linux 9.4 (Plow) | Red Hat Enterprise Linux 9 | 9.4 | |
| Push agent: Debian GNU/Linux 12 (bookworm) | Debian 12 | 12 | |
| Push agent: macOS 14.5. CrowdStrike: Sonoma (14) | macOS 14 | 14.5 | |
| Intune: iOS, 18.2 | iOS 18 | 18.2 | |

1. **The name is read.** "Microsoft", "(64-bit)", "LTS" and code names go. When the name does not say which release it is, the version of the same source does: "Windows" with build 26100 is Windows 11. A Windows with build 22000 or higher is always 11, because some systems still call it 10.
2. **The first source that says the release wins**, in the usual order. One that leaves it open ("Windows", "Ubuntu Linux", "Windows Server 2016 or later") gives way to the next that does not. The type chosen in the settings of a virtual machine counts only when no other source names a system.
3. **The edition** (Enterprise, Standard) comes from the next source with the same release when the first one does not know it, at last also from a record that is linked by name only. The edition of another release is never mixed in. The reason then says "edition from Active Directory".
4. **A name TopFeed does not know stays as it is**, for example "VMware Photon OS", and so does one you set yourself with a value rule.

Known are Windows and Windows Server, macOS, iOS, iPadOS, Android, VMware ESXi, Ubuntu, Debian, Red Hat, CentOS, Rocky, AlmaLinux, Oracle, SUSE, openSUSE, Fedora, Amazon, Azure Linux, Alpine, Linux Mint, Arch and Kali.

`os_release` ("OS release") is what Microsoft calls the build of a Windows 10 or 11. A build TopFeed does not know yet has none, and shows with its number in charts. The field is not in the default mapping: add it on the [TOPdesk mapping](../admin/topdesk-mapping.md) page if you want it in TOPdesk.

`os_family` ("OS family") is `Windows`, `Linux`, `macOS`, `iOS`, `Android` or `ESXi`. The push agent, CrowdStrike, SentinelOne, Azure, Splashtop and vCenter (for its hosts) name it, and their word counts, also when they write it in their own way ("Mac" from CrowdStrike). When none of them knows the device, it follows from the name of the operating system, with the reason "from the name of the operating system". This is so for phones and tablets, which come from Intune. An iPad has the family `iOS`. This field is not in the default mapping either: add it to each template that should have it.

What a source sent stays visible in its record on the device page.

### Model of Lenovo devices

Most sources report the model of a Lenovo computer as a number, `21D8006XMZ`. TopFeed writes the name to `model` ("ThinkPad P15v Gen 3") and the number to `model_number`. The reason then ends in "name of machine type 21D8". Where the names come from is explained under [Model names](../admin/fields.md#model-names).

### Hostname with a domain

Active Directory reports the full name with the domain (`dNSHostName`, for example `1045.ext.net`), and vCenter often does for ESXi hosts. Matching compares names without the domain, so this only matters for the value written to TOPdesk. List the DNS suffixes to remove under Rules, Source priority, "Hostname written to TOPdesk" (`.ext.net`, or `*` for any domain). The hostname is then written without it, and its reason ends in "DNS suffix removed". When several fit, the longest one goes, whatever the order of the list: with `.ext.net` and `.lab.ext.net`, `nb-1042.lab.ext.net` becomes `nb-1042`. IP addresses are never shortened. Changing the list, the source order or a timeout merges every device again in the next sync run.

### Freshest-wins fields

Some values change often and the newest observation is the best one, whoever made it. For these fields the non-stale source with the most recent last-seen date wins. The order below is only used to break ties.

| Field | Sources considered (tie order) |
| --- | --- |
| `ip_address` | default order |
| `last_logged_on_user` | Push agent, CrowdStrike, Intune |
| `os_version` | default order |
| `os_build` | default order |
| `bitlocker` | Push agent, Intune |
| `is_encrypted` | Intune, Push agent |

The sources write the same Windows version differently. `os_version` and `os_build` therefore get one spelling, the build with its patch level: `10.0.26100.2605` from Intune becomes `26100.2605`, `10.0 (26100)` from Active Directory becomes `26100`. If the newest source gives only the build (`26100`) and another non-stale source gives the same build with its patch level, the value with the patch level is taken.

You can change every order under **Rules > Source priority**.

## Values that do not count

A source that reports a placeholder is treated as if it reported nothing. The next source is asked.

| Applies to | Ignored values (case-insensitive) |
| --- | --- |
| All fields | empty, `unknown`, `n/a`, `none`, `null`, `to be filled by o.e.m.` |
| `ram_mb`, `disk_total_gb` | `0` |

## The reason column

Every merged field stores why it has its value:

| Reason | Meaning |
| --- | --- |
| `priority` | The best-ranked source supplied the value. |
| `fallback (X stale)` | A better-ranked source X was skipped because it is stale. |
| `freshest` | Freshest-wins field: the newest non-stale source supplied the value. |
| `freshest with the patch level` | The newest non-stale source gave only the Windows build. The value comes from the newest source that also knows the patch level of that build. |
| `names the release, X does not` | Operating system: a better-ranked source X did not say which release it is. |
| `..., edition from X` | Operating system: the name is from the source shown, its edition from X. |
| `..., release from the version` | Operating system: the name did not say the release, or an older one than the newest version. |
| `kept (no current value)` | No eligible source has a usable value for this field at the moment. The previous value is kept. |
| `frozen (all sources stale)` | All sources that could supply this field are stale. The previous value is kept and not replaced by old data. |
| `all sources stale, best priority` | All sources are stale and there is no previous value. The best-ranked source is used so that the field is not empty. |

"Kept" and "frozen" mean that TopFeed never clears a field in TOPdesk just because a source went quiet.

## Source outage

If a source cannot be read, its records keep their old last-seen dates while other sources move on. Without protection, every device would see that source as stale after a while and switch to worse values.

TopFeed therefore treats a source as **in outage** when it is enabled and its last successful read is older than twice its interval (or it never succeeded). Records of a source in outage are **never stale**. Their values stay in place until the source works again. The push agent integration is never in outage, because silence of one agent says nothing about the others.

## Last seen

The device's last-seen date is the newest last-seen date among its records that are not superseded, strongly linked, stable and from a source that counts for activity (all of them). The inactivity alerts use this date.

## Write-back and manual changes in TOPdesk

After merging, the values are compared with the TOPdesk asset. The **TOPdesk mapping** page defines which merged field goes to which TOPdesk field, per template (each template you add has its own list). Default mappings:

| Template | Fields |
| --- | --- |
| All hardware | `serial`, `hostname`, `model`, `manufacturer`, `os_name`, `os_version` |
| Computer | plus `cpu`, `ram_mb`, `chassis_type`, `primary_user` |
| Server | plus `cpu`, `ram_mb`, `server_type`, `server_role` |
| Phone, Tablet | no `hostname`, plus `primary_user` |

TOPdesk dropdown fields take only one of their options. TopFeed knows the options from the template and from the values on the assets it reads in every run, and translates a value into the option with the same name, ignoring case: `HP` becomes the option "HP". For values that differ from the option name, add a **value translation** on the TOPdesk mapping page, for example `Hewlett-Packard` to the ID of the option "HP"; a translation wins over the name. If a value has no matching option, the field is skipped instead of sending a value TOPdesk refuses.

When TopFeed creates an asset, the same translation applies. A dropdown value without a matching option is left empty, and if TOPdesk still refuses a field value, the asset is created without that field. The message after creating, and the audit log, name the fields that were left empty.

### Protection of manual changes

TopFeed remembers the value it last wrote to each field. On the next comparison three values are known: the wanted value, the current TOPdesk value and the last written value.

```mermaid
flowchart TD
    A{"Current TOPdesk value<br/>equals wanted value?"} -->|"yes"| N["Nothing to do"]
    A -->|"no"| E{"Is the TOPdesk<br/>field empty?"}
    E -->|"yes"| W["Write"]
    E -->|"no"| B{"Has TopFeed written<br/>this field before?"}
    B -->|"no"| W
    B -->|"yes"| C{"Current value equals<br/>last written value?"}
    C -->|"yes"| W
    C -->|"no: someone edited it"| D{"Field setting"}
    D -->|"Respect manual edits"| K["Leave the field alone<br/>and report a conflict"]
    D -->|"TopFeed always wins"| W
```

| Setting per field | Behaviour |
| --- | --- |
| **Respect manual edits** (default) | If someone changed the field in TOPdesk since TopFeed last wrote it, TopFeed leaves it alone, also when the sources report a new value later. The other fields of the asset are still written. With the alert type "Manual edit in TOPdesk" enabled (off by default) you are told about it. |
| **TopFeed always wins** | The field is overwritten in every sync. |

**To hand a field back to TopFeed, clear it in TOPdesk.** The next sync that reads the asset fills it again. So a field TopFeed has a value for cannot be kept empty by hand: take it off the TOPdesk mapping page if no asset of the template should have it.

Only a field TopFeed has written before is protected. If the value in TOPdesk was right from the start, TopFeed never wrote it: the first change by hand is overwritten once, and later ones stay.

The last written value is only updated after a real, successful write. Planned changes in dry run do not count as written.

### Assets that are never written

- assets with the "exclude from sync" field set
- archived assets

The flag is read again from TOPdesk right before each real write.

## Relations between virtual machines and hosts

For a VM, vCenter reports the host and the cluster. TopFeed maintains an asset link from the VM asset to the host asset. Because VMs move between hosts, a changed placement is only written after it has been stable for 24 hours (configurable under **Rules > Relations & software**). The first link is written at once. If you choose the cluster as the relation target, no asset link to a host is written.
