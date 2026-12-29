# Excel and Power BI

Path `/reporting`, in the menu under **Inventory**. Use TopFeed's data in your own reports: load it once, build your tables and charts, and later refresh with one click. Nothing has to be installed, because Excel and Power BI both have a connector for this kind of feed (OData).

The feed is read-only. Nothing in Excel or Power BI can change TopFeed or TOPdesk.

## Before you start

| You need | Where from |
| --- | --- |
| The address, for example `https://topfeed.example.com/odata/v1/` | The Excel and Power BI page, with a copy button |
| An access key | An admin creates it on the same page. It is shown once. |
| A certificate your computer trusts | See [HTTPS](../install/https.md). Excel and Power BI refuse a self-signed certificate. |
| An open way to TopFeed | HTTPS (TCP 443) to `/odata/v1/`. For a proxy that passes only certain paths, see [Reverse proxy](../install/reverse-proxy.md#excel-and-power-bi). |

One key opens all tables, including personal data such as the user of a device. Give it only to people who may see all of it, and use one key per report or person: then one can be revoked without breaking the others.

## Connect Excel

1. Windows: **Data > Get Data > From Other Sources > From OData Feed**. Mac: **Data > Get Data (Power Query) > OData**.
2. Paste the address.
3. Choose **Basic**. User name: `topfeed` (any name works). Password: the key.
4. Tick the tables you need and choose **Load**.

Later, **Data > Refresh All** loads the current data. Excel keeps the key on your computer, not in the file: someone who opens the file elsewhere sees the loaded data, but needs a key to refresh it.

## Connect Power BI

1. On the Excel and Power BI page, choose **Power BI** and download the **connection file**. Open it with Power BI Desktop. Or choose **Get data > OData feed** in Power BI Desktop and paste the address.
2. Choose **Basic** on the left. User name: `topfeed`. Password: the key.
3. Tick the tables you need and choose **Load**.
4. Connect the tables in the model view, see [Connect the tables](#connect-the-tables).

The connection file holds only the address, no key.

> [!NOTE]
> A refresh on a schedule in the Power BI service (in the browser) needs Microsoft's on-premises data gateway, because of the sign-in with a key. Power BI Desktop and Excel do not need it.

## Tables

| Table | One row per | What it answers |
| --- | --- | --- |
| `Devices` | TOPdesk asset | All TOPdesk fields, status, last seen, activity, sources, drives |
| `Installations` | Device and software version | What is installed where |
| `Software` | Product and version | How many devices have it |
| `Sources` | Device and source record | Which sources know a device, and which do not |
| `Alerts` | Alert | Open and resolved alerts |
| `Changes` | Changed value of a device | What changed, when, and by which source. First values are left out. |
| `Trends` | Day, measure and value | Numbers of devices and open alerts over time |
| `SoftwareTrends` | Week, product and version | How a version spreads or disappears |
| `View_...` | Row of a saved view | The [saved views](#saved-views) of the Explore page |
| `Info` | (one row) | How recent the data is |

The data is what [Explore](./explore.md#what-it-works-on) shows: the assets TopFeed read from TOPdesk, as of the last sync run. Machines that are not in TOPdesk are not included. After a sync run the tables follow at once; other changes can take up to 5 minutes.

Numbers, dates and yes/no arrive as such, so you can calculate and filter by period. Versions are text, because 24.10 is not the number 24.1.

### Connect the tables

| From | To | Column |
| --- | --- | --- |
| `Installations`, `Sources`, `Alerts`, `Changes` | `Devices` | `DeviceId` |
| `Installations`, `SoftwareTrends` | `Software` | `SoftwareId` |

In Power BI, drag the column from one table to the other (many to one). In Excel, use **Data > Relationships** on Windows, or look a value up with `XLOOKUP`.

`SoftwareTrends` also keeps versions that no longer exist in `Software`; that is why it has the product and version itself.

### Saved views

A view that an admin saves on the Explore page is a table too: "Old 7-Zip" becomes `View_Old_7_Zip`. It has the columns of the view, or its groups with their counts. This is the easiest way to get a finished list into Excel.

- When a view is saved again with other columns or groups, its table changes with it.
- When a view is deleted, its table is gone, and reports that load it can no longer be refreshed.
- A view that filters or groups by a field that is not in the tables is left out. The page says which one and why.

### Trends

`Trends` counts the devices once a day: by operating system, operating system version, template, status, activity and source, by drive encryption, TPM, Secure Boot, BIOS password and Intune compliance, and the open alerts by type. Devices of which no source reports a value are counted as "(empty)". `SoftwareTrends` counts the devices per software version once a week. Archived devices are not counted. The last sync run of the day or week counts.

- The trends start with the first sync run after the update to this version. Earlier days cannot be filled in.
- The five security measures came later than the others, so their lines start with the first sync run after that update.
- The operating systems have [one name each](./merging.md#operating-system). The first sync run after the update that brought it also renamed the days before, so the lines go on. Days on which a device was only "Windows" or "iOS" keep that. A report of yours that filters on an old name ("Microsoft Windows 11 Enterprise") needs the new one ("Windows 11").
- They are kept for 3 years (`Safety__TrendDays`, see [Configuration](../install/configuration.md)).
- A day without a sync run has no row.
- Every measure counts the same devices again, so always filter `Trends` to one `Measure`. For the total number of devices, take the measure `Template` and add up its values.
- A device can have several sources. The measure `Source` therefore adds up to more than the number of devices.

## Example reports

| Report | How |
| --- | --- |
| Devices per operating system over time | `Trends`, `Measure` is "Operating system": line chart, `Day` on the axis, `Count` as value, `Value` as legend |
| Rollout of a new version | `SoftwareTrends`, filter `Product`: stacked columns, `Week`, `Devices`, `Version` |
| Devices without CrowdStrike | Save the view in Explore ("Sources (TopFeed)" does not contain CrowdStrike) and load its table |
| Oldest devices per department | `Devices` with your TOPdesk fields for purchase date and department |
| Alerts per month | `Alerts`, group `FirstRaised` by month, `Type` as legend |
| Most installed software | `Software`, sort by `Devices` |

## Choose the fields

At the start all TOPdesk fields of the mapped templates are in the tables. Admins change this with **Choose fields** on the page:

- **TOPdesk fields**: a field that is off is in no table, not in `Devices`, `Changes`, `Trends` or a saved view. What the sources report for it (host name and serial number in `Sources`) goes with it, and titles of alerts that could name such a value, also those about push agents, show only the kind of alert.
- **Local accounts and remote access** from the push agent (names of local accounts, administrators, whether SSH or RDP is on) are off until an admin switches them on. This is information that helps an attacker.

The choice applies to all keys. Data that someone has already loaded stays in their file.

New TOPdesk fields are added by themselves after the next sync run. A column never disappears and never changes its name or type by itself, so a refresh does not break when a field is renamed in TOPdesk or TOPdesk cannot be read for a while.

## When something does not work

| What you see | Reason |
| --- | --- |
| The certificate is not trusted, or the connection cannot be made secure | TopFeed uses its self-signed certificate. [Install a trusted one](../install/https.md). |
| Access denied, or the sign-in appears again | The key is wrong, revoked or for another purpose. Choose **Basic**, not Windows or Organizational account. To type a new key: **Data > Get Data > Data Source Settings** in Excel, **File > Options and settings > Data source settings** in Power BI. |
| Access is forbidden (403), or the address is not found (404) | A reverse proxy does not let the feed through, or TopFeed does not trust the proxy. See [Reverse proxy](../install/reverse-proxy.md#excel-and-power-bi) for a test. |
| A column was not found during a refresh | An admin switched the field off, or a saved view was changed. Remove the column from the report or switch it on again. |
| The table does not fit into the sheet | An Excel sheet holds 1'048'576 rows. Filter `Installations` with **Transform Data** before you load it, or use `Software` or a saved view. |
| A device is missing | It is not in TOPdesk, or its template is not on the TOPdesk mapping page |

For scripts and other programs, see the [API reference](../developers/api.md#get-odatav1).
