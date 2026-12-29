# Explore

Path `/explore`, in the menu under **Inventory**. A page to ask questions of your TOPdesk inventory: which devices have a product, which versions are installed where, how many assets of a template have no owner, which assets were not seen for a month. Filter, group, draw a chart, export. Every signed-in user can use it; saving views is for admins.

## What it works on

Explore works on **TopFeed's copy of TOPdesk**, not on live TOPdesk calls, so answers come at once and TOPdesk is not loaded by it. The copy is what the last sync run read:

- every asset of the templates on the [TOPdesk mapping](../admin/topdesk-mapping.md) page, with all its TOPdesk fields as TOPdesk has them (dropdowns as the option's name, fields under the names TOPdesk gives them);
- the software TopFeed lists on each asset in TOPdesk (product, version, publisher, the source that reported it), without excluded products.

The page shows **TOPdesk data as of** the time of the last read. **Reload** loads the copy again from the database (it is also loaded again by itself after every sync run). **Read TOPdesk now** (admins) starts a sync run, which reads TOPdesk and then writes what is due, as every run.

Limits:

- Assets of templates that are not on the mapping page are not included.
- A change made in TOPdesk shows after the next sync run.
- Explore shows the present state. For numbers over time, use the trend tables in [Excel and Power BI](./excel-and-power-bi.md#trends).

A few columns are not TOPdesk's but TopFeed's own and say so in their name: **Last seen (TopFeed)**, **Sources (TopFeed)** and **Activity (TopFeed)**.

The drives are TopFeed's own as well, under **Drives** in the list of fields:

- **Drives**: model, type and size of each drive. "Drives contains HDD" finds the devices that still have a hard disk.
- **Number of drives**.
- **Fullest volume (% used)**: "at least 90" finds the devices where a volume is nearly full, also when the rest of the drive is empty.
- **System drive (% used)**: the same for the drive with the operating system only, whatever is on the other drives.
- **Drives encrypted**: Yes, No or Partly, over all drives of the device.

They need no grid in TOPdesk. Where they come from is described under [the Drives grid](../admin/topdesk-grids.md#the-drives-grid).

Three more groups come from what TopFeed merged from the sources, whether or not TOPdesk has a field for it:

- **System**: operating system ("Windows 11"), operating system version ("Windows 11 24H2", "macOS 14.5"), its edition ("Enterprise"), the Windows release ("24H2"), the build with its patch level ("26100.2605"), manufacturer, model and the [model number](../admin/fields.md#model-names) of Lenovo ("21D8006XMZ"). Most have "(TopFeed)" in their name because TOPdesk often has a field with the same name. How the names come about is under [Operating system](./merging.md#operating-system).
- **Security**: drive encryption of the drive with the operating system (On, Off, Suspended or not finished) and its method, TPM, Secure Boot, BIOS password and power-on password (Set, Not set, Certificate), and Intune compliance. "Drive encryption is Off" finds the devices to look at. A device of which no source reports a value has none there, which is not the same as "Off".
- **Warranty**: warranty end and start, the service that ends last, and the day the device was shipped, for Lenovo devices when the [Lenovo integration](../sources/lenovo.md) is on. "Warranty end in the next 90 days" finds the devices to replace or to extend.

From push agents that collect [accounts and access](../agent/accounts-and-access.md), the group **Accounts and access** has Remote Desktop (on, with NLA, port), SSH server (on, accepts passwords, root login, port), WinRM, the firewall, Screen Sharing and Remote Management (macOS), the number of local accounts that can log on, the local administrators, the number of SSH keys and the names of the local accounts. "SSH accepts passwords is yes" or "Remote Desktop with NLA is no" finds the devices to look at. A device whose agent does not collect them has no value there, which is not the same as "no".

## Asking a question

1. **Show**: what one row is.
    - **Devices**: one row per TOPdesk asset.
    - **Software**: one row per product and version, with the number of devices.
    - **Installations**: one row per device and installed version.
2. **Where**: filters, shown as chips. **Add filter** opens a panel: pick a field, a condition and values. The values your data has are listed below with their number of devices, so most filters are a few clicks. Click a chip to change it, the cross to remove it.
3. **Table**, **Groups** or **Chart**: how the result is shown.

All filters must hold. The values of one filter are alternatives: "Operating system is Windows 10 or Windows 11". `*` stands for any text: "Product is Microsoft Visual C++\*".

| Condition | For | Note |
|---|---|---|
| is, is not | all fields | several values: any of them |
| contains, does not contain, starts with | text | |
| below, at most, above, at least | numbers, versions | versions compare part by part: 24.10 is above 24.9 |
| before, after | dates | |
| more than … days ago (or never), within the last … days | dates | "Last seen (TopFeed) more than 30 days ago" |
| in the next … days | dates | From today on: "Warranty end (TopFeed) in the next 90 days" |
| is empty, is not empty | all fields | |
| includes, does not include | Installed software | "Installed software does not include CrowdStrike\*": devices without it |

**Software filters belong together.** Product, version, publisher, "reported by" and "installation status" are filters on one installation: "Product is 7-Zip" and "Version below 24.0" finds devices with a 7-Zip below 24.0, not devices with 7-Zip and some other old program. In the Devices view, a device takes part when one of its installations passes all of them, and the table shows those installations' product and version.

**Quick search** narrows the result to rows where any shown value contains the text.

## Table, groups and chart

**Table.** Click a column title to sort; click again for the other direction. Text sorts with numbers as numbers (NB-2 before NB-10). **Columns** adds any field as a column. The first column opens the device.

**Groups.** Choose a field to group by, and a second one for a crosstab (for example Product, then Version; or Template, then Operating system). Each group shows the number of distinct devices and its share. A device with two versions counts in both versions, so shares can add up to more than 100 %. Click a group to list its devices.

**Chart.** The same groups as bars, the largest first (the 20 largest; the rest are in Groups and in the export). With a second field the bars are split by it, with a legend; hover a bar for the numbers. Click a bar to list its devices.

## Export, links and saved views

**CSV** and **Excel** export what is shown: the table with its columns, or the groups with their counts. The Excel file has the filter, the time of the data and a link to the view on a second sheet. Up to 50'000 rows.

**Copy link** copies a link to exactly this view: the address of the page holds the whole question, so a link in an e-mail or a ticket opens the same filters, columns and grouping for anyone who can sign in.

**Save this view** (admins) keeps the question under a name, shown as a button at the top for everyone. Saving under an existing name replaces it. The data is always the current one; a saved view keeps the question, not the answer.

Every saved view is also a table for [Excel and Power BI](./excel-and-power-bi.md#saved-views), with a refresh button instead of a new export. Hover the button of a view to see the name of its table.

**Add to dashboard** (admins) puts the question on a [dashboard](./dashboards.md), as bars, a share, a number or a list, always with the current numbers. Such a tile keeps its own copy: a saved view can change or go without changing it.

## Examples

| Question | How |
|---|---|
| Which versions of Google Chrome are installed, and on how many devices? | Where Product is Google Chrome; Chart, group by Version |
| Which devices have a 7-Zip older than 24.0? | Where Product is 7-Zip, Version below 24.0 |
| Computers without CrowdStrike | Where Template is Computer, Installed software does not include CrowdStrike\* |
| Assets per template and operating system | Groups, group by Template, then by Operating system |
| Assets not seen for 30 days, with their sources | Where Last seen (TopFeed) more than 30 days ago; Columns: Sources (TopFeed) |
| Lenovo devices whose warranty ends soon | Where Warranty end (TopFeed) in the next 90 days; Columns: Warranty service (TopFeed) |
| The most installed software | Show Software, sort by Devices |
