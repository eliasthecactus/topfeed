# Matching

Matching answers one question for every source record: **which TOPdesk asset does this record belong to?**

The answer must be safe. A wrong link writes the values of one machine into the asset of another. For that reason the steps go from hard evidence to soft evidence, and soft evidence alone never produces a full link.

> [!NOTE]
> **Design decision**
>
> The order of the steps was decided by the project owner: device IDs and serial number first, **MAC address as the second step**, and **hostname as the third step, which only counts together with other evidence**.

## Order of steps

```mermaid
flowchart TD
    S["Record"] --> SC{"Personal device or<br/>non-persistent VDI?"}
    SC -->|"yes"| OOS["Out of scope"]
    SC -->|"no"| EX{"Already linked?"}
    EX -->|"yes, identifiers unchanged"| KEEP["Keep link"]
    EX -->|"yes, identifiers changed"| REV["Re-check with the steps below"]
    EX -->|"no"| ANC
    REV --> ANC
    ANC{"0. Device ID<br/>points to one device?"} -->|"one"| L0["Linked: Device ID"]
    ANC -->|"several"| CF["Conflict"]
    ANC -->|"none"| SER{"1. Serial number<br/>found on an asset?"}
    SER -->|"one asset"| L1["Linked: Serial number"]
    SER -->|"several, or manufacturer differs"| CF
    SER -->|"record has a serial,<br/>no asset has it"| HN
    SER -->|"record has no valid serial"| MAC{"2. Stable MAC address<br/>known for one device?"}
    MAC -->|"one"| L2["Linked: MAC address"]
    MAC -->|"several"| CF
    MAC -->|"none"| HN{"3. Hostname equals<br/>an active asset?"}
    HN -->|"no"| UM["No match"]
    HN -->|"several assets"| CF
    HN -->|"one, with veto"| CAND["Possible match"]
    HN -->|"one, enough evidence"| L3["Linked: Hostname with evidence"]
    HN -->|"one, AD,<br/>no veto"| WK["Linked by name only"]
    HN -->|"one, too little evidence"| CAND
```

Each result has a confidence value that is shown on the device page:

| Result | Shown as | Confidence |
| --- | --- | --- |
| Existing link kept | (unchanged) | 100 |
| Device ID | "Device ID" | 100 |
| Serial number | "Serial number" | 100 |
| MAC address | "MAC address" | 80 |
| Hostname and MAC address (Splashtop) | "Hostname and MAC address" | 80 |
| Hostname with evidence | "Hostname with evidence" | 60 |
| Name only | "Linked by name only" | 40 |
| Manual | "Linked manually" | 100 |

### Before the steps: scope

A record is **out of scope** and never linked when

- its ownership is personal (for example a private phone in Intune), or
- it reports itself as non-persistent VDI.

### Step 0: existing link and device IDs

**Existing link.** A record that is already linked keeps its link. It is checked again only when its serial number, manufacturer or SMBIOS UUID changed. On such a re-check:

- if the steps lead to the same device, the link stays
- if they lead to a **different** device, a conflict is opened ("record now matches a different device") and the old link stays until an admin decides
- if they lead nowhere, the link stays with confidence 90 and the note "hardware identifiers changed". The typical case is a mainboard replacement. A "Hardware changed" alert follows only if the serial number the record reports differs from the one in TOPdesk.

**Device IDs** (in the code: identity anchors). Every record carries the IDs it knows:

| ID | Reported by |
| --- | --- |
| Directory ID (Entra device ID and Active Directory object GUID share one ID space) | Intune, Active Directory, push agent |
| Intune device ID | Intune, push agent |
| Falcon agent ID | CrowdStrike, push agent |
| SentinelOne agent ID | SentinelOne |
| Splashtop ID | Splashtop, push agent |
| vCenter instance UUID | vCenter |
| Agent ID | Push agent |
| SMBIOS UUID (compared in both byte orders) | Push agent, vCenter, Azure (the VM ID) |

A record's own ID is also such an ID. When a record is linked, all its IDs are remembered for that device. A later record that carries one of them is linked at once.

> [!NOTE]
> **Example**
>
> The push agent on `NB-1013` reports serial `PF3ABC12`, its Falcon agent ID and its Intune device ID. The serial matches the asset `NB-1013`, so the agent record is linked. The CrowdStrike record with that Falcon agent ID is now linked by "Device ID", even if CrowdStrike reports no serial for it.

If the IDs of a record point to more than one device, a conflict is opened.

### Step 1: serial number

