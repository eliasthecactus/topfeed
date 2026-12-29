# AI assistants

Path `/ai-assistants`, in the menu under **Inventory**. Assistants such as Claude or GitHub Copilot can answer questions about your devices with the data of TopFeed: "Which Windows devices have not been seen for 30 days?", "Who uses NB-1013, and is its drive encrypted?", "How many computers still have 7-Zip older than 24?".

TopFeed is a server for the Model Context Protocol (MCP), which most assistants support. It is **read-only**: there is no tool that changes TopFeed, TOPdesk or a device. It is **off** until an admin switches it on.

> [!WARNING]
> What an assistant reads goes to the provider of its model, for example Anthropic or Microsoft. That includes names of users, unless you keep them back. Check that your agreement with the provider covers it before you switch this on.

## Before you start

| You need | Where from |
| --- | --- |
| The switch | An admin sets **Let AI assistants read the inventory** and saves |
| The address, for example `https://topfeed.example.com/mcp` | The AI assistants page, with a copy button |
| An access key | An admin creates it on the same page. It is shown once. |
| A certificate the assistant trusts | See [HTTPS](../install/https.md). Assistants refuse a self-signed certificate. |
| An open way to TopFeed | HTTPS (TCP 443) to `/mcp`. For a proxy that passes only certain paths, see [Reverse proxy](../install/reverse-proxy.md#ai-assistants). |

Use one key per person or assistant: then one can be revoked without breaking the others, and the server log says which key asked.

## Connect

The page shows these steps with your address filled in.

### Claude Code

```bash
claude mcp add --transport http --scope user topfeed https://topfeed.example.com/mcp --header "Authorization: Bearer <key>"
```

Then start Claude Code and type `/mcp` to see that **topfeed** is connected. The key is stored in the configuration of Claude Code on your computer.

### VS Code with GitHub Copilot

Open the command palette, choose **MCP: Open User Configuration**, and add this. VS Code asks for the key once and keeps it outside the file.

```json
{
  "servers": {
    "topfeed": {
      "type": "http",
      "url": "https://topfeed.example.com/mcp",
      "headers": {
        "Authorization": "Bearer ${input:topfeed-key}"
      }
    }
  },
  "inputs": [
    {
      "type": "promptString",
      "id": "topfeed-key",
      "description": "TopFeed key",
      "password": true
    }
  ]
}
```

### Other assistants

Add a remote MCP server with the transport **Streamable HTTP** (often only called HTTP), the address, and one of these headers. There is no sign-in with OAuth.

| Header | Value |
| --- | --- |
| `Authorization` | `Bearer <key>` |
| `X-API-Key` | The key alone |

> [!NOTE]
> An assistant that runs in the cloud, for example in the browser or in Microsoft Copilot Studio, connects from there and not from your computer. It only reaches TopFeed when `/mcp` can be reached from the internet. If you open it, open that path only, and only for the addresses the provider names.

What was tried and what was not is on the page [Status and known limitations](../status.md).

## What an assistant can ask

| Tool | What it answers |
| --- | --- |
| `search` | Devices, machines without an asset, software and open alerts by any text, like the [search box](./search.md) |
| `get_device` | One device: TOPdesk fields, values from the sources with their source, network adapters, drives, open alerts, recent changes, and its software on request |
| `list_fields` | The fields of the inventory, and how each can be compared |
| `query_inventory` | Filters, lists, sorts and counts devices, software and installations, like [Explore](./explore.md) |
| `list_alerts` | Alerts by status, type or device, with their number per type |
| `list_changes` | Values that changed on devices, up to 365 days back |
| `list_machines_not_in_topdesk` | Machines a source reports that have no asset |
| `get_status` | How recent the data is, and whether all integrations work |

An answer holds up to 200 rows, and an assistant can read on from there. For numbers it should count with `query_inventory` rather than add up rows itself: if a number matters, ask how it was counted, or check it in Explore. Software that is [not tracked](./software.md) is left out, as in Explore.

## What it may read

Under **Choose fields**, an admin takes single values away from all assistants. What is off is in no answer: not on a device, not in a search, a count, a change or the title of an alert.

- A value and the TOPdesk field TopFeed writes it to go together. If you switch off one, the other is off too, in every template.
- A field that is off for [Excel and Power BI](./excel-and-power-bi.md) is off here as well.
- **Last logged-on user** is off to begin with.
- **Local accounts and remote access** from the push agent have a switch of their own, off by default.
- The name of an asset is always told. If your assets are named after people, keep that in mind.
- A TOPdesk field that TopFeed does not fill is only a field. If someone types user names into one, switch it off by itself.

The text of an alert is only told when it is made of statuses, sources and times. The texts of other alerts can quote values, addresses or what a device logged, so an assistant gets their title and a link.

## How safe is it

- Without the switch the address answers 404, also with a good key. Without a key for assistants it answers 401. Other keys do not work.
- Over plain HTTP it answers 403, and a page of another site cannot use it from someone's browser.
- **Names, descriptions and software titles come from the devices.** Someone who controls a device can put a text into them that tries to give an assistant orders. TopFeed tells assistants to treat all values as data, but no assistant follows that without fail. This server can change nothing, so take care with the *other* tools you give the same assistant, and look at what it wants to do before you agree.
- An assistant can be wrong. Do not let it decide alone what is retired, wiped or blocked.

Creating and revoking a key and every change of the switch and the fields is in the [audit log](../admin/audit-log.md). Single questions are not: the server log has the name of the key and of the tool, not what was asked.

## Problems

| What you see | Reason |
| --- | --- |
| 404 | AI assistants are switched off, or a proxy does not pass on `/mcp` |
| 401 | The key is missing, revoked, or made for something else |
| 403, "over HTTPS" | Plain HTTP, or TopFeed does not trust the proxy in front of it |
| 403, "pages of other sites" | The request came from a web page with another address |
| 429 | More than 300 requests per client address and minute, see [Configuration](../install/configuration.md) (`Assistants__RequestsPerAddressPerMinute`) |
| An error about the certificate | The computer of the assistant does not trust the certificate. Programs based on Node.js, such as VS Code extensions, may need your own certificate authority in the variable `NODE_EXTRA_CA_CERTS`. |
| "There is no field ..., or it is kept back" | The field has another name, or it is switched off under **Choose fields** |
| Old numbers | The assistant reads the state of the last sync run. Ask it for the status of TopFeed. |
