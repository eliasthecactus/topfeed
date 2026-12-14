# Software inventory

TopFeed builds one **effective software list** per device from all sources that report software, and maintains a catalog of software assets in TOPdesk.

## Who reports software

| Source | How | Notes |
| --- | --- | --- |
| Push agent | Windows: uninstall entries of the machine and of logged-on users, plus Store apps. Linux: the package manager (dpkg, rpm, pacman or apk), plus snap and flatpak. macOS: application bundles, without the ones from the OS vendor. | The most complete list. At most 5'000 entries per report. |
| Intune | Report export of discovered apps | Optional, switch `includeSoftware` on the integration. |
| CrowdStrike | Falcon Discover applications | Optional, switch `includeSoftware` on the integration. |

Active Directory, Splashtop and the vCenter adapter report no software. vCenter appears in the tie order below only because the order covers all sources with hardware data.

## From raw entries to products

Each raw entry goes through four steps.

**1. Exclusions.** Entries that are noise are dropped: Visual C++ redistributables, .NET and ASP.NET Core runtimes, Windows updates, drivers, built-in Windows Store apps (system apps, codecs such as the HEVC and AV1 video extensions, Cortana), and on Linux the base packages such as libraries, fonts and kernel images. A Store app is checked by its name and by its package family name. You can add your own exclusions on the **Software catalog** page under "Names and exclusions": by title, or by publisher ("Excluded publishers").

**2. Publisher name.** Known variants are unified, for example "Microsoft Corporation" becomes "Microsoft", "Google LLC" becomes "Google" and the author name that 7-Zip reports as publisher becomes "7-Zip". A Store app's publisher given as a certificate subject ("CN=Contoso Ltd., O=Contoso Ltd., C=CH") becomes its organisation, "Contoso Ltd.".

**3. Product name.** Install scope notes ("(current user)", "(all users)", "- (remove only)"), architecture markers, language suffixes, a trailing version number and "Update N" are removed. "7-Zip 24.08 (x64)", "7-Zip 23.01 (x64 edition)" and "DBeaver 25.0.5 (current user)" become "7-Zip" and "DBeaver". An entry that reports no version of its own takes the one from its name ("2.0.0" from "Apache Directory Studio 2.0.0.v20210717-M17 - (remove only)"); without one there either, the version is "unknown".

The push agent (Windows, from 1.5.4) reports a Store app with the name and publisher from its manifest ("HEVC Video Extensions", "Microsoft Corporation"). Older agents report the package name ("Microsoft.HEVCVideoExtension") without a publisher. A product keeps its key either way; its name and publisher in the catalog are updated when a better one is reported: a missing publisher is filled in, a package name gives way to a readable one, and a name the current rules would clean, or that is the current name plus a leftover of earlier rules ("7-Zip 23.01 ( edition)"), is replaced.

**4. Product key.** The key decides whether two entries are the same product:

| Priority | Key | Example |
| --- | --- | --- |
| 1 | MSI upgrade code | `msi:23170f69-...` (lower case, without braces) |
| 2 | Package family name (Store apps) | `appx:contoso.app_8wekyb3d8bbwe` |
| 3 | Publisher and cleaned name | `name:7-zip|7-zip` |

**Same name, same product.** A product reported with the same cleaned name and publisher as one in the catalog is that product, whatever its key. 7-Zip installed from the MSI on one machine (key `msi:...`) and from the EXE installer on another (key `name:7-zip|7-zip`) is one product with one software asset per version. Products that the catalog already holds twice are merged in the next sync run: the one with TOPdesk software assets (else the oldest) stays, with its settings; the versions of the other move over, and a version both have becomes one with the installations of both. Should both have had a TOPdesk asset for the same version, the other asset stays in TOPdesk untouched and the sync log names it, so you can archive it.

!!! info "When two sources mean the same product"
    Two sources count as reporting the **same product** if their product keys are equal (same MSI upgrade code, same package family name) or their cleaned name and publisher are. If Intune calls a product "Contoso Reader" by "Contoso" and the push agent reports "Contoso Reader DC" by "Contoso Inc.", these are two products until you unify the names on the Software catalog page.

