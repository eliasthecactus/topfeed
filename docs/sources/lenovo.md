# Lenovo warranty

Looks up the warranty of your Lenovo devices by serial number. Unlike the other integrations it finds no devices of its own: it adds values to devices the sources report and that are in TOPdesk.

You need it only for the warranty data. The button **Lenovo page** on a device works without it, see [Links to other systems](../guide/devices.md#links-to-other-systems).

| | |
| --- | --- |
| Connection | Lenovo's eSupport API, `POST https://supportapi.lenovo.com/v2.5/warranty`, with a client ID. |
| Permissions | A client ID with the role **WebAPI.Warranty**. Lenovo gives it out through your account manager or sales representative, not on its website. |
| What is sent | The serial numbers of Lenovo devices linked to an asset in TOPdesk that is not archived, up to 50 per request. When Lenovo has several devices with the same serial number, TopFeed asks again with the machine type (`21CB`). No names, users or addresses. |
| What is read | The warranties and service contracts of the device with start and end, and the day it was shipped. |
| How often | A new device is looked up in the sync run that links it, then again every 30 days. A device Lenovo does not know is asked for again after 7 days. At most 1'000 serial numbers per run; with more devices, the first lookup is spread over several runs. |
| Matching and last seen | No effect. Lenovo is never a reason to link a device or to call it active. |
| Several of them | Only one Lenovo integration is possible. |

> [!WARNING]
> **Not tested against the real API**
>
> Requests and answers follow Lenovo's published documentation and were only tested with sample data. Not documented are the number of serial numbers Lenovo accepts per request, the format of the dates and the name of the field with the error code. TopFeed accepts several forms, and an answer it cannot read is an error, not a missing warranty. Use "Test connection" and compare a few devices with Lenovo's page before you rely on it.

## Fields

| Field | Key | Value |
| --- | --- | --- |
| Warranty start | `warranty_start` | The day the first service begins |
| Warranty end | `warranty_end` | The day the last service ends |
| Warranty service | `warranty_name` | The name of the service that ends last, for example a support upgrade you bought |
| Shipped on | `shipped_on` | The day Lenovo delivered the device |

You find them:

- on the device page in the panel **Warranty**, with every single service
- on the [TOPdesk card](../admin/topdesk-card.md)
- in [Explore](../guide/explore.md), group **Warranty**: "Warranty end in the next 90 days"
- in TOPdesk, once you map them to a field, see [Dates](../admin/topdesk-mapping.md#dates)

Virtual machines and devices of other manufacturers have none of these values.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `clientId` | | Client ID of the eSupport API (secret) |
| `refreshDays` | 30 | Days until a known warranty is looked up again, 1 to 365 |

## When a lookup fails

The rest of the sync run goes on. The run ends as "partial", the reason is on the Integrations page, and what TopFeed already knows stays on the devices. The next run tries again.

- **Switching the integration off** stops the lookups. The values stay.
- **Deleting it** removes all warranties from TopFeed, and the values leave the devices with the next sync run.
