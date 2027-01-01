# New in the inventory

Path `/new`, in the menu under **Overview**. What came into the inventory today, in the last 7 days or in the last 30 days. Everyone who can sign in sees it.

| Tab | Lists |
| --- | --- |
| Assets | TOPdesk assets TopFeed had not read before |
| DNS names | Static names and aliases added to a DNS zone, with the device they lead to. Needs the Active Directory integration with [Also read DNS names](../sources/active-directory.md#dns-names). |
| Software products | Products that no device had before |
| Software versions | New versions of products that were there before. The versions that came together with a new product are left out. |
| Installed on devices | Programs on a device that did not have them before |

Each tab shows how many there are in the chosen period. The newest come first. Click a column title to sort in another way, and a name to open the page of the device or product. **Search** looks through the tab that is open.

The number of each, for today, 7 and 30 days, is also a ready tile for a [dashboard](./dashboards.md#tiles): **New in the inventory**. It names no devices.

## What does not count as new

The list is about what changed in your company, not about what TopFeed learned. So the following is left out:

| Left out | Why |
| --- | --- |
| The assets of the first read of a TOPdesk template | They were there before TopFeed. This also holds for a template you map later. |
| The names of the first reading of a DNS zone | The same |
| The software on the first list of a device, or of a source on a device | It was installed then or at any time before, see [Since when a product is installed](./software.md#since-when-a-product-is-installed). A rollout of the push agent therefore does not fill the page. |
| An update, under "Installed on devices" | The device had the program before. A version that no device had is under "Software versions". |
| Products and versions that were merged or got another name | They are as old as the oldest of them |
| A DNS name that only got another address, and names a computer registers by itself | Only the name counts, and only static entries |
| Archived assets, and products that are not tracked | They are not part of the inventory you look at |

## Good to know

- **A new asset brings its software along.** Its programs are not listed one by one under "Installed on devices". A product that no other device has is listed under "Software products".
- **Machines that are not in TOPdesk** are not on this page. They are on the Devices page, tab [Not in TOPdesk](./devices.md#machines-not-linked-to-an-asset).
- **New since** is the time TopFeed first saw it. For a program it is the time of the report that first listed it, and the day it was installed has its own column.
- What is gone again is not listed: a program that is no longer reported, a name that was deleted. When it comes back after it was removed, it is new again.
- **After the update to this version**, new assets, products and installations of the last weeks are listed at once, because TopFeed had their dates already. DNS names and updates to new versions are listed from the update on.