**Version granularity.** Per product you choose how exact the version is tracked: full version, major and minor, or major only. With "major only", 126.0.1 and 126.0.3 are the same entry.

## Which source wins

Software has **no source priority**. The rules are:

1. For each product on a device, the **newest report** wins. That report sets the version.
2. If two reports have the same time, the order is push agent, CrowdStrike, Intune, vCenter.
3. If a report has no version, the version is "unknown".

A record that is superseded, linked by name only or unstable is not considered. Neither is a **stale** one. For software, stale means: the freshest software-carrying record of the device is newer than this record by more than the source's timeout (the same [timeouts as for fields](merging.md#stale-sources), 14 days for the push agent, Intune and CrowdStrike). If only one source reports software for a device, that source is never stale for software. A source that is not being read (an outage) is never stale either, as for fields: its report cannot get newer while it is down.

## When a product disappears

A source can only say "installed". It **cannot say "not installed"**: a product that is missing from one source's list may just be invisible to that source. So a product stays on the device as long as at least one non-stale source lists it.

When **no** non-stale source lists a product any more, it is still not removed at once. It is removed only when both conditions hold:

- it was missing in at least **two reports**: the merge that first missed it, and a complete report made after that, and
- it has been missing for at least **7 days**

This protects against a half-finished inventory or a single bad report. A merge alone is not a report: a device is merged at least once a day, also when no source has sent anything new, and those merges do not count.

Nothing is counted while the source that last reported the product is in an outage: nobody can say then whether it is still installed.

**Exception: upgrades.** If another version of the same product is present on the device, the old version is removed at once. An upgrade from 7-Zip 23.01 to 24.08 shows up as one change, not as two versions side by side for a week.

**Exception: the source left the device.** When the record of the source that reported a product is no longer on the device (you unlinked it, matching moved it to another device, or the source no longer lists the machine), its products are removed in the next sync run. Nobody reports them any more, so there is nothing to wait for. Products another source on the device still lists stay. If the record went to another device, its software shows there.

If none of the device's records carries any software data at all, for example because software collection was switched off, the list is kept as it is.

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

!!! example
    `NB-1013` has "Contoso VPN 5.2", reported by the push agent only. On 01.11.2026 the user uninstalls it. The agent's next report no longer lists it. The product stays on the device with a missing counter. The agent's later reports do not list it either. On 08.11.2026, 7 days later and after more than two reports, it is removed from the device and from the device list of the software asset.

## Software assets in TOPdesk

Publishing needs a mapped **Software** template (see **TOPdesk mapping**). Then:

