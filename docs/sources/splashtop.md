# Splashtop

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
| Role | A source like the others: it follows the source order under Rules (last by default) and counts for "last seen". Its inventory counts by the date it was reported (see [merging](../guide/merging.md#stale-sources)). |

> [!WARNING]
> **Used with one real gateway, never with the cloud**
>
> The gateway's paths and field names come from Splashtop's On-Prem API reference (version 3.38). It has been used with a real gateway (3.42); whether every gateway gives the serial numbers and the hardware is not known. Splashtop documents only manufacturer, model, operating system and software; TopFeed looks for the rest under likely names. The cloud's field names are assumptions; the adapter accepts several spellings per field. Use "Test connection" and check the first records on the Devices page before you rely on this source.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `deployment` | `cloud` | `onprem` for a Splashtop On-Prem gateway, `cloud` for the Splashtop cloud |
| `gatewayUrl` | | On-Prem: address of the gateway's web console, https only |
| `clientId` | | On-Prem: API client ID |
| `clientSecret` | | On-Prem: API client secret (secret) |
| `readInventory` | `true` | On-Prem: read serial number, hardware, operating system, domain and last user from the inventory (gateway 3.38 or later). Software is not read |
| `sessionLink` | | Link that starts a session, see [below](#a-button-that-starts-a-session) |
| `baseUrl` | `https://webapi.splashtop.com` | Cloud: API address |
| `teamId` | | Cloud: team ID |
| `pathTemplate` | `/api/open/v1/teams/{teamId}/computers?page={page}&per_page={pageSize}` | Cloud: request path |
| `pageSize` | 100 | Cloud |
| `apiToken` | | Cloud: secret |
| `csvPath` | | Read a CSV export from this path instead of the API |

## A button that starts a session

Every device that is in Splashtop has the button **Splashtop web console**, on its page and on the [TOPdesk card](../admin/topdesk-card.md). It opens the address of your gateway, or the cloud console.

With a "Link that starts a session" the device also has the button **Start session**, which opens the Splashtop app on the computer of the person who clicks, with this device. Splashtop does not publish the format of that link for On-Prem, so TopFeed cannot fill it in:

1. In the Splashtop web console, start a session with any computer.
2. The browser asks whether it may open the Splashtop app. Find out the link behind it, for example in the developer tools (F12): it starts with `st-` or `splashtop`.
3. Enter this link and replace the part that names the computer:

| Placeholder | Is replaced with |
| --- | --- |
| `{uuid}` | The ID of the computer in Splashtop, on a gateway its UUID |
| `{mac}` | The MAC address without separators, `3C5282AABBCC` |
| `{macWithColons}` | The MAC address with colons, `3C:52:82:AA:BB:CC` |

An example of the form, not a link known to work: `st-business://com.splashtop.business?uuid={uuid}`.

- Allowed are links of the Splashtop app and, for a session in the browser, `https` links to the address of your own gateway. Everything else is refused, because these links are on every device.
- The person needs the Splashtop app and signs in there as always. TopFeed knows no Splashtop password and puts none into the link. Remove session IDs and tokens from a link you copied.
- A browser cannot tell a page whether an app was started. When nothing happens, use the button for the web console next to it.
- The button appears only when the Splashtop record is certainly this device, see "Identifiers for matching" above.
- TOPdesk can stop links to apps inside its page. This was not tried in a real TOPdesk; the buttons in TopFeed are not affected.
