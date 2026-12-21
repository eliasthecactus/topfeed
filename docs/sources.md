# Sources

A source is an integration that delivers records. This page describes each source: what is read, which identifiers it provides, how often it is read, what counts as "disabled" and how its records may be linked.

!!! warning "Verified against demo data only"
    No source adapter has been run against a real system. The sections below describe what the code requests and expects. See [Status and known limitations](status.md).

## Overview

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

What the columns mean:

- **Hardware identifiers**: the source reports a serial number, SMBIOS UUID or MAC addresses. Active Directory knows a device only by name and by its own object ID, and so does Splashtop without the gateway's inventory.
- **Can form an unknown device**: every source does. A record without a TOPdesk asset appears on the Devices page (tab Not in TOPdesk). Active Directory and Splashtop records without a serial number join the group of a hardware record with the same hostname; two hardware records are never grouped by name alone.
- **Supplies field values**: the source takes part in [merging](merging.md).
- **Counts for "last seen"**: the source's last-seen date feeds the device's last-seen date.
- **Link by name only**: see below.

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

You can add several integrations of the same type, for example a second vCenter with the ID `vcenter-2`.

## Outage

A pull integration counts as **in outage** when it is enabled and its last successful read is older than twice its interval (or twice the scheduler interval, if that is longer), or when it has never succeeded. The outage applies to that integration only: with two vCenters, one failing does not freeze the records of the other. During an outage:

- the integration's records keep their values and are not treated as stale (see [outage freeze](merging.md#source-outage))
- nothing is deleted
- after three failed reads in a row a "Sync failure" alert is raised

The push agent integration is never in outage as a whole. A single silent agent simply ages.

## Push agent

| | |
| --- | --- |
| What is read | Hostname, serial number, SMBIOS UUID, manufacturer, model, chassis type, virtual flag, OS family, name, version and build, CPU, RAM, built-in drives with their volumes, used space and encryption, Secure Boot, TPM, network adapters with MAC and IP addresses, last logged-on user, domain, and the installed software. |
| Record ID | The agent ID, a random UUID created on the device at first run. |
| Identifiers for matching | Agent ID, serial number, SMBIOS UUID, MAC addresses of physical adapters, hostname, plus the IDs the device knows about itself in other systems: Entra device ID, Active Directory object GUID, Intune device ID, Falcon agent ID, Splashtop ID. |
| Last seen | The collection time of the newest accepted payload. |
| How often | The agent checks in every 10 minutes and sends a full report when TopFeed asks for it: every 4 hours by default, or sooner when requested on the device page. The server processes the queue in every run. |
| Disabled | There is no disabled state. A revoked or rejected agent can no longer deliver data. |
| Ownership | Always treated as corporate. |

The cross-system IDs are what makes the push agent valuable for matching: one agent record can tie the Intune, CrowdStrike, Active Directory and Splashtop records of the same machine together without relying on names.

Details: [Push agent](agent.md) and [Enrolment and approval](agent-enrolment.md).

## Active Directory

| | |
| --- | --- |
| Connection | Simple bind over LDAPS (port 636, default), StartTLS (port 389) or, if you choose it, unencrypted LDAP (port 389). Without encryption the bind password crosses the network in clear text, and domain controllers that require LDAP signing refuse the bind. Only bind and search are used: TopFeed never writes to Active Directory. |
| What is read | Computer accounts below the base DN, in pages of 1'000 and without an upper limit, with the filter `(objectCategory=computer)` unless you set another one. The base DN can be the domain root: the references Active Directory then adds to other partitions (`CN=Configuration`, `DC=DomainDnsZones`, `DC=ForestDnsZones`) are skipped and never followed, so the bind password is only ever sent to the configured domain controller. A domain controller that does not hold the base DN and only points to another server is reported as an error. Attributes: `objectGUID`, `cn`, `dNSHostName`, `operatingSystem`, `operatingSystemVersion`, `lastLogonTimestamp`, `pwdLastSet`, `userAccountControl`, `distinguishedName`, `whenChanged`, `description`. |
| Record ID | `objectGUID` |
| Identifiers for matching | The object GUID (same ID space as the Entra device ID for hybrid joined devices) and the hostname. No serial, no MAC. |
| Last seen | The later of `lastLogonTimestamp` and `pwdLastSet`. Both are coarse: Active Directory replicates `lastLogonTimestamp` with a delay of up to about two weeks. This is why the staleness timeout for Active Directory is 45 days. |
| Disabled | The account is disabled (`userAccountControl` bit `0x2`). |
| Link | Through the object GUID reported by a push agent or Intune, otherwise by name only. |