- There is one software asset per product and version, with product, version and publisher fields. Its Asset-ID (the asset's name) follows a [pattern of your own](configuration.md#asset-id-of-new-assets) when one is set, for example `SW-{product} {version}`. Without one it follows the template: with automatic numbering switched on in TOPdesk, TOPdesk gives it the next number, as for an asset created by hand. Should TOPdesk still ask for an Asset-ID ("Feld kann nicht leer sein"), TopFeed sends the name after all and does so for that template until it restarts. If someone deletes a software asset in TOPdesk, the next sync run creates it again while devices have that version (an archived asset counts as still there and stays archived). Each run lists the software assets once to notice this; if the list cannot be read, or it would mean that most assets are gone at once, nothing is recreated in that run. Without numbering it is named `<product> <version>`, cut to the length TOPdesk allows for the Asset-ID: the product is shortened at a word and marked with "…", the version stays whole ("Microsoft Visual Studio Tools for… 16.0.31110"). If TOPdesk does not say how long the Asset-ID may be, TopFeed shortens the name after a "too long" refusal and uses the length that worked for the rest of the run, shorter again if TOPdesk refuses a later name.
- Each software asset has an "installed on" list (a TOPdesk data grid) with one row per device: device, hostname, source and last seen. Without a grid field on the mapping page the list is not written.
- Only devices that are not archived and not excluded from sync are listed, and not those whose TOPdesk status is one of the inactive or retired statuses on the Rules page. A status in none of the lists counts as in use: TOPdesk's own `@status`, the default status field, only says OPERATIONAL or IMPACTED.
- The list is written only when its content changed.
- A title reported **only by push agents** gets an asset only when at least 2 devices have it (setting "push-only software minimum devices"). This keeps one-off tools out of the catalog.
- When no device has a software version any more, its asset gets the "unused" status, at once by default ("Software unused after", Software catalog). When a device reports it again, it gets the "Status for software in use again" from the mapping page; without one the status stays as it is.

On the **Software catalog** page you choose which products are tracked in TOPdesk ("Track in TOPdesk").

## Software no device has any more

By default a software asset stays in TOPdesk. Under Software catalog, **Names and settings**, "Remove from TOPdesk" can do more:

| Setting | What happens |
| --- | --- |
| Never (default) | The asset stays, with the status for unused software. |
| Archive | The asset is archived in TOPdesk after "Remove after" days (default 30) without devices, with the **archiving reason** chosen below the setting (TOPdesk archives an asset only with a reason; the list is read from TOPdesk, and if it cannot be read you enter the reason's ID). When a device has the version again, it comes out of the archive, with the status for software in use again if one is set. |
| Delete | The asset is deleted after "Remove after" days. When a device has the version again, a new asset is created. TOPdesk does not delete an asset that incidents, changes or other assets refer to: the deletion then fails and shows on the Changes page; archive such software instead. |

**Only software marked for removal** (on by default) limits this to assets whose checkbox is ticked. Create a checkbox in the software template in TOPdesk, for example "Delete if not in use", and choose it under TOPdesk mapping, Special fields, "Remove when unused". TopFeed ticks it on every software asset it creates, and once on those it created before the checkbox was chosen. Untick it in TOPdesk to keep an asset: TopFeed does not tick it again. Without a chosen checkbox nothing is removed while the switch is on. Switched off, every software asset TopFeed created can be removed; assets someone created by hand are never touched, nor ones someone archived by hand.

TopFeed sees the checkbox when it lists the software assets at the start of each run. If that list cannot be read, nothing is removed in that run. More than 10 removals in one run (`Safety__SoftwareRemovals`) wait for a [write review](dry-run.md). To see first what would be removed, put "Remove unused software assets" in dry run (Dry run page under Settings).

The other direction, the software of one device on its hardware asset, is the optional **Installed software** grid (see [Special fields](configuration.md#special-fields)). It lists every title of the device, tracked or not.

The catalog removes what nothing reports any more: a version that no device has and that has no TOPdesk software asset, and then a product left without versions. A product you set to not tracked stays, so the decision is kept. This also clears the products that the name rules now merge into one, for example one product per 7-Zip release from before. The version detail chosen for a product is stored under its name: set it again if a product was renamed.

| Column | Meaning |
| --- | --- |
| Versions | Versions of the product in the catalog, including versions that only TOPdesk still has |
| Devices | TOPdesk assets that have the product |
| Not in TOPdesk | Machines that report the product but have no TOPdesk asset yet |

## Devices that are not in TOPdesk yet

A machine that a source reports but that has no TOPdesk asset yet (an unknown device, for example a push agent approved without creating its asset) brings its software into the catalog at once: same products, versions, names and exclusions. The catalog counts these machines in the column "Not in TOPdesk", and the machine on the Devices page lists its software.

They are not written to TOPdesk: the "installed on" list of a software asset can only list TOPdesk assets. A software asset is created once a TOPdesk asset has the version; when the machine gets its asset, it is added to the list in the next run.

All these writes are separate kinds in the [dry run](dry-run.md) settings: creating software assets, changing their status, updating device lists.

!!! warning "Unverified"
    Writing TOPdesk data grids, and their maximum size, is one of the unverified TOPdesk assumptions. See [Status and known limitations](status.md#topdesk-api-assumptions).
