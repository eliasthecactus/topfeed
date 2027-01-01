# Search

The search box is in the header of every page. Select it, or press **Ctrl+K** (**⌘K** on a Mac), type at least 2 characters, and choose a result with the mouse or with the arrow keys and Enter.

It finds:

| Group | Found by |
| --- | --- |
| Devices | Name and ID of the asset, hostname, serial number, name of the virtual machine, primary user, last logged-on user, IP address, MAC address, [name in DNS](../sources/active-directory.md#dns-names) |
| Not in TOPdesk | The same values of machines that have no asset, and of records that are out of scope |
| Software | Product, publisher, and with one of them the version (`7-zip 24`) |
| Alerts | Title of open and acknowledged alerts |
| Pages and documentation | Name and purpose of a page, and the text of this documentation |

A line below each hit says which value fits, when it is not the name itself.

## How it searches

- **Every word has to be found**, each in any value: `anna 10.20` finds the devices of Anna in that network.
- An **IP address** is found from its start: `10.20.` finds `10.20.0.4`, but `20.0.4` does not.
- A **MAC address** can be written with colons, hyphens, dots or without any: `AA:BB:CC`, `aa-bb-cc-dd-ee-ff`, `aabbccddeeff`.
- A **name in DNS** finds the device it leads to: `intranet.example.com` the web server behind it. Only devices with an asset have such names.
- Upper and lower case are the same. There are no wildcards.
- The best hits come first: a value that is exactly the word, then one that starts with it, then the rest.

Each group shows a few hits. **Show all** below the devices opens the [Devices](./devices.md) page with the same search, where you can also filter. The search field of that page finds the same values.

When you link a machine to an existing asset (Devices, tab [Not in TOPdesk](./devices.md#machines-not-linked-to-an-asset)), the field **TOPdesk asset** searches in the same way, and also in **every other field**: all the asset has in TOPdesk, such as an inventory number or a room, and all its sources report, such as the model. Each hit shows the value it was found by.

The search reads what TopFeed knows since the last sync run. It does not ask the sources.