Settings: `server`, `port`, `baseDn`, `filter`, `bindDn`, `password`, `searchTimeoutMinutes` (default 30: a run whose search takes longer fails with a clear message instead of hanging; connecting, StartTLS and signing in together may take 30 seconds, and so may the check of the search base in "Test connection").

## Intune

| | |
| --- | --- |
| Connection | Microsoft Graph v1.0 with an app registration (certificate or client secret). |
| Permissions | Graph application permission `DeviceManagementManagedDevices.Read.All`, with admin consent. For software also `DeviceManagementConfiguration.ReadWrite.All` (the narrowest permission Microsoft lists for report exports). TopFeed reaches `login.microsoftonline.com`, `graph.microsoft.com` and, for the software report, Microsoft's storage (`*.blob.core.windows.net`). The steps are on the Integrations page under "How to set it up with least privilege". |
| What is read | `deviceManagement/managedDevices` with a fixed list of properties: device name, serial number, manufacturer, model, OS and version, primary user, compliance state, encryption state, ownership, Wi-Fi and Ethernet MAC, Entra device ID, last sync time, IMEI for mobile devices. A few optional properties are requested and dropped if Graph rejects them. |
| Record ID | The Intune managed device ID. |
| Identifiers for matching | Intune device ID, Entra device ID, serial number (IMEI as a fallback for mobile devices), hostname. The Wi-Fi MAC is stored but does not seed MAC matching. |
| Last seen | Last sync time. |
| Disabled | Management states `retirePending`, `retireIssued`, `wipePending`, `wipeIssued`, `wiped`. |
| Ownership | `company` or `personal`. Personal devices are out of scope and never linked. |
| Software | Optional (`includeSoftware`). Read through the Intune reports export `AppInvRawData`, with a timeout of 15 minutes by default. |
| Notes | Optional (`includeNotes`, off by default). The notes from the device's properties become the field `description` and win over the description in Active Directory. Graph returns notes only for one device at a time, so TopFeed asks for them in batches of 20: about 50 more calls per 1'000 devices in every run, with no further permission. Personal devices are left out. When notes cannot be read, the run shows a warning and the last known notes stay. |

Settings: `tenantId`, `clientId`, `certificatePath`, `certificateThumbprint`, `certificatePassword`, `clientSecret`, `includeSoftware`, `softwareReportTimeoutMinutes`, `includeNotes`.

## CrowdStrike Falcon

| | |
| --- | --- |
| Connection | Falcon API with OAuth2 client credentials. Base URL `https://api.crowdstrike.com` unless set otherwise. |
| What is read | All hosts (scroll query for IDs, then host details): hostname, serial number, manufacturer, model, OS version and build, MAC and IP addresses, last logged-on user, last seen. |
| Record ID | The Falcon agent ID (AID). |
| Identifiers for matching | AID, serial number, hostname. |
| Last seen | The sensor's last-seen time. |
| Disabled | The host is hidden in Falcon. Hidden hosts are queried separately. If that query fails, the result is marked incomplete, so no record is deleted in that run. |
| Software | Optional (`includeSoftware`), through Falcon Discover applications, with an optional filter (`softwareFilter`). With a filter the list counts as a part of what is installed: applications are added and updated, but nothing is removed from a device because the filter leaves it out. Without a filter the list counts as complete. |

Settings: `baseUrl`, `clientId`, `clientSecret`, `includeSoftware`, `softwareFilter`.

## SentinelOne

| | |
| --- | --- |
| Connection | Management API 2.1 of your console (`https://<console>/web/api/v2.1/`) with the API token of a service user. Only GET requests are sent. |
| Permissions | The role **Viewer** on the account or sites to read. The token expires on the date chosen when it was created: reading then fails with HTTP 401 and the "Sync failure" alert follows. |
| What is read | All agents, in pages of 500: computer name, serial number, model, operating system, domain, processor, memory, network interfaces with MAC and IP addresses, agent version, site, last active date. The model often arrives as "Vendor - Model"; the vendor is split off only if TopFeed knows it. |
| Record ID | The agent ID. A reinstalled agent has a new one and is linked again by its serial number. |
| Identifiers for matching | Agent ID, serial number, hostname. The type of a network interface is unknown, so its MAC address alone never links. |
| Last seen | The agent's last active date. |
| Disabled | Not used. SentinelOne can decommission agents by itself when they are offline for a while, so this says no more than the last active date. Decommissioned agents keep their record, marked in the sources grid; "Decommissioned agents: Leave out" drops them. They are queried separately. If that query fails, the result is marked incomplete, so no record is deleted in that run. Uninstalled agents are left out. |
| Software | Optional (`includeSoftware`), one request per agent in every run, 4 at a time. After 5 failed requests the rest is skipped with a warning, and the last known software stays. |

