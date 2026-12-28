# TOPdesk

TOPdesk is both the starting point and the target, not a source of device facts.

| | |
| --- | --- |
| Connection | HTTPS with Basic authentication (operator login and application password). |
| What is read | All assets of the mapped templates, the template field definitions and, for write-back, the current field values. |
| What is written | Field updates, new assets (only on request by an admin), software assets and their device lists, asset links between VMs and hosts, incidents. |
| Throttling | 5 requests per second and 4 parallel requests by default. On HTTP 429 the client waits (at most 60 seconds per wait) and retries up to 5 times. While it waits, the other requests to the same TOPdesk wait too. |
| Asset lists | Read page by page until TOPdesk returns an empty page, so a page size that TOPdesk caps below `pageSize` loses nothing. If TOPdesk returns the same page twice, the read fails instead of passing off a part of the inventory as all of it. A field that TOPdesk refuses in the list is left out with a warning in the log; the other fields are still read. |

> [!WARNING]
> **Unverified**
>
> Reading templates and assets, updating fields and the request that creates an asset work with a real TOPdesk. Archiving, data grids, links and some special requests are still assumptions about its Asset Management API. See [Status and known limitations](../status.md#topdesk-api-assumptions).

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `baseUrl` | | HTTPS address of TOPdesk |
| `username` | | Operator login |
| `applicationPassword` | | Application password of that operator (secret) |
| `requestsPerSecond` | 5 | Throttle |
| `maxConcurrency` | 4 | Parallel requests |
| `pageSize` | 100 | Assets per page |
| `assetFields` | | Field IDs to read, separated by commas. Empty: all fields of the template except data grids. If you set it, include every mapped field and the [card key](../admin/topdesk-card.md): TopFeed cannot write a hardware field it does not read. |
| `archiveReasonId` | | Archive reason to use |

The status field is chosen on the [TOPdesk mapping](../admin/special-fields.md) page.
