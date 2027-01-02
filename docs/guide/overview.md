# Finding your way around

The admin UI is a Blazor Server application. You reach it at the server address, for example `https://topfeed.example.com`.

## Layout

The header has the [search box](./search.md) (**Ctrl+K**) for devices, users, addresses, software, alerts and pages. It also shows a **Dry run** pill while the global dry run is on, a book icon that opens this documentation, a light and dark theme toggle and the signed-in user. Select the user name to open the **Account** page. Settings pages have a save bar at the bottom: nothing is stored until you choose **Save**, and **Discard** drops your edits.

Navigation:

| Section | Pages |
| --- | --- |
| Overview | Home, Dashboards, New in the inventory |
| Inventory | Devices, Software catalog, Explore, Excel and Power BI, AI assistants |
| Operations | Alerts, Changes, Sync runs |
| Push agent | Deployment, Approvals, Extensions |
| Settings | Integrations, TOPdesk mapping, TOPdesk card, Rules, Fields, Notifications, Dry run |
| System | Sign-in, API keys, Certificates, Network access, Syslog, Audit log, Reset |
| Help | Documentation |

The pages have a **Help** link at the top right that opens the matching page of this documentation in a new tab. **Documentation** in the menu, and the book icon in the header, open all of it, with a search over every section.

Hold the mouse over a button, badge, number or column header, or move to it with the keyboard, to see what it means or does.

### Details without opening a page

Rest the mouse on a device, a product or a source, and a card with the most important details opens next to it:

| Rest the mouse on | The card shows |
| --- | --- |
| A device, wherever its name is a link | Hostname, open alerts, primary user, model, serial number, operating system, addresses, warranty, when it was last seen and by which sources. A server also has its CPU, memory and used system drive, a virtual machine its host, and a host the number of its virtual machines. |
| A source in the column "Reported by" of the [Devices](./devices.md) page | How its record is linked to the asset, the hostname and serial number it has there, when it last saw the device, and which values TopFeed takes from it |
| A product or a version of it | The publisher, how many devices have it, and the versions most of them have |

- Only what is known is listed. When no source and no TOPdesk field has a hostname, the card shows the **VM name** of vCenter or Azure.
- Where a card names an asset, the hostname stands in brackets behind it: `NB-1016 (PC-4711)`. It is left out when it is the same as the name of the asset.
- The card stays open while the mouse is on it, so a serial number can be selected and copied. **Esc** closes it.
- With the keyboard it opens when you move to the link with Tab. On a touch screen there is no card: a tap opens the page.

## Home

Path `/`. The starting point.

- Counters: Devices, Unknown devices, Open candidates, Open alerts, Pending changes. Each leads to its page; the unknown devices and candidates lead to the matching tab of the Devices page.
- **Automatic writes are paused**: shown while a [write review](./dry-run.md#reviewing-automatic-writes) is open, with its summary, **See the changes** and, for admins, **Approve once**.
- **Integration health**: per integration the last successful read, the record count and the last error.
- **Recent runs** with status.
- **Run sync now** (admin): starts a manual run that reads all enabled sources.
- **Sync is running**: while a sync runs, also a scheduled one, the page shows what it does now ("Reading Intune (source 3 of 7)", "Updating software: 340 of 2'000"), for how long it has been running and a bar. The percentage is an estimate from how long each step took in earlier runs: it can jump, and the first run after an update guesses. The figures of the page reload when the sync ends.

Charts and lists you put together yourself, also for a screen in the office, are on the [Dashboards](./dashboards.md) page. What came in lately is on [New in the inventory](./new-in-the-inventory.md).

## Roles

| Role | Can do |
| --- | --- |
| Viewer (`TopFeed.Viewer`) | See every page and dashboard. All inputs are read-only and a notice says so. For [local users](../admin/sign-in.md#local-users), and for people and groups of Active Directory or Entra ID who have this role on the page [Sign-in](../admin/sign-in.md). |
| Admin (`TopFeed.Admin`) | Change settings, decide candidates, link and unlink, approve agents, manage keys, build dashboards and create links to them, start runs. The local administrator is always an admin; on the page Sign-in others can become one. |