The last logged-on user is not taken over: SentinelOne reports it without its domain, and the value in TOPdesk would change between two spellings.

Settings: `baseUrl`, `apiToken`, `decommissioned` (`keep`, the default, or `leave_out`), `includeSoftware`.

!!! warning "Not tested against a real console"
    Requests and field names follow public integrations with SentinelOne, because its API reference is only available in the console. Use "Test connection" and check the first records on the Devices page.

## Tenable OT Security

Formerly Tenable.ot. Tenable Vulnerability Management and Security Center are not supported.

| | |
| --- | --- |
| Connection | GraphQL API of the console (`https://<console>/graphql`) with an API key, on the Industrial Core Platform or the Enterprise Manager. Only queries are sent. |
| Permissions | An API key of a user with the role **Read Only**. A key is valid for at most 365 days. |
| What is read | All assets that are not hidden, in pages of 200: name, type, vendor, model, serial number, operating system, firmware version, description, location, Purdue level, criticality, network interfaces with MAC and IP addresses, last seen. Not findings, risk scores or events. |
| Left out | Modules in a rack (backplane, power supply, I/O, communication) unless `includeModules` is on. With `assets` set to `ot`, everything Tenable files under network assets: computers, servers and network devices. |
| Record ID | The asset ID in Tenable OT Security. |
| Identifiers for matching | Serial number, or the same name together with the same MAC address. The same name alone is only a suggestion that waits on the Devices page (tab Needs a decision), as for Splashtop: names here are often labels. An asset listed under its IP address has no name. |
| Last seen | When Tenable last saw the asset on the network. |
| Disabled | Not available. |
| Extra fields | `firmware_version`, `ot_asset_type`, `purdue_level` (0 to 4), `criticality` and `location`. |

**What a device is.** Tenable's asset type decides between three types of their own, **OT device** (controllers, HMIs, field devices), **Network device** and **IoT device** (printers, cameras, UPS), and the usual computer, server, phone and tablet. Tenable derives it from network traffic, so it counts only while no other source reports an operating system for the device: a computer with an agent is never turned into a controller.

