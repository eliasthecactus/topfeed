# Software

TopFeed builds one **effective software list** per device from all sources that report software, and maintains a catalog of software assets in TOPdesk.

## Who reports software

| Source | How | Notes |
| --- | --- | --- |
| Push agent | Windows: uninstall entries of the machine and of logged-on users, plus Store apps. Linux: the package manager (dpkg, rpm, pacman or apk), plus snap and flatpak. On Debian and Ubuntu, agents before 1.9 also list packages that were removed without their configuration files. macOS: application bundles, without the ones from the OS vendor. | The most complete list. At most 5'000 entries per report. |
| Intune | Report export of discovered apps | Optional, switch `includeSoftware` on the integration. |
| CrowdStrike | Falcon Discover applications | Optional, switch `includeSoftware` on the integration. |
| SentinelOne | Installed applications of each agent | Optional, switch `includeSoftware` on the integration. One request per agent. |

Active Directory, Splashtop, Tenable OT Security and the vCenter adapter report no software. vCenter appears in the tie order below only because the order covers all sources with hardware data.

## From raw entries to products

Each raw entry goes through four steps.

**1. Exclusions.** Entries that are noise are dropped: Visual C++ redistributables, .NET and ASP.NET Core runtimes, VBScript (also under the short names CrowdStrike gives them: "Visual c++", ".Net Framework", "Vbscript"), Windows updates, drivers, built-in Windows Store apps (system apps, codecs such as the HEVC and AV1 video extensions, Cortana), the Zoom installer that some sources list next to the client, and on Linux what belongs to the system itself: libraries, fonts, kernel images, development files and the basic tools of every installation (`zlib1g`, `zip`, `tar`, `systemd`). Programs worth tracking such as `openssh-server`, `openssl`, `sudo`, `curl` and `python3` stay. A Store app is checked by its name and by its package family name. You can add your own exclusions on the **Software catalog** page under "Names and exclusions": by title, or by publisher ("Excluded publishers").

**2. Publisher name.** Known variants are unified, for example "Microsoft Corporation" becomes "Microsoft", "Google LLC" becomes "Google", "Zoom Video Communications, Inc." and "Zoom Communications, Inc." become "Zoom", "Advanced Micro Devices, Inc." becomes "AMD", and the author name that 7-Zip reports as publisher becomes "7-Zip". A Store app's publisher given as a certificate subject ("CN=Contoso Ltd., O=Contoso Ltd., C=CH") becomes its organisation, "Contoso Ltd.".

Debian and Ubuntu packages name their maintainer with a mail address. TopFeed never keeps the address: for a maintainer at debian.org or ubuntu.com the publisher is "Debian" or "Ubuntu", otherwise it is the name in front of the address ("Docker" from `Docker <support@docker.com>`). To leave out everything a distribution ships, add `^(Debian|Ubuntu)$` under "Excluded publishers".

When you add a publisher name on the **Software catalog** page, the products already in the catalog get it in the next sync run, and those that then have the same name and publisher are merged.

**3. Product name.** Install scope notes ("(current user)", "(all users)", "- (remove only)"), architecture markers, language suffixes, a trailing version number and "Update N" are removed. Architecture markers are found with and without a hyphen ("64-bit", "64bit"). "7-Zip 24.08 (x64)", "7-Zip 23.01 (x64 edition)" and "DBeaver 25.0.5 (current user)" become "7-Zip" and "DBeaver". An entry that reports no version of its own takes the one from its name ("2.0.0" from "Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)"); without one there either, the version is "unknown".

The push agent (Windows, from 1.5.4) reports a Store app with the name and publisher from its manifest ("HEVC Video Extensions", "Microsoft Corporation"). Older agents report the package name ("Microsoft.HEVCVideoExtension") without a publisher. A product keeps its key either way; its name and publisher in the catalog are updated when a better one is reported: a missing publisher is filled in, a package name gives way to a readable one, and a name the current rules would clean, or that is the current name plus a leftover of earlier rules ("7-Zip 23.01 ( edition)"), is replaced.