The serial number is normalised first: upper case, letters and digits only. A serial is treated as missing if it is shorter than 4 characters, consists of one repeated character, or is a known placeholder such as `TOBEFILLEDBYOEM`, `DEFAULTSTRING`, `SYSTEMSERIALNUMBER`, `123456789`, `NONE`, `UNKNOWN` or `INVALID`. You can add your own entries under Rules (for example through "Ignore this serial number" on the Unknown devices page).

| Situation | Result |
| --- | --- |
| Exactly one asset has the serial, manufacturer agrees or is unknown | Linked, confidence 100 |
| Exactly one asset has the serial, but the manufacturers differ | Conflict |
| Several assets have the serial, and the manufacturer singles out one | Linked to that one |
| Several assets have the serial, no way to tell | Conflict "serial belongs to more than one device" |
| No asset has the serial | Continue with step 3. If a MAC address of the record is known for some device, the record gets the hint "possible hardware change of device X". |

Manufacturer names are compared after normalisation, so "Hewlett-Packard" and "HP Inc." count as the same.

### Step 2: MAC address

> [!NOTE]
> **When this step runs**
>
> The MAC step only runs for records that have **no valid serial number**. A record with a serial that no asset carries is not matched by MAC. It gets the hardware change hint instead and continues with the hostname step.

TopFeed keeps an index of MAC addresses per device. The index is fed only from records that are already linked and only from trustworthy adapters:

- push agent: physical Ethernet and Wi-Fi adapters on a PCI bus (or unknown bus)
- vCenter: the virtual adapters of a VM
- Azure: the network interfaces of a VM

Addresses that are never used:

- invalid, all-zero, broadcast and multicast addresses
- locally administered (randomised) addresses
- adapters of type virtual (except those of VMs from vCenter and Azure), VPN, Bluetooth or USB dock, and anything on a USB bus
- addresses from hypervisor and container vendors, such as Hyper-V, VMware, VirtualBox, Parallels, Docker and KVM (VMware addresses are allowed for vCenter records)

A MAC address leads to a link when all of the following hold:

1. it is not marked as shared
2. it is known for exactly one device
3. it was first seen on that device at least 14 days ago (the MAC stability period)

A MAC address is marked **shared** automatically when it is seen on more than one device within 90 days, the typical case being a docking station or a network adapter that is passed around. Shared addresses are listed under **Rules > Matching**, "Shared MAC addresses", where you can clear or set the mark.

### Step 3: hostname with evidence

The hostname is compared as a lower-case short name (no domain suffix). Names longer than 15 characters are also compared in their 15 character NetBIOS form.

The step stops early when:

| Situation | Result |
| --- | --- |
| The record has no hostname | No match. The reason says which identifiers were looked for and not found |
| The hostname is a generic default (for example `DESKTOP-AB12CD3`, `WIN-...`, `localhost`, `ubuntu`) | Out of scope for name matching |
| The record is a mobile device | No match (mobile device names are not unique) |
| More than one active asset has this hostname | Conflict |

If exactly one active asset has the hostname, it becomes the candidate. Then two things are checked.

**Vetoes.** Any of these turns the result into a "Possible match" for an admin, whatever the score:

- the asset has a different serial number
- the asset already has a different ID of the same type (for example another Intune device ID)
- the manufacturers differ
- the OS families differ
- the hostname changed hands: the asset's existing sources were last seen more than 7 days before the new record first appeared

The last point, and another Splashtop ID, do not apply to **Splashtop**: the same name with the same MAC address is the same machine, also after it was switched off for a while or Splashtop was installed again. A Splashtop computer that waits for a decision is checked again every hour.

**Evidence score.** Each piece of supporting evidence adds points:

| Evidence | Points (default) |
| --- | --- |
| Same domain and same organisational unit | 15 |
| Same model | 5 to 15, more for rare models, less for the model half the fleet has |
| Same hardware fingerprint (RAM and disk within 5 %, same CPU) | 10 |
| Same OS build | 5 |
| Same user, compared by account name (`DOMAIN\jdoe` = `jdoe@example.com`; not for shared devices) | 10 |
| Same IP address within one hour (ignored IP ranges excluded) | 10 |
| Record from Azure, vCenter or Splashtop: another source of the asset reports the same MAC address | 40 |
| Both seen within the last 7 days | 15 |
| Model differs. The [number and the name](../admin/fields.md#model-names) of a Lenovo model are the same model; two different numbers are two computers | minus 15 |
| Hardware differs by more than 25 % | minus 10 |

| Outcome | Condition | Result |
| --- | --- | --- |
| Linked | Score at least 40 and at least 20 points ahead of any other candidate | "Hostname with evidence", confidence 60 |
| Linked by name only | The record comes from Active Directory, there is a single candidate, no veto, and the score reaches the weak-link threshold (default 0) | Weak link, confidence 40 |
| Possible match | Everything else | Candidate for an admin |

For **Splashtop** the score does not decide: the same name links only if the MAC address matches too. Otherwise it is a possible match, whatever else fits.

All points, thresholds and time windows can be changed under **Rules > Matching**.

> [!NOTE]
> **Hostname alone is not enough**
>
> Intune reports a device named `NB-1042` without serial. An asset `NB-1042` exists. Model and user are unknown on both sides, and the asset was last seen 3 days ago. Score: 15 (both seen recently). That is below 40, so the record becomes a "Possible match" and waits on the Devices page (tab Needs a decision). If Intune also reported the same model (a common one, 5 points), the same user (10) and the same OS build (5), the score would be 35 and still not enough. With the same domain and organisational unit (15) it reaches 50 and the record is linked.

## Candidates and conflicts

Both wait for a decision on the **Devices** page (tab Needs a decision); the unknown devices are on the tab Not in TOPdesk. A record that belongs to an unknown device is shown with that machine, so one decision covers all its records.

| Kind | Shown as | Meaning | Your options |
| --- | --- | --- | --- |
| Possible match | Likely asset in TOPdesk | One plausible asset, not enough evidence or a veto | **Link to this asset**, link to another asset, or **None of these assets** |
| Conflict | Points to several assets | The evidence points to more than one asset, or contradicts an existing link | Link to the right asset, or **None of these assets** |

- **Link to this asset** creates a manual link with confidence 100 for every record of the machine.
- A conflict on a linked record holds back writes to that device. The conflicting record supplies no new matching evidence while you investigate.
- For alerts, a record in an open conflict still counts as "the device is in this source", so the device is not reported as being in no source. What the record says (disabled, last seen, join type, encryption) is not used for the device until you decide.
- A decision also settles itself: when one of the assets is deleted, archived or corrected in TOPdesk and the evidence then points to a single asset, the next sync run that sees the change links the record and closes the decision. Until then the page marks an asset that is gone with "No longer in TOPdesk".
- **None of these assets** removes any existing link and keeps the record unlinked until its identity changes.
- Many possible matches can be confirmed or rejected together, see [Several machines at once](./devices.md#several-machines-at-once).
- An open conflict raises a "Matching conflict" alert. An open possible match that has been active within 14 days raises "Hostname match without evidence".

A record is also treated as **unstable** when it shows more than two different hostnames, serial numbers or UUIDs within 7 days. Unstable records keep their link but supply no field values until they settle.

## Unknown devices

Records that match no asset are grouped. Two records land in the same group when they share a serial number, a device ID, an SMBIOS UUID or a trustworthy MAC address. Active Directory and Splashtop records without a serial number join the group of a record with the same hostname (or form their own group). Every group is shown as an **unknown device**, so a device that exists in any source but not in TOPdesk is always visible.

For an unknown device you can:

- **link all its records** to an existing asset
- **create an asset** in TOPdesk from the best record (push agent first, then vCenter or Azure, Intune, CrowdStrike or SentinelOne). The template comes from [template routing](../admin/template-routing.md), otherwise it is the fallback template. Creation goes through the dry run gate.
- **ignore the serial number**, if the group exists only because several machines report the same meaningless serial

An unknown device that is still active after the grace period (3 days by default) raises an "Unknown device" alert. Once all records of a group are linked, the unknown device is closed.

## Manual link and unlink

On the device page, tab **Sources**, an admin can link a record to the device or unlink it.

Manual decisions are **pinned**. TopFeed stores a fingerprint of the record's identity at the time of the decision: its IDs, MAC addresses, ownership, parent, model and OS. As long as that fingerprint is unchanged, matching does not touch the decision:

- a manually linked record stays linked, even if the automatic steps would choose differently
- a manually unlinked record stays unlinked and is not linked again automatically
- a dismissed candidate is not proposed again

When the identity of the record changes, for example a new serial after a repair, the pin is released and the record goes through the normal steps again.

Every manual decision is written to the audit log (area "binding").

## Superseded records

After a device is wiped or reinstalled, a source often holds two records for the same machine: the old object and a new one. Both match the same asset by serial.

Within one device and one integration, only the record with the most recent last-seen date counts (first-seen date breaks a tie). The older ones are marked **superseded**. A superseded record:

- supplies no field values and no software
- does not count for the last-seen date
- is ignored by the alert rules
- stays visible on the device page, marked as superseded

Weak links do not take part in this. See the [wiped device scenario](./scenarios.md#a-device-was-wiped-and-reinstalled) for the full sequence.