**Add a template first.** The default routing knows no rule for the three types, so TopFeed would suggest the fallback template (Computer) for a controller. Add a template and rules such as "Type (TopFeed) is OT device" under [template routing](configuration.md#template-routing) before you create assets.

Settings: `baseUrl`, `apiKey`, `assets` (`all`, the default, or `ot`), `includeModules`. If the console has a certificate of your own CA, upload the root under Certificates.

!!! warning "Not tested against a real console"
    The query follows Tenable's published API schema. An older version that does not know a field refuses the whole query, and "Test connection" does not ask for every field: check the first run too.

## Splashtop

| | |
| --- | --- |
| Connection | One of three: a **Splashtop On-Prem gateway** (its Open API, signed in with an API client: `POST /api/oauth/v1/token` with the client ID and secret, then a bearer token valid for up to 24 hours), the **Splashtop cloud** Open API with a token, or a CSV export read from a file path. The CSV may be separated by commas, semicolons or tabs (taken from the header line). A file whose rows cannot be read (other separator, no ID column) makes the run fail instead of counting as an empty list. |
| What is read | Gateway: all computers from `GET /api/open/v1/computers` (UUID, host name, status, platform, MAC and private IP addresses) and, unless switched off, the inventory from `POST /api/open/v1/computers/inventory` in batches of 1'000: serial number, manufacturer, model, operating system, domain, last logged-on user, processor, memory and drives, as far as the gateway sends them. Software is not read. The serial number is the one in the BIOS ("BIOS Serial Number" in the web console), else the one of the computer as a whole, never the one of the motherboard. Where the model is empty, the product number is used. The last logged-on user and the OS version and build are used only if the inventory is at most 30 days old. The gateway lists the IP addresses of a computer without saying which adapter has which. With several adapters they are therefore one value of the device, "IP addresses (Splashtop)". "Test connection" says how many of the first 100 computers have which details and how old they are. If a detail is missing on all of them, it lists the names of the fields the gateway sent, without values. Cloud and CSV: name, Splashtop ID, online state and last-online time. |
| Record ID | Gateway: the computer's UUID. Cloud and CSV: the Splashtop computer ID. |
| Identifiers for matching | Splashtop ID, hostname and, from the gateway's inventory, the serial number with the manufacturer. **A Splashtop computer is linked automatically** by its serial number, by the same name together with the same MAC address, or by the Splashtop ID if a push agent on the device reports it. A MAC address known on several devices (a docking station) does not count. The address of a VMware virtual machine counts if vCenter reports it for that device. The same name alone is only a suggestion: it waits on the Devices page (tab Needs a decision) until someone confirms it. |
| Last seen | Now if the computer is online (gateway: `online` or `connected`). Otherwise the last-online time (cloud and CSV) or the date of the inventory (gateway), but never earlier than when TopFeed last saw it online. |
| Duplicates | Several computers with the same serial number raise the alert "Duplicate serial number in Splashtop". TopFeed keeps using the same one and changes to another only after that one has been seen for a week longer, so values do not flip. |
| Incomplete | The gateway lists at most 4'096 computers and has no paging. A list of exactly that size may be cut off, so the run is marked incomplete and no record is removed. If the inventory cannot be read, the computers are read without serial numbers and the run shows a warning. |
| Disabled | Not available. |
| Role | A source like the others: it follows the source order under Rules (last by default) and counts for "last seen". Its inventory counts by the date it was reported (see [merging](merging.md#stale-sources)). |

Settings: `deployment` (`cloud`, the default, or `onprem`). Gateway: `gatewayUrl`, `clientId`, `clientSecret`, `readInventory` (default on). Cloud: `baseUrl` (default `https://webapi.splashtop.com`), `teamId`, `pathTemplate` (default `/api/open/v1/teams/{teamId}/computers?page={page}&per_page={pageSize}`), `pageSize` (default 100), `apiToken`. Both: `csvPath`.

!!! warning "Barely tested against a real gateway, never against the cloud"
    The gateway's paths and field names come from Splashtop's On-Prem API reference (version 3.38). "Test connection" worked on a real gateway (3.42); reading the serial numbers and the hardware is not confirmed yet. Splashtop documents only manufacturer, model, operating system and software; TopFeed looks for the rest under likely names. The cloud's field names are assumptions; the adapter accepts several spellings per field. Use "Test connection" and check the first records on the Devices page before you rely on this source.

## vCenter

| | |
| --- | --- |
| Connection | vCenter REST API (`/api/vcenter/...`) with user name and password. Certificate validation is on by default. |
| What is read | Clusters, hosts and virtual machines. For each VM the details with the virtual disks, the guest identity (hostname, OS, IP) the guest's file systems with their used space, and the IP addresses, gateway, DNS servers and DHCP of each adapter (all only while VMware Tools run; VMware documents the network details from vCenter 7.0 U2). The names of the networks come from `/api/vcenter/network`. VMs whose name matches the exclude pattern (default `^vCLS`) are skipped. VM details are read with 4 parallel requests by default (1 to 16). Host hardware (serial, model) can be read through the SOAP API if `hostHardwareViaSoap` is on. |
| Record ID | VM: the instance UUID. Host: the managed object reference. |
| Identifiers for matching | VM: instance UUID, BIOS UUID, a serial of the form `VMware-<bytes>` derived from the BIOS UUID, MAC addresses of the virtual adapters, guest hostname. Host: serial number and hostname. |
| Last seen | VM: now if powered on. Host: now if connected. |
| Disabled | Not available. |
| Extra fields | Cluster, hypervisor host and power state. These fields come from vCenter only. They drive the relation between a VM asset and its host or cluster asset. |

If reading a single VM fails, the result is marked incomplete and no record is deleted in that run.

Settings: `baseUrl`, `username`, `password`, `validateCertificate`, `hostHardwareViaSoap`, `excludeVmNameRegex`, `parallelism`. Use an account with a read-only role, with its domain in the user name (`svc-topfeed@vsphere.local`).

**"refused the user name or password" (HTTP 401)**: the usual causes are a user name without its domain, a locked account, or a user of an external identity provider (AD FS, Entra ID, Okta), who cannot sign in with a password through the API. Use a local `vsphere.local` user then.

**"accepted the user name and password, but refuses to show ..." (HTTP 401 or 403)**: the sign-in works, but the user most likely has no role in vCenter. Add it under **Administration > Access Control > Global Permissions** with the role **Read-only** and **Propagate to children**.

## Azure

Reads virtual machines. Other Azure resources (App Services, databases, storage) are not read.

| | |
| --- | --- |
| Connection | Azure Resource Manager (`management.azure.com`) with an app registration (certificate or client secret). TopFeed lists the subscriptions the app can read and asks Azure Resource Graph for their VMs, network interfaces and disks, up to 1'000 rows per request: the number of requests hardly grows with the number of VMs. |
| Permissions | The role **Reader** on the subscriptions or on a management group, or a custom role with four read actions (without `Microsoft.Compute/disks/read` the VMs have no drives). No Graph permission. The steps are on the Integrations page under "How to set it up with least privilege". |
| What is read | VM name, size, region, resource group, subscription, tags, operating system, hostname, power state, private IP addresses, MAC addresses and the managed disks with size and kind. Not CPU and memory: Azure only gives the size, for example `Standard_D2s_v5`. |
| Record ID | The VM ID (`vmId`). It stays when the VM is moved to another resource group. |
| Identifiers for matching | The VM ID, which is the SMBIOS UUID the VM sees itself, so the push agent's record of the same VM has it too; MAC addresses of the network interfaces; hostname. Azure gives no serial number. |
| Last seen | Now if the VM is running. A VM that is off keeps the date it was last seen running. |
| Disabled | Not available. |
| Extra fields | `vm_name`, `azure_vm_size`, `azure_region`, `azure_resource_group`, `azure_subscription`, `azure_resource_id` and `power_state` (`powered_on`, `powered_off` as for vCenter). |
| Tags | Each tag becomes a value of its own: the tag `CostCenter` arrives as `azure_tag_costcenter`. Add it as a field on the [Fields](fields.md) page ("Values without a field") to map it to TOPdesk. |

**How a VM finds its asset.** With a push agent on the VM: by the VM ID. With CrowdStrike or Intune on it and the same hostname: by the name together with the MAC address. Otherwise by the name with [enough evidence](matching.md#step-3-hostname-with-evidence), or it waits as a "Possible match" for your decision, once per VM. Open ones are compared again once a day, so a VM whose CrowdStrike record arrives later links without your decision.

**What is left out.** VMs of scale sets with flexible orchestration, unless you switch them on; they come and go with the load. Those with uniform orchestration, for example AKS nodes, are never read. VMs with the tag you enter under "Leave out VMs with this tag".

**A VM that is off.** Azure reports the exact operating system and the hostname inside the VM only while it runs. What was read then stays. For a VM TopFeed never saw running, the image and the configured name are used.

**Windows 10 and 11** in Azure (Azure Virtual Desktop) count as computers, everything else as virtual servers.

**When a subscription disappears.** If the app can no longer read any subscription, the run fails and every record stays. If it loses one of several, its VMs look deleted, unless you list the subscriptions in the settings: then a listed one that cannot be read makes the run incomplete, and nothing is deleted.

Settings: `tenantId`, `clientId`, `certificatePath`, `certificateThumbprint`, `certificatePassword`, `clientSecret`, `subscriptions`, `excludeTag`, `includeScaleSets`.

!!! warning "Not tested against a real tenant"
    Requests and field names follow Microsoft's documentation. Use "Test connection", which counts the VMs, and check the first records on the Devices page.

## TOPdesk

TOPdesk is both the starting point and the target, not a source of device facts.

| | |
| --- | --- |
| Connection | HTTPS with Basic authentication (operator login and application password). |
| What is read | All assets of the mapped templates, the template field definitions and, for write-back, the current field values. |
| What is written | Field updates, new assets (only on request by an admin), software assets and their device lists, asset links between VMs and hosts, incidents. |
| Throttling | 5 requests per second and 4 parallel requests by default. On HTTP 429 the client waits (at most 60 seconds per wait) and retries up to 5 times. While it waits, the other requests to the same TOPdesk wait too. |
| Asset lists | Read page by page until TOPdesk returns an empty page, so a page size that TOPdesk caps below `pageSize` loses nothing. If TOPdesk returns the same page twice, the read fails instead of passing off a part of the inventory as all of it. A field that TOPdesk refuses in the list is left out with a warning in the log; the other fields are still read. |

Settings: `baseUrl`, `username`, `applicationPassword`, `requestsPerSecond`, `maxConcurrency`, `pageSize`, `assetFields`, `archiveReasonId`. The status field is chosen on the TOPdesk mapping page.

!!! warning "Unverified"
    The TOPdesk client contains about a dozen assumptions about the Asset Management API. See [Status and known limitations](status.md#topdesk-api-assumptions).

## Demo data

Every integration has a "Demo data" switch. With it on, the integration does not contact the real system and delivers a generated fleet instead: 120 clients named `nb-1000` and up or `pc-1000` and up, 6 mobile devices, 3 ESXi hosts `esx-01` to `esx-03`, 18 virtual machines and one bare-metal server. The fleet contains deliberate problem cases: an unknown device, a device with a dummy serial number, a retired device that is still active, an asset that exists only in TOPdesk, a device that has been inactive for 95 days, two assets with the same serial number, a personal phone and an unknown VM.

In the Production environment you cannot switch demo data on for an integration. You can only switch it off.
