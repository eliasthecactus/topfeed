# Dashboards

Path `/dashboards`, in the menu under **Overview**. Charts, numbers and lists about your devices, for people who sign in, and behind a link for a browser or a screen in the office. A dashboard only shows: nothing on it can change TopFeed or TOPdesk.

![Security dashboard with demo data](../assets/dashboards.png)

Everyone who can sign in sees the dashboards. Creating and changing them, and creating links, is for admins.

## Creating a dashboard

**New dashboard** starts from a template:

| Template | Shows |
| --- | --- |
| Infrastructure | Devices, active devices, devices not seen for 30 days, last sync, operating systems and versions, TOPdesk templates, sources, devices over time |
| Security | Share of devices with drive encryption, BIOS password, TPM 2.0, Secure Boot, Intune compliance and firewall; encryption by operating system and over time; the devices that are not encrypted |
| Software | Most installed products, publishers, the versions of one product now and per week |
| Operations | Open alerts, connected systems, machines not in TOPdesk, devices not seen for 30 days |
| Empty | Nothing yet |

A dashboard from a template is yours: later versions of TopFeed do not change it. **Copy** on the list makes a second one with the same tiles.

**Edit** on a dashboard shows the buttons of each tile: move it, change it, remove it. Every change is saved at once. The width of a tile is a quarter, a third or half; tiles in a row share the space that is left.

## Tiles

**Add tile** has the ready ones. Everything else you build yourself on the [Explore](./explore.md) page: filter and group there until the answer is right, then choose **Add to dashboard**. All your TOPdesk fields can be used.

| Form | Shows |
| --- | --- |
| Number | How many devices, versions or installations |
| Share in percent | How many of the devices have one of the values you tick |
| Bars | Devices per value, split by a second field if the question has one |
| Over time | One line per value, from the daily counts. Only ready tiles |
| List | The rows with their columns |

- The tile keeps its own copy of the question. Changing or deleting a saved view does not change it. **Change in Explore** in the settings of the tile opens the question again; **Save to dashboard** puts it back.
- **A share is of the devices that report a value.** "218 of 265 devices, 37 report nothing": the 37 are neither encrypted nor unencrypted, TopFeed does not know. In bars and lines they are gray, as "Not reported".
- What does not fit into a tile is counted below it: "+ 12 more". Signed in, the arrow in the corner of a tile opens the page with all details.
- A tile about a TOPdesk field that no longer exists says so.
- Operating systems have one bar per release: "Windows 11", whatever the edition, and "Windows 11 24H2" in the tile with the versions. For the editions, group by "Operating system edition (TopFeed)" in Explore and add that to the dashboard.
- Lines start on the day TopFeed began to count: earlier days cannot be filled in. They are drawn from the same counts as [Trends](./excel-and-power-bi.md#trends).

The BIOS password comes from the push agent from version 1.10.0, on HP, Dell and Lenovo devices. See [what the agent collects](../agent/overview.md#what-the-agent-collects).

## Which devices count

**Edit**, then **Settings**: tick the TOPdesk templates whose devices belong on the dashboard, for example only notebooks and desktops. Without a tick all count. Phones, tablets and hypervisors report no drive encryption, for example, and would only add to the devices without a value.

The choice applies to the tiles about devices and to the counts per day, which TopFeed keeps per template from the day of the update to this version. It does not apply to what is new in the inventory, to the spread of a software version per week, to connected systems, to machines that are not in TOPdesk and to alerts that belong to no device.

## Links

A link opens one or several dashboards without signing in.

1. **New link** on the Dashboards page: a name, the dashboards in their order, how long each is shown, light or dark, and how long the link is valid.
2. Copy the address. It is shown once: TopFeed keeps only a hash of the key in it.
3. Open it on the screen, in full screen mode (F11 in most browsers).

- **The key in the link is the only way in.** Without a valid one there is an empty page (404), the same for no key, a wrong one, and one that is revoked or expired.
- **Whoever has the link sees its dashboards**, also names of devices or users if you put such a list on one. TopFeed says so when you choose one. Give every screen its own link.
- A link opens only its own dashboards, and no other page of TopFeed.
- To let links work only from the network of your screens, use [Network access](../admin/network-access.md).
- **Edit** changes what a link shows. The address stays the same, and screens follow within a minute.
- **Revoke** stops it. A screen that shows it goes blank within a minute.
- The list shows when each link was last used.

### On a screen

- With several dashboards the page goes from one to the next. A click on a name stays there, **Rotate** goes on.
- The numbers are at most a minute older than TopFeed's. TopFeed's change with every sync; the time of the last one is at the top right.
- From a width of 1000 pixels everything is on the screen without scrolling, and the text grows with it: the page looks the same in Full HD and 4K. If a dashboard has too many tiles for that, the page says so while you edit it. On a phone the tiles are below each other.
- While TopFeed does not answer, for example during an update, the last numbers stay with "Not updated since 08:14", and the page tries again every 10 seconds. After an update it loads itself again.
- It needs JavaScript and no particular browser: it is made for the older ones in televisions as well.

### If the page stays empty

| Cause | What to do |
| --- | --- |
| The key is not complete, or the link was revoked or has expired | Look at the list of links, create a new one |
| All dashboards of the link were deleted | **Edit** the link |
| TopFeed sees the request as plain HTTP | Use the HTTPS address. Behind a proxy, let TopFeed trust it: see [Reverse proxy](../install/reverse-proxy.md). The Dashboards page shows a notice while this is so |
| The proxy does not pass on the page | [Open the paths](../install/reverse-proxy.md#dashboards-behind-a-link) |
| The screen does not trust the certificate | Most screens then show a warning of their own. Use a [certificate](../install/https.md) it trusts |

More about what a link gives access to: [Security](../install/security.md#dashboard-links).
