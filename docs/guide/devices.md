# Devices

Path `/inventory`. Four tabs: **In TOPdesk** (one row per TOPdesk hardware asset, described here), and **Needs a decision**, **Not in TOPdesk** and **Out of scope** for the machines that are not linked to an asset (see [Machines not linked to an asset](#machines-not-linked-to-an-asset)).

Filters:

| Filter | Use |
| --- | --- |
| Search | Name and ID of the asset, hostname, serial number, name of the virtual machine, user, IP address, MAC address. Every word has to be found, see [Search](./search.md#how-it-searches). |
| Type | Computer, Server, Phone, Tablet |
| Template | One of the hardware templates, or "In the wrong template" for assets a flagging routing rule puts in another template. Shown when there is more than one template. |
| Class | Physical, virtual, server, mobile |
| Activity | Active, Inactive (no fresh data within the inactivity threshold, or a source reports the device as disabled), No source. Set by the alert step of each sync run, see [limitations](../status.md#behaviour-you-might-not-expect). |
| Reported by | Devices that a chosen source knows |
| Not reported by | Devices that a chosen source does not know, for example "not reported by CrowdStrike" |
| Coverage | "With sources" or "Only in TOPdesk" |
| Server type, Server role | For servers |

"Not reported by" is the quickest way to find gaps, for example computers without a push agent.

Columns: the asset name, the hostname, the asset ID, the type, the TOPdesk status, the activity, when the device was last seen and the sources that report it.

- **Hostname** is the merged value of the sources. If no source reports one, the hostname in TOPdesk is shown in grey.
- **Columns** (top right) hides columns and adds any merged value, for example the serial number, the model or the primary user. The choice is kept per user and applies in every browser; "Reset to default" brings back the standard columns.
- Click a column title to sort. Numbers sort by size, and devices without a value come last.
- Rest the mouse on a name or on a source under "Reported by" to see [its details](./overview.md#details-without-opening-a-page) without opening the device.

## Device page

Path `/inventory/{id}`. The top shows the essentials: asset name, template, status, last seen, sources.

### Links to other systems

Buttons at the top of the device page, and on the [TOPdesk card](../admin/topdesk-card.md):

| Button | When it is there |
| --- | --- |
| Start session | The device is in Splashtop, and the Splashtop integration has a [link that starts a session](../sources/splashtop.md#a-button-that-starts-a-session). Opens the Splashtop app on your computer. |
| Splashtop web console | The device is in Splashtop. Opens the console, not the device: the help text of the button says what the computer is called there. |
| Lenovo page, Dell page, HPE page, Apple page | A physical device of this manufacturer with a serial number. Opens the page of this device at the manufacturer. Needs no integration. Admins can change the addresses and add manufacturers, see [Support links](../admin/support-links.md). |

### Panels

Lenovo devices have a **Warranty** panel when the [Lenovo integration](../sources/lenovo.md) has looked them up: until when, with which services, and when Lenovo was last asked.

Devices with a push agent have a **Push agent** panel: agent version (and whether a newer one is available), last check-in, last full report, when the next report is expected (from agent 1.9 also as soon as the installed software changes), whether and how the agent replaces itself ("Replaces itself": with TopFeed's signature, over a verified connection only, or not at all, with what to do) and which server address the agent used. Admins can **Request data now** (the agent reports at its next check-in), switch to **Report on every check-in for 2 hours** (for example while testing a script in custom.d; it switches back by itself) and **Update the agent** (not offered when the agent cannot update itself or the device does not allow updates from TopFeed). "Updates from TopFeed" and "Extensions" show what the device allows (install options, agent 1.5), "Accounts and access" whether the agent sends them (agent 1.8). See [Schedule and check-in](../agent/schedule-and-check-in.md).

| Tab | Content |
| --- | --- |
| Properties | Every merged field with its value, the source that supplied it and the [reason](./merging.md#the-reason-column). |
| Sources | The linked records. Per record: integration, last seen, how it was linked, confidence, whether it is weak or superseded. Opening a record shows its values and the match evidence; where value rules changed a value, also the value "as sent". Admins can **unlink** a record or **link** another one. |
| Network | Adapters with MAC and IP addresses, gateway, DNS servers, DHCP and the vCenter network, one row per MAC address with all sources that report it, and whether the address is used for matching. Below, the [names in DNS](../sources/active-directory.md#dns-names) that lead to the device, if the Active Directory integration reads them. |
| Drives | The built-in drives with model, type, size, used space and encryption, and how full each volume is. From one source: see [the Drives grid](../admin/topdesk-grids.md#the-drives-grid). |
| Accounts and access | From the push agent when it collects them: how the device can be reached (Remote Desktop, SSH, WinRM, firewall, Screen Sharing), the local accounts with last logon and password settings, the groups that give rights, the user profiles and the SSH keys with their fingerprints. Notes say when a list was cut or something could not be read. See [Accounts and access](../agent/accounts-and-access.md). |
| Software | The effective software list with version, the day of installation or last update, when it was [first reported](./software.md#since-when-a-product-is-installed), status (installed, or no longer reported and waiting to be removed) and reporting source. |
| Relations | Host or cluster of a virtual machine, VMs of a host. |
| History | The pending changes in TOPdesk for this device (if any), field changes over time with old value, new value and source, and the TOPdesk changes TopFeed wrote or planned. |
| Alerts | Alerts of this device. |

## Machines not linked to an asset

The other tabs of the Devices page (path `/inventory/review`) list machines that a source reports but that TopFeed could not link to a TOPdesk asset on its own. Records that belong to the same machine are grouped into one row.

| Tab | Meaning |
| --- | --- |
| Needs a decision | A likely asset in TOPdesk that needs confirmation (for example a hostname match without supporting evidence), or identifiers that point to more than one asset (a conflict). The column "State" tells which. |
| Not in TOPdesk | No asset matches. Support usually creates it, and the records link by themselves in the next sync. |
| Out of scope | Records TopFeed leaves out on purpose, for example personal phones. Nothing to do. |

The list names a machine by its hostname. A virtual machine without one is listed with its name in vCenter or Azure, and "VM name, no hostname reported" below it. This happens when [VMware Tools do not run](../sources/vcenter.md#virtual-machines-without-a-hostname) in it. The search finds both names.

The column "Next step" names the likely asset. Rest the mouse on the name to compare it with the machine: [the card](./overview.md#details-without-opening-a-page) shows its serial number, model, user and sources.

Opening a machine shows its values, its records, its software (already in the software catalog, see [Software](./software.md)) and, for a likely asset or a conflict, the assets with the evidence and points. Actions:

- **Link to this asset** for one of the proposed assets: all records of the machine are linked to it
- **Link all records** to an asset you search for by any of its fields, or **Link** a single record
- **Create asset** in TOPdesk with the template [template routing](../admin/template-routing.md) chooses (respects dry run). The template can be changed: the asset name then follows the [Asset-ID pattern](../admin/asset-ids.md) of the other template, and its fields are loaded. A name you typed is kept, and so are values you typed for fields that the other template also has. Dropdown fields offer the known options of the TOPdesk field; a value without a matching option is shown as a note and left empty.
- **None of these assets**: closes the decision and leaves the records unlinked
- **Ignore this serial number**, when the group only exists because of a meaningless serial

### Several machines at once

Admins can tick machines in the lists **Needs a decision** and **Not in TOPdesk** and handle them together. The checkbox in the header ticks every machine the list shows, on all pages. With a filter, only the machines that match it are ticked and acted on. The buttons are above the list:

| Tab | Button | Effect |
| --- | --- | --- |
| Needs a decision | Link to likely assets | Links all records of each machine to its likely asset |
| Needs a decision | None of these assets | Closes the decisions and leaves the records unlinked. The machines are then listed under Not in TOPdesk, or join an unknown device in the next sync |
| Not in TOPdesk | Create in TOPdesk | Creates an asset for each machine, with the name and values TopFeed proposes for it (respects dry run). The template is the one proposed for each machine, or one you choose for all |

Nothing happens before you confirm: a panel first lists every machine with what will be done, and the evidence for a likely asset. A machine whose likely asset a [matching rule excludes](./matching.md#step-3-hostname-with-evidence) is listed under **Only if you tick them**, by reason and with the two values the rule compared, for example the directory IDs. It is linked only when you tick it. The checkbox next to a reason ticks all machines with that reason. The audit log names the reason each link was made in spite of.

Machines that need a closer look are left out, with the reason. Open them one by one:

- a machine that points to several assets, or has more than one possible asset
- a likely asset that is also the likely asset of another machine, when the two have different serial numbers or are in the same source
- for a new asset: a machine without hostname and serial number, unless the template has an [Asset-ID pattern](../admin/asset-ids.md)
- for a new asset: a machine whose Asset-ID TOPdesk already has, or that another selected machine gets

The machines are handled one after the other. **Stop** finishes the current one and leaves the rest as they are. One that fails does not stop the others, and the panel shows the result of each. All assets created together are one entry on the Sync runs page. A decision that changed since the list was loaded, for example by a sync, is not confirmed.

The old addresses `/review`, `/unknown-devices` and `/mappings` open these tabs. See [Matching](./matching.md#candidates-and-conflicts).