**A year in the name.** A year at the end of a name is left out when the version starts with the same year: "Contoso Plan 2024" in version 2024.0.3 and "Contoso Plan 2025" in version 2025.1.0 are two versions of "Contoso Plan", and "Anaconda3 2022.05 (Python 3.9.12 64-bit)" is version 2022.05 of "Anaconda3". A machine with both years has both versions. Where the version counts differently the year stays in the name, as the version alone does not say it for certain: "AutoCAD 2025" has version 25.0, but so do other products that count in another way. "Allplan 2025" in version 25.0 also keeps its year. To see all years of such a program as one product, give them the same product name on the [Software catalog page](#the-software-catalog-page). Products the catalog already holds by year are merged in the next sync run, except one you set to not tracked.

**4. Product key.** The key decides whether two entries are the same product:

| Priority | Key | Example |
| --- | --- | --- |
| 1 | MSI upgrade code | `msi:23170f69-...` (lower case, without braces) |
| 2 | Package family name (Store apps) | `appx:contoso.app_8wekyb3d8bbwe` |
| 3 | Publisher and cleaned name | `name:7-zip|7-zip` |

**The legal form does not count.** For the comparison the legal form at the end of a publisher is left out: "TE-SYSTEMS" and "TE-SYSTEMS GmbH", or "Zed Industries" and "Zed Industries, Inc.", are the same publisher. The catalog and TOPdesk show the publisher as it was reported.

**Short and long publisher names.** CrowdStrike often reports only the short name: "Wireshark" where the agent reports "The Wireshark developer community, https://www.wireshark.org", or "Cisco" for "Cisco Systems, Inc.". For the comparison these parts of a publisher are left out as well, as long as one word remains:

- a web address and a "The" at the start
- what stands in brackets at the end, such as the region in "Serif (Europe) Ltd"
- words at the end that say what the publisher is, not who: "Team", "Project", "Community", "Developers", "Development", "Contributors", "Authors", "Foundation", "Organization", "Group", "Global", "Software", "Systems", "Technology", "Technologies", and "and its affiliates"

The product name must be the same too. Publishers that differ in more than that ("Contoso" and "Contoso Energy", or "0install-win" and "Bastian Eicher") stay apart until you add a publisher name.

**Trademark signs do not count.** For the comparison "®", "™", "©", "(R)" and "(TM)" in a product name are left out, and so is the letter "R" that some programs write instead of "®": "Splashtop Streamer", "Splashtop® Streamer" and "SplashtopR Streamer" of one publisher are one product. It keeps the name it has in the catalog, except that a name with the letter gives way to a proper one.

**Spaces do not count.** Two names can look the same and still differ: one source reports a no-break space or two spaces where another reports a plain one, or a character nobody sees, such as a zero width space. Such names are one product, and it is shown with plain spaces. Your own product names, publisher names and exclusions find a name with other spaces too.

**The publisher in front of the name does not count.** CrowdStrike often shortens names: it reports "Horizon Client" by "VMware" where the agent and Intune report "VMware Horizon Client" by "VMware, Inc.". For the comparison the publisher's name at the start of a product name is left out, so this is one product. The publisher must be the same: "Horizon Client" by "Omnissa" is another one. The product keeps the name it has in the catalog, and its software assets keep their names in TOPdesk.

> [!TIP]
> **Two programs that are really different**
>
> Some publishers have both: Microsoft has "Remote Desktop" and "Microsoft Remote Desktop", two different apps. TopFeed shows them as one product with the versions of both. To keep them apart, open **Names and settings**, **Product names**, and give the one whose name the catalog does not show a name of its own, for example "Microsoft Remote Desktop" as "Remote Desktop (Store)".

**A missing publisher** does not make another product either: "Splashtop® Streamer" without a publisher belongs to the one from "Splashtop Inc.", as long as only one publisher has a product of that name. "VMware Horizon Client" without a publisher belongs to VMware's "Horizon Client" too, but "Client" without a publisher never to "Contoso Client".

**Same name, same product.** A product reported with the same cleaned name and publisher as one in the catalog is that product, whatever its key. 7-Zip installed from the MSI on one machine (key `msi:...`) and from the EXE installer on another (key `name:7-zip|7-zip`) is one product with one software asset per version. Products that the catalog already holds twice are merged in the next sync run: the one with TOPdesk software assets (else the oldest) stays, with its settings; the versions of the other move over, and a version both have becomes one with the installations of both. Should both have had a TOPdesk asset for the same version, the other asset stays in TOPdesk untouched and the result of the run on the **Sync runs** page names it, so you can archive it.

> [!NOTE]
> **When two sources mean the same product**
>
> Two sources count as reporting the **same product** if their product keys are equal (same MSI upgrade code, same package family name) or their cleaned name and publisher are. The legal form and words such as "Team" or "Systems" in the publisher, trademark signs, the kind of spaces, and the publisher in front of the name do not matter. If Intune calls a product "Contoso Reader" and the push agent reports "Contoso Reader DC", these are two products until you unify the names on the Software catalog page.

**Zeros at the end of a version do not count.** The installer of Wireshark reports 5.0.1 and its MSI package 5.0.1.0, 7-Zip reports 23.01 and 23.01.00.0. That is one version, with one software asset. It keeps the spelling it has in the catalog; a new one is spelled as the source that is named reports it. 3.10 and 3.1 stay two versions. Versions the catalog already holds in two spellings are merged in the next sync run, as products are: the one with a TOPdesk software asset stays, of two with an asset the one on more devices, and the run names the asset that is left over.

**Linux packages.** Debian and Ubuntu packages can carry an epoch, a number and a colon before the version, and a package revision after it. Neither is part of the version: `5:29.10.2-1~ubuntu.24.04~noble` becomes 29.10.2.

**Version granularity.** You choose how exact the version is tracked: full version, major and minor, or major only. With "major only", 126.0.1 and 126.0.3 are the same entry. "Default version detail" under **Names and settings** counts for every product, the column "Version detail" on the Products tab for one product. Each version tracked is one software asset in TOPdesk, so a coarser default means fewer assets.

> [!WARNING]
> Changing the default gives most products new versions. The next run creates their software assets, and the assets of the versions before count as unused. 100 new assets or more in one run wait for a [write review](./dry-run.md).

## Which source wins

This decides only the **version** of a product. Which products a device has is the list of all sources together (see [When a product disappears](#when-a-product-disappears)). The rules are:

1. For a product the **push agent** lists, its version counts while its report is current, that is at most 2 days behind the newest report of the device. An older version from another source is left out, also when that source knows the product only by its name.
2. For every other product, the **newest report** wins.
3. If two reports have the same time, the order is push agent, CrowdStrike, SentinelOne, Intune, vCenter.
4. If one report lists the product more than once, the higher version counts.
5. If a report has no version, the version is "unknown". An agent that does not know the version leaves it to the other sources.

The agent goes first because it reads the installed software at the moment it reports. CrowdStrike, Intune and SentinelOne say when they last saw the device, not how old their list of its software is: seen a minute ago, the list can still hold the version from before an update. When the agent stops reporting, the newest report decides again after 2 days.

When several sources report the version that counts, the device page and TOPdesk name one of them, always in this order: push agent, CrowdStrike, SentinelOne, Intune. The name therefore stays the same whichever source reported last, and the lists in TOPdesk are not rewritten for that. The other sources count all the same: a version is agent-only only when no other source lists it, and a source in dry run holds back the versions it lists.

A record that is superseded, linked by name only or unstable is not considered. Neither is a **stale** one. For software, stale means: the freshest software-carrying record of the device is newer than this record by more than the source's timeout (the same [timeouts as for fields](./merging.md#stale-sources), 14 days for the push agent, Intune and CrowdStrike). If only one source reports software for a device, that source is never stale for software. A source that is not being read (an outage) is never stale either, as for fields: its report cannot get newer while it is down.

## How fast a change shows

| Source | A new, updated or removed product reaches TopFeed |
| --- | --- |
| Push agent from 1.9 | At the next check-in, 10 minutes by default. The agent compares the installed software with its last report at every check-in and reports at once when it changed. |
| Push agent before 1.9 | With the next regular report, every 4 hours by default |
| Intune, CrowdStrike, SentinelOne | When TopFeed next reads the source (every 60 minutes by default), provided the source itself has noticed the change by then. TopFeed cannot make the source look sooner. |

The next sync run then merges it (every 15 minutes by default). With the default settings, a change on a device with agent 1.9 is in TopFeed within about 25 minutes, plus the time the run takes. A longer check-in interval on the Agent deployment page makes it later.

> [!NOTE]
> **A removed product stays while another source lists it**
>
> A new or updated product shows as soon as the agent reports it. A product removed from the device is only marked as not reported when CrowdStrike, Intune or SentinelOne no longer list it either.

## Since when a product is installed

The Software tab of a device and the [page of a product](#one-product) show two dates.

| Column | What it says | Where it comes from |
| --- | --- | --- |
| **Installed or updated** | The day the program was installed, or last updated or repaired. Every update brings a new one. | The source, if it knows the day. Otherwise "-". |
| **First reported** | When a report first listed the product on this device. An update does not change it. | TopFeed, for every source |

Who knows the day:

| Source | Day |
| --- | --- |
| Push agent from 1.10, Windows | The date in the uninstall entry. Windows Installer replaces it with every patch and repair. Some setup programs write none, or write it in the format of a language, which is left out because 03/11 can be two days. Store apps have none. |
| Push agent from 1.10, Linux | rpm keeps the time of installation. For dpkg it is the day the list of the package's files was last written, which happens with every version. pacman, apk, snap and flatpak: none. |
| Push agent, macOS | None. macOS does not record it, and the dates of the files do not say it reliably. |
| CrowdStrike | The installation time in Falcon Discover, which Falcon does not have for every application |
| SentinelOne | The installation date |
| Intune | None |

The day is the one of the source that is named (see [Which source wins](#which-source-wins)). When it has none, the day comes from another source that lists the same version.

**"Before 2026-12-29"** under First reported means that the product was already in the first list TopFeed got of the device, or of this source on the device. It was installed on that day or at any time before. The same goes for all software TopFeed knew before it kept these dates.

First reported starts anew when a product was gone and [removed from the device](#when-a-product-disappears) in between. It stays when the product only gets another name, for example by a product name rule of yours. A machine that is not in TOPdesk yet has no first report; it starts when its asset exists.

What was first reported lately is listed for all devices on [New in the inventory](./new-in-the-inventory.md).

Both dates are shown in TopFeed and are part of the CSV export of the product page. They are not written to TOPdesk.

## When a product disappears

A source can only say "installed". It **cannot say "not installed"**: a product that is missing from one source's list may just be invisible to that source. So a product stays on the device as long as at least one non-stale source lists it.

When **no** non-stale source lists a product any more, it is still not removed at once. It is removed only when both conditions hold:

- it was missing in at least **two reports**: the merge that first missed it, and a complete report made after that, and
- it has been missing for at least **7 days**

This protects against a half-finished inventory or a single bad report. A merge alone is not a report: a device is merged at least once a day, also when no source has sent anything new, and those merges do not count.

Nothing is counted while the source that last reported the product is in an outage: nobody can say then whether it is still installed.

Until then the product is **marked** wherever TopFeed connects it with the device:

| Where | What you see |
| --- | --- |
| Device page, Software tab | Status "Not reported since 2026-11-03 14:20"; hold the mouse over it to see when it is removed |
| Software catalog | "2 not reported" next to the number of devices |
| Explore | Fields "Installation status" (Installed, No longer reported) and "Not reported since" |
| TOPdesk, software asset | Column `status` of the "installed on" list |
| TOPdesk, device asset | Column `status` of the "installed software" list |

The two TOPdesk lists show it once their grid has a text column with the ID or name `status`: add it to both grids in TOPdesk, TopFeed fills it in the next run. TOPdesk links have no room for a mark; a link stays until the product is removed.

**Exception: upgrades.** If another version of the same product is present on the device, the old version is removed at once. An upgrade from 7-Zip 23.01 to 24.08 shows up as one change, not as two versions side by side for a week.

**Exception: the source left the device.** When the record of the source that reported a product is no longer on the device (you unlinked it, matching moved it to another device, or the source no longer lists the machine), its products are removed in the next sync run. Nobody reports them any more, so there is nothing to wait for. Products another source on the device still lists stay. If the record went to another device, its software shows there.

**Exception: the software import is switched off.** When you switch `includeSoftware` off on an integration (CrowdStrike, Intune or SentinelOne), the software only that source reported is removed from the devices in the next sync run, also when the source itself is disabled or cannot be read. Changes that were still waiting for it, such as new software assets, leave the Changes page. Software assets already created in TOPdesk stay and are treated like any other that no device has. An open write review stays until you approve it and shows how many creates are left.

If none of the device's records carries any software data for another reason, for example because a software report failed or the push agent collects no software any more, the list is kept as it is.

```mermaid
flowchart TD
    A["Product P version V<br/>on the device list"] --> B{"Listed by a<br/>non-stale source?"}
    B -->|"yes"| KEEP["Keep, missing counter reset"]
    B -->|"no"| C{"Another version of P<br/>present now?"}
    C -->|"yes"| RM["Remove V at once (upgrade)"]
    C -->|"no"| D{"Missing in 2 reports<br/>and for 7 days?"}
    D -->|"no"| WAIT["Keep, count a newer report"]
    D -->|"yes"| RM2["Remove"]
```

> [!NOTE]
> **Example**
>
> `NB-1013` has "Contoso VPN 5.2", reported by the push agent only. On 01.11.2026 the user uninstalls it. The agent's next report no longer lists it. The product stays on the device with a missing counter. The agent's later reports do not list it either. On 08.11.2026, 7 days later and after more than two reports, it is removed from the device and from the device list of the software asset.

## Software assets in TOPdesk

Publishing needs a mapped **Software** template (see **TOPdesk mapping**). Then:

- There is one software asset per product and version, with product, version and publisher fields. Its Asset-ID (the asset's name) follows a [pattern of your own](../admin/asset-ids.md) when one is set, for example `SW-{product} {version}`. Without one it follows the template: with automatic numbering switched on in TOPdesk, TOPdesk gives it the next number, as for an asset created by hand. Should TOPdesk still ask for an Asset-ID ("Feld kann nicht leer sein"), TopFeed sends the name after all and does so for that template until it restarts. If someone deletes a software asset in TOPdesk, the next sync run creates it again while devices have that version (an archived asset counts as still there: it comes out of the archive). Each run lists the software assets once to notice this; if the list cannot be read, or it would mean that most assets are gone at once, nothing is recreated in that run. Without numbering it is named `<product> <version>`, cut to the length TOPdesk allows for the Asset-ID: the product is shortened at a word and marked with "…", the version stays whole ("Microsoft Visual Studio Tools for… 16.0.31110"). If TOPdesk does not say how long the Asset-ID may be, TopFeed shortens the name after a "too long" refusal and uses the length that worked for the rest of the run, shorter again if TOPdesk refuses a later name.
- Before TopFeed creates a software asset, it looks for one TOPdesk already has with the same product, version and publisher (upper and lower case, zeros at the end of the version, the legal form and the short or long name of the publisher do not matter, and an empty publisher does not speak against it). Without one of that name, it takes one that differs only in the publisher in front of the name. It then uses that one: someone made it by hand, or TopFeed did before a [reset](../admin/reset.md). If several fit, TopFeed chooses none and creates none; the Changes page names them. Delete or archive the extra ones, and the next run uses the one that is left. An asset found this way is only archived or deleted while its checkbox for removal is ticked, and TopFeed never ticks it.
- Each software asset has an "installed on" list (a TOPdesk data grid) with one row per device: device, hostname, source, last seen and status (installed, or no longer reported). Without a grid field on the mapping page the list is not written.
- Only devices that are not archived and not excluded from sync are listed, and not those whose TOPdesk status is one of the inactive or retired statuses on the Rules page. A status in none of the lists counts as in use: TOPdesk's own `@status`, the default status field, only says OPERATIONAL or IMPACTED.
- The list is written only when its content changed. About once an hour it is compared with TOPdesk, and rows someone changed by hand are corrected (see [Special fields](../admin/special-fields.md)).
- A title reported **only by push agents** gets an asset once as many devices have it as set under "Minimum devices for agent-only software" (default 1, so at once). A higher number keeps one-off tools out of TOPdesk. This counts for each version: one that only the agents have reported so far is agent-only, also when another source lists an older one.
- When no device has a software version any more, its asset gets the "unused" status, at once by default ("Software unused after", Software catalog). When a device reports it again, it gets the "Status for software in use again" from the mapping page; without one the status stays as it is.

On the **Software catalog** page you choose which products are tracked in TOPdesk ("Track in TOPdesk").

## Links between software and devices

The lists above are text: you cannot click from them to the other asset. If you want real TOPdesk links (relationships), choose a link type under **TOPdesk mapping > Special fields > Link to devices**. It is off by default. TopFeed then links each software asset to the same devices as in its "installed on" list, and removes the link when the software is gone from a device. You see the link on both assets.

Set it up in TOPdesk first:

1. Create a link type only for this, for example "Installed on". TopFeed makes its list of devices the only links of this type on the software assets TopFeed manages: links of this type made by hand are removed. Links of other types, and parent and child links, are not touched.
2. Add the relationships widget to the software template and to every hardware template, and let the software template offer the link type.

Good to know:

- TopFeed sends one request per software version, and only when its devices change. The first run after you switch it on sends one for every version: at 5 requests per second, about 7 minutes for 2'000 versions.
- If TOPdesk refuses some devices (their template has no relationships widget, say), the others are linked, and the change shows as failed with the names. TopFeed tries again the next day, or as soon as the devices change. If TOPdesk refuses the whole request, the other versions wait for the next run.
- Links changed by hand in TOPdesk are corrected: a removed link comes back, and an extra one of this link type goes. TopFeed compares each software asset with TOPdesk about once an hour (one request each, at most 200 in a run, the longest unchecked first). With many versions it takes longer: 2'000 versions and a sync every 15 minutes take about 2.5 hours. The change says what was different.
- When you choose another link type, the links of the previous one are removed and created again with the new one. When you choose "No links", they are removed. Both happen in the next sync.
- A product you set to not tracked loses its links to devices, because they would no longer be kept up to date.
- The dry run switch is "Link software assets to devices".

## Software no device has any more

By default a software asset stays in TOPdesk. Under Software catalog, **Names and settings**, "Remove from TOPdesk" can do more:

| Setting | What happens |
| --- | --- |
| Never (default) | The asset stays, with the status for unused software. |
| Archive | The asset is archived in TOPdesk after "Remove after" days (default 30) without devices, with the **archiving reason** chosen below the setting (TOPdesk archives an asset only with a reason; the list is read from TOPdesk, and if it cannot be read you enter the reason's ID). When a device has the version again, it comes out of the archive, with the status for software in use again if one is set. |
| Delete | The asset is deleted after "Remove after" days. When a device has the version again, a new asset is created. TOPdesk does not delete an asset that incidents, changes or other assets refer to: the deletion then fails and shows on the Changes page; archive such software instead. |

**Only software marked for removal** (on by default) limits this to assets whose checkbox is ticked. Create a checkbox in the software template in TOPdesk, for example "Delete if not in use", and choose it under TOPdesk mapping, Special fields, "Remove when unused". TopFeed ticks it on every software asset it creates, and once on those it created before the checkbox was chosen. Untick it in TOPdesk to keep an asset: TopFeed does not tick it again. Without a chosen checkbox nothing is removed while the switch is on. Switched off, every software asset TopFeed created can be removed. An asset TopFeed found in TOPdesk instead of creating it still needs the tick. One someone archived by hand is never removed; while a device has its version, it comes out of the archive like one TopFeed archived, and without installations it stays archived and nothing is written to it.

TopFeed sees the checkbox when it lists the software assets at the start of each run. If that list cannot be read, nothing is removed in that run. More than 10 removals in one run (`Safety__SoftwareRemovals`) wait for a [write review](./dry-run.md). To see first what would be removed, put "Remove unused software assets" in dry run (Dry run page under Settings).

The other direction, the software of one device on its hardware asset, is the optional **Installed software** grid (see [Special fields](../admin/special-fields.md)). It lists the same titles as the Software tab of the device, one row for each product and version, without the products you set to not tracked.

The catalog removes what nothing reports any more: a version that no device has and that has no TOPdesk software asset, and then a product left without versions. A product you set to not tracked stays, so the decision is kept. This also clears the products that the name rules now merge into one, for example one product per 7-Zip release from before. The version detail chosen for a product is stored under its name: set it again if a product was renamed.

| Column | Meaning |
| --- | --- |
| Versions | Versions of the product in the catalog, including versions that only TOPdesk still has |
| Devices | TOPdesk assets that have the product |
| Not in TOPdesk | Machines that report the product but have no TOPdesk asset yet |

## Devices that are not in TOPdesk yet

A machine that a source reports but that has no TOPdesk asset yet (an unknown device, for example a push agent approved without creating its asset) brings its software into the catalog at once: same products, versions, names and exclusions. The catalog counts these machines in the column "Not in TOPdesk", and the machine on the Devices page lists its software.

They are not written to TOPdesk: the "installed on" list of a software asset can only list TOPdesk assets. A software asset is created once a TOPdesk asset has the version; when the machine gets its asset, it is added to the list in the next run.

All these writes are separate kinds in the [dry run](./dry-run.md) settings: creating software assets, changing their status, updating device lists.

> [!WARNING]
> **Unverified**
>
> The format of the data grids follows the answers of a real TOPdesk. That it accepts the written rows, and how many, is not confirmed. See [Status and known limitations](../status.md#topdesk-api-assumptions).

## The Software catalog page

Path `/software`. Two tabs.

**Products.** All products found, with publisher, number of versions and devices. **Not in TOPdesk** counts the machines that report the product but have no TOPdesk asset yet (for example a push agent approved without creating its asset): their software is in the catalog at once, and the TOPdesk software asset lists them once their asset exists. A click on a product opens [its own page](#one-product). **Track in TOPdesk** decides whether software assets are maintained for the product. The version granularity of a product is set here too; "Default" follows the setting under Names and settings.

**Names and settings.** Product name aliases, publisher names ("publisher contains ... is stored as ...") and exclusion patterns, added to the built-in lists. Below them, when software goes to TOPdesk: the minimum number of devices for software only push agents report, the default version detail, after how long software no device reports counts as unused, and whether such software is archived or deleted in TOPdesk ([Software no device has any more](#software-no-device-has-any-more)).

### One product

Path `/software/<id>`. Everything about one product: click its name in the catalog, in the Software tab of a device, or "Open in TopFeed" on a software card in TOPdesk.

- **Versions**, the newest first: how many devices have each one, their share, how many machines report it that are not in TOPdesk, and whether a software asset exists. Versions that only TOPdesk still has are listed with 0 devices.
- **Devices**: every device with the product, with version, template, status in TOPdesk, [since when it is installed](#since-when-a-product-is-installed), whether the newest reports still list the software, the source that reports it and when it was last seen. Machines without a TOPdesk asset are in the list too, marked "Not in TOPdesk".

Click a version to see only its devices. The address then contains the version, so you can keep it as a bookmark or send it to a colleague. **Export CSV** downloads the list as shown, with all pages.

A device with two versions of the product has two rows and counts once. To ask more, for example for two products at once, use [Explore](./explore.md).

## Settings and defaults

On the Software catalog page, tab **Names and settings**.

| Label in the UI | Default |
| --- | --- |
| Minimum devices for agent-only software | 1 |
| Default version detail | Every version |
| Software unused after | 0 days (at once) |
| Remove from TOPdesk | Never (or Archive, Delete) |
| Remove after | 30 days |
| Archiving reason (for Archive) | empty: the `archiveReasonId` of the TOPdesk integration |
| Only software marked for removal | on |

See [Software no device has any more](#software-no-device-has-any-more).
