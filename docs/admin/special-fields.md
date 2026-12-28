# Special fields

Fields in TOPdesk with a fixed purpose, chosen on the tab **Special fields** of the TOPdesk mapping page. The data grids are described under [Lists on the asset](./topdesk-grids.md).

| Purpose | Default field ID |
| --- | --- |
| Exclude from sync (yes/no) | `ignore_dynamic_sync` |
| Status (optional) | empty: TOPdesk's own `@status` |
| Mute alerts until (date) | `suppress_alerts_until` |
| Serial number | `serial` |
| Hostname | `hostname` |
| Sources (data grid, optional) | empty: not written |
| Installed software (data grid, optional) | empty: not written |
| Network (data grid, optional) | empty: not written |
| Drives (data grid, optional) | empty: not written |
| Local accounts (data grid, optional) | empty: not written |
| Card key (text, optional) | empty: not written (see [TOPdesk card](./topdesk-card.md)) |
| Software: product name | `product` |
| Software: version | `version` |
| Software: publisher | `publisher` |
| Software: installed on (data grid) | `installed_on` |
| Software: link to devices (link type, optional) | empty: no links |
| Software: remove when unused (checkbox, optional) | empty: no checkbox |
| Software: status for unused software | `unused` |
| Software: status for software in use again | empty (the status is left as it is) |
| Software: card key (text, optional) | empty: not written |
| Software: Asset-ID of new software assets | empty (see [Asset-ID of new assets](./asset-ids.md)) |

## Your own field IDs

The field IDs above are defaults in the code. Your TOPdesk templates will have their own IDs. Use "Reload fields from TOPdesk" and pick the fields from the list.

## The status field

This field says whether an asset is in use, in stock or retired. The status lists on the Rules page (in use, inactive, retired) compare with it, and "Set the status in TOPdesk" writes it. Leave it empty for TOPdesk's own `@status`, which is its impact status (OPERATIONAL or IMPACTED) and says nothing about use. For a dropdown, TopFeed reads the option name and compares it with the lists (case ignored); when it writes a status, it sends the ID of the option with that name. A status the dropdown does not offer is not written, and the write fails with a message. After you change the field, the next sync reads all assets again. Up to TopFeed 0.12.19 this was the setting `statusFieldId` of the TOPdesk integration; the update moves it here.
