# Admin UI guide

The admin UI is a Blazor Server application. You reach it at the server address, for example `https://topfeed.example.com`.

## Signing in

- **First start.** While no administrator exists, every address leads to the setup form at `/setup`. Choose the user name and the password there within 5 minutes after the start. See [Deployment](deployment.md#first-start-the-administrator).
- **Sign-in** is at `/login` with the user name and password of the local administrator. If Entra ID is configured, the page also offers "Sign in with Microsoft".
- After 5 failed attempts in a row, sign-in is locked for 5 minutes.

## Roles

| Role | Can do |
| --- | --- |
| Viewer (`TopFeed.Viewer`) | See every page. All inputs are read-only and a notice says so. Only available to Entra ID users. |
| Admin (`TopFeed.Admin`) | Change settings, decide candidates, link and unlink, approve agents, manage keys, start runs. The local administrator is always an admin. |

## Layout

The header shows a **Dry run** pill while the global dry run is on, a light and dark theme toggle and the signed-in user. Select the user name to open the **Account** page. Settings pages have a save bar at the bottom: nothing is stored until you choose **Save**, and **Discard** drops your edits.

Navigation:

| Section | Pages |
| --- | --- |
| Overview | Dashboard |
| Inventory | Devices, Software catalog, Explore |
| Operations | Alerts, Changes, Sync runs |
| Push agent | Deployment, Approvals, Extensions |
| Settings | Integrations, TOPdesk mapping, Rules, Fields, Notifications, Dry run |
| System | API keys, Certificates, Syslog, Audit log, Reset |

Hold the mouse over a button, badge, number or column header, or move to it with the keyboard, to see what it means or does.

## Dashboard

Path `/`. The starting point.

- Counters: Devices, Unknown devices, Open candidates, Open alerts, Pending changes. Each leads to its page; the unknown devices and candidates lead to the matching tab of the Devices page.
- **Automatic writes are paused**: shown while a [write review](dry-run.md#reviewing-automatic-writes) is open, with its summary, **See the changes** and, for admins, **Approve once**.
- **Integration health**: per integration the last successful read, the record count and the last error.
- **Recent runs** with status.
- **Run sync now** (admin): starts a manual run that reads all enabled sources.
- **Sync is running**: while a sync runs, also a scheduled one, the page shows what it does now ("Reading Intune (source 3 of 7)", "Updating software: 340 of 2'000"), for how long it has been running and a bar. The percentage is an estimate from how long each step took in earlier runs: it can jump, and the first run after an update guesses. The figures of the page reload when the sync ends.

## Devices

Path `/inventory`. Four tabs: **In TOPdesk** (one row per TOPdesk hardware asset, described here), and **Needs a decision**, **Not in TOPdesk** and **Out of scope** for the machines that are not linked to an asset (see below).

Filters:

| Filter | Use |
| --- | --- |
| Search | Name, hostname, serial number |
| Type | Computer, Server, Phone, Tablet |
| Template | One of the hardware templates, or "In the wrong template" for assets a flagging routing rule puts in another template. Shown when there is more than one template. |
| Class | Physical, virtual, server, mobile |
| Activity | Active, Inactive (no fresh data within the inactivity threshold, or a source reports the device as disabled), No source. Set by the alert step of each sync run, see [limitations](status.md#behaviour-you-might-not-expect). |
| Reported by | Devices that a chosen source knows |
| Not reported by | Devices that a chosen source does not know, for example "not reported by CrowdStrike" |
| Coverage | "With sources" or "Only in TOPdesk" |
| Server type, Server role | For servers |

"Not reported by" is the quickest way to find gaps, for example computers without a push agent.

Columns: the asset name, the hostname, the asset ID, the type, the TOPdesk status, the activity, when the device was last seen and the sources that report it.

- **Hostname** is the merged value of the sources. If no source reports one, the hostname in TOPdesk is shown in grey.
- **Columns** (top right) hides columns and adds any merged value, for example the serial number, the model or the primary user. The choice is kept per user and applies in every browser; "Reset to default" brings back the standard columns.
- Click a column title to sort. Numbers sort by size, and devices without a value come last.

### Device page

Path `/inventory/{id}`. The top shows the essentials: asset name, template, status, last seen, sources.

Devices with a push agent have a **Push agent** panel: agent version (and whether a newer one is available), last check-in, last full report, when the next report is expected, whether and how the agent replaces itself ("Replaces itself": with TopFeed's signature, over a verified connection only, or not at all, with what to do) and which server address the agent used. Admins can **Request data now** (the agent reports at its next check-in), switch to **Report on every check-in for 2 hours** (for example while testing a script in custom.d; it switches back by itself) and **Update the agent** (not offered when the agent cannot update itself or the device does not allow updates from TopFeed). "Updates from TopFeed" and "Extensions" show what the device allows (install options, agent 1.5), "Accounts and access" whether the agent sends them (agent 1.8). See [Schedule and check-in](agent.md#schedule-and-check-in).

| Tab | Content |
| --- | --- |
| Properties | Every merged field with its value, the source that supplied it and the [reason](merging.md#the-reason-column). |
| Sources | The linked records. Per record: integration, last seen, how it was linked, confidence, whether it is weak or superseded. Opening a record shows its values and the match evidence; where value rules changed a value, also the value "as sent". Admins can **unlink** a record or **link** another one. |
| Network | Adapters with MAC and IP addresses, gateway, DNS servers, DHCP and the vCenter network, one row per MAC address with all sources that report it, and whether the address is used for matching. |
| Drives | The built-in drives with model, type, size, used space and encryption, and how full each volume is. From one source: see [the Drives grid](configuration.md#the-drives-grid). |
| Accounts and access | From the push agent when it collects them: how the device can be reached (Remote Desktop, SSH, WinRM, firewall, Screen Sharing), the local accounts with last logon and password settings, the groups that give rights, the user profiles and the SSH keys with their fingerprints. Notes say when a list was cut or something could not be read. See [Accounts and access](agent.md#accounts-and-access). |
| Software | The effective software list with version, status (installed, or no longer reported and waiting to be removed) and reporting source. |
| Relations | Host or cluster of a virtual machine, VMs of a host. |
| History | The pending changes in TOPdesk for this device (if any), field changes over time with old value, new value and source, and the TOPdesk changes TopFeed wrote or planned. |
| Alerts | Alerts of this device. |

### Machines not linked to an asset

The other tabs of the Devices page (path `/inventory/review`) list machines that a source reports but that TopFeed could not link to a TOPdesk asset on its own. Records that belong to the same machine are grouped into one row.

| Tab | Meaning |
| --- | --- |
| Needs a decision | A likely asset in TOPdesk that needs confirmation (for example a hostname match without supporting evidence), or identifiers that point to more than one asset (a conflict). The column "State" tells which. |
| Not in TOPdesk | No asset matches. Support usually creates it, and the records link by themselves in the next sync. |
| Out of scope | Records TopFeed leaves out on purpose, for example personal phones. Nothing to do. |

Opening a machine shows its values, its records, its software (already in the software catalog, see [Software inventory](software.md)) and, for a likely asset or a conflict, the assets with the evidence and points. Actions:

- **Link to this asset** for one of the proposed assets: all records of the machine are linked to it
- **Link all records** to an asset you search for, or **Link** a single record
- **Create asset** in TOPdesk with the template [template routing](configuration.md#template-routing) chooses (respects dry run). The template can be changed; values typed for fields that the other template also has are kept. Dropdown fields offer the known options of the TOPdesk field; a value without a matching option is shown as a note and left empty.
- **None of these assets**: closes the decision and leaves the records unlinked
- **Ignore this serial number**, when the group only exists because of a meaningless serial

The old addresses `/review`, `/unknown-devices` and `/mappings` open these tabs. See [Matching](matching.md#candidates-and-conflicts).

## Software catalog

Path `/software`. Two tabs.

**Products.** All products found, with publisher, number of versions and devices. **Not in TOPdesk** counts the machines that report the product but have no TOPdesk asset yet (for example a push agent approved without creating its asset): their software is in the catalog at once, and the TOPdesk software asset lists them once their asset exists. Opening a product shows the versions and the devices. **Track in TOPdesk** decides whether software assets are maintained for the product. The version granularity is set here too.

**Names and settings.** Product name aliases, publisher names ("publisher contains ... is stored as ...") and exclusion patterns, added to the built-in lists. Below them, when software goes to TOPdesk: the minimum number of devices for software only push agents report, after how long software no device reports counts as unused, and whether such software is archived or deleted in TOPdesk ([Software no device has any more](software.md#software-no-device-has-any-more)). See [Software inventory](software.md).

## Explore

Path `/explore`. Filter, group and chart the TOPdesk assets and their software, export to CSV or Excel, share a link or save a view. See [Explore](explore.md).

## Agent approvals

Path `/agent-approvals`. Tabs **Waiting**, **Approved**, **Rejected**, **Revoked**.

A waiting request shows what the agent states about its machine, any warning, and under "Would write to" what approval would lead to. Actions: **Approve** (optional note, optional "Create the TOPdesk asset in the next sync run"), **Reject**, and on approved agents **Revoke access**. A newer request of the same device replaces the older waiting one when it comes from the same address (Revoked tab, "replaced by a newer request from the same device"). From a different address both stay waiting, each with a warning. A decision on one settles the others. See [Enrolment and approval](agent-enrolment.md).

## Alerts

Path `/alerts`. Filter by text, type and status. Actions per alert: **Acknowledge**, **Resolve**, **Reopen**, **Mute** for a number of days. See [Alerts and notifications](alerts.md).

## Changes

Path `/changes`. What TopFeed changes in TOPdesk, in dry run and live.

- A banner says whether TopFeed writes (live, dry run, writes paused, approved), with a link to the dry run settings.
- **Writes paused for review**: the review summary and, for admins, **Approve once** (also on the Dashboard).
- **Pending changes** tab: what TopFeed would change in TOPdesk now, one entry per change, with why it is still pending, filters, a before and after view and **Export CSV**.
- **History** tab: the planned, executed and failed actions per sync run, with filters, a before and after view and **Export CSV**. It opens with the newest sync run; runs that planned nothing are listed as "no changes".

## Dry run

Path `/dry-run`, under Settings.

- The global switch. Turning it off asks for confirmation with a "Go live" button.
- "Keep in dry run when live": one switch per kind of change.
- The sources and whether each is in dry run.

See [Dry run](dry-run.md).

## Sync runs

Path `/runs`. Every run with start, duration, trigger, status and counters. Opening a run shows its log, including the error of a failed source. Filters by result and integration. While a sync runs, the top of the page shows its current step and a progress bar, as on the Dashboard.

## Integrations

Path `/integrations`. A table of all integrations with three switches each: **On**, **Dry run**, **Demo data**.

- **Add** or edit an integration in the side panel. The fields depend on the type (for Splashtop also on cloud or On-Prem gateway). Secrets are write-only.
- **How to set it up with least privilege**, in the side panel: per type the account or app registration to create, the exact rights and the addresses TopFeed must reach. Open when you add an integration.
- **Test connection** checks the credentials without storing data. Not available for the push agent.
- **Sync now** starts a manual run that reads only this integration.
- **Delete** removes the integration. Records it already delivered stay in the database.

Switching "Dry run" off asks for confirmation. See the [configuration reference](configuration.md#integrations).

## TOPdesk mapping

Path `/topdesk-mapping`. Four tabs.

- **Templates**: the hardware templates TopFeed reads, the fallback template and the software template.
- **Template routing**: which template a device belongs in, with **Try the routing**. See [Template routing](configuration.md#template-routing).
- **Field mapping**: per hardware template, which TopFeed value goes to which TOPdesk field, what happens when the field was changed in TOPdesk, and value translations for dropdown fields. **Copy fields** takes the fields of another template.
- **Special fields**: exclude from sync, mute alerts until, serial number, hostname, the optional sources grid, the software fields, and the optional links between software and devices.

**Reload fields from TOPdesk** reads the templates and their fields so that you can pick them from lists. If TOPdesk cannot be reached you can still type field IDs by hand.

## Rules

Path `/rules`. Four tabs: **Source priority** (default order, per-field order and mode, staleness timeouts), **Matching** (thresholds, points, time windows, ignore lists, shared MAC addresses), **Inactivity** (thresholds and status lists), **Virtual machines** (which asset a VM is linked to, and how long its placement must be stable). Every number shows its default. See the [configuration reference](configuration.md#rules).

## Fields

Path `/fields`. Two tabs: **Custom fields** (your own fields, and the values agents send without a field, with **Add as field**) and **Value rules** (rules that change the values of the sources before merging, with **Try a value** per rule and **Try the rules** on the stored records). See [Custom fields and value rules](fields.md).

## Extensions

Path `/extensions`. Scripts the push agents run on the devices that allow extensions, with their values sent as custom fields. Per extension: name, platform, description, on or off, all devices of the platform or only listed device names (with the devices that match), and the script. The page counts the devices that run extensions. Changes reach the agents at their next check-in. See [Extensions](agent.md#extensions).

## Notifications

Path `/notifications`. Three tabs: **Alert types** (on, channel, recipients, digest), **Recipient groups**, **E-mail and incidents** (mail server, digest hour, incident category and operator group, test e-mail).

## Agent deployment

Path `/agent`. Two tabs. **Install**, step by step: choose whether devices need approval or use an enrollment key, check the server address, decide whether the agents accept an untrusted server certificate (the switch is on while the server uses its self-signed certificate), choose what TopFeed may do on the device (updates started by TopFeed, extensions, collecting accounts and access; all off by default), then copy the install command or download the script for Windows or for Linux and macOS. "Roll out to many devices" offers ready-made files with step-by-step instructions: an install script for Intune and group policy, a detection and remediation pair for Intune Remediations, a shell script for macOS and an Ansible playbook (see [Roll out to many devices](agent.md#roll-out-to-many-devices)). **Schedule and updates**: "Report schedule" sets how often the agents send a full report and how often they check in, and whether older agents update themselves; it also shows the script version and how many agents run an older one. "Accounts and access" switches on whether TopFeed takes them from the agents and counts the agents whose device allows it (see [Accounts and access](agent.md#accounts-and-access)). "Signing key" shows the key TopFeed signs the agent script and its check-in answers with (ID, fingerprint, creation), how many agents trust it, an older key or a key TopFeed does not have, and lets admins create a new key after a confirmation (see [Signed updates and answers](agent.md#signed-updates-and-answers)). Under "Server address" you add further addresses (for example a reverse proxy) and choose the one the commands use. The install section also has the update commands. "Own values" explains how scripts in the agent's custom.d folder send further values. A banner shows how many devices wait for approval.

## API keys

Path `/api-keys`. Create and revoke keys. A key has a name and a purpose: enrollment of push agents, or monitoring. The key is shown once after creation. The list shows only how the key starts, when it was created and when it was last used.

## Certificates

Path `/certificates`. Changes here apply at once, without a restart. Viewers see the certificate and the list of authorities, admins also the actions.

**Server certificate.** The certificate the server presents for HTTPS: type (self-signed or uploaded), issued to and by, the names it is valid for, validity with days left, SHA-256 fingerprint, chain, and who installed it when. A notice warns while the certificate is self-signed, when an uploaded certificate has less than 30 days left, and when it has expired. If built-in HTTPS is switched off, the page says so instead.

**Request a certificate.** Enter the host name, optional further names or IP addresses, organisation details and the key size (RSA 2048, 3072 or 4096 bit). TopFeed creates the private key and a signing request (CSR) that you copy or download and hand to your certificate authority. The request stays on the page until you upload the issued certificate or discard the request. Discarding also deletes its key.

**Upload a certificate.** One of:

- a `.pfx` or `.p12` file and its password
- the certificate as PEM, `.cer`, `.crt` or `.p7b` (with the intermediate certificates if you have them) plus its private key as a PEM file, with the password if the key is encrypted
- the certificate that was issued for the signing request above, without a key

A confirmation is asked before the current certificate is replaced. Uploaded certificates are not renewed automatically; the alert "Certificate expires" announces the end 30 days ahead.

**Self-signed certificate.** Go back to a certificate TopFeed creates and renews itself, optionally for further names.

**Trusted certificate authorities.** Add the root certificate of your company PKI (and intermediate certificates, if a server does not send them) so that TopFeed accepts internal systems when it connects to them. The list shows name, kind (root or intermediate), expiry, fingerprint and who added it. See [Security](security.md#trusted-certificate-authorities).

## Account

Path `/account`, reached through the user name in the header.

- **Change password** for the local administrator: current password, new password twice, at least 12 characters. The change ends all sessions of the account, including this one: the page goes to the sign-in form. Users signed in through Entra ID change their password there.
- **Sign out.** For an Entra ID user this also signs out at Microsoft.

## Syslog

Path `/syslog`. Sends the audit log, alerts and errors to a syslog server, for example a SIEM. Off by default; changes apply at once and are in the audit log. See [Syslog](deployment.md#syslog).

- **Syslog server**: on or off, server name or IP address, protocol (UDP, TCP, TLS), port (empty: 514, with TLS 6514), facility (local0 by default) and the server name the messages carry (empty: the name of the machine or container).
- **What TopFeed sends**: audit log, alerts, errors, and optionally warnings.
- **Test and status**: "Send test message" sends one message with the settings on the page, also before you save them; over UDP it cannot tell whether it arrived. Below: messages sent since the start, the last one, how many wait, how many were dropped, and the last error.

## Audit log

Path `/audit`. Every settings change and every manual decision with time, user, area and a before and after comparison. Filters by area, user and text. Secrets are masked.

## Reset

Path `/reset`, for admins (viewers only see what is stored). It starts TopFeed again. Nothing is changed or deleted in TOPdesk. A reset cannot be undone, so take the backup the page shows first. It asks you to type `RESET`, waits for a running sync, and happens completely or not at all. The audit log says who did it.

**Reset the data.** TopFeed forgets what it collected and keeps its settings.

| | |
| --- | --- |
| Cleared | Devices, source records and all links between them (also the ones you confirmed or removed by hand), software versions, alerts, sync runs, changes, history, waiting agent reports |
| Kept | Integrations with their passwords, TOPdesk mapping, rules, fields, notifications, software that is not tracked, approved agents, enrollment and API keys, extensions, certificates, the administrator, saved views, syslog forwarding, the audit log |
| Afterwards | All integrations are off and dry run is on. Check the settings, switch the integrations on, start a sync, look at the planned changes, then go live. |

TOPdesk assets are found again by serial number, MAC address and name as at the first sync, and existing software assets are [used again](software.md#software-assets-in-topdesk). Agents from version 1.3 send everything again at their next check-in, older ones with their next report.

You can tick more to reset at the same time:

| Choice | What else goes |
| --- | --- |
| TOPdesk connection and mapping | The TOPdesk integration, templates and fields, the Asset-ID counters and the archiving reason. For [moving to another TOPdesk](faq.md#how-do-i-move-to-another-topdesk). |
| Other integrations | All other integrations with addresses and passwords, the push agent integration included |
| Rules and fields | Rules, software settings, own fields and value rules go back to the defaults; software that is not tracked is tracked again |
| Notifications | Mail server, recipients and templates |
| Agents and enrollment keys | Approvals, enrollment keys, extensions and agent settings. Installed agents register again and wait for approval. Monitoring keys stay. |

**Reset everything.** Empties the whole database: also every setting, the certificates with the private key, the administrator, the key that signs agent updates and the audit log. What stays is outside the database: the settings in the compose file or `.env`, and the backup files. TopFeed then stops, and the restart policy of the container starts it again (without one, start it by hand). Open it at once: as after the installation, whoever comes first chooses the administrator password, within 5 minutes. Run the install command on the devices again, because the installed agents trust the old certificate and key.
