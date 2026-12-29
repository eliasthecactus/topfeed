# Support links

Path `/support-links`, in the menu under **Settings**. A physical device has a button that opens the page of this device at its manufacturer, for example **Lenovo page**. It is at the top of the [device page](../guide/devices.md#links-to-other-systems) and of the [TOPdesk card](./topdesk-card.md). Here you change the addresses and add manufacturers.

## Manufacturers TopFeed knows

| Manufacturer | What opens | Good to know |
| --- | --- | --- |
| Lenovo | The support page of the device: warranty, drivers, parts. Servers have a site of their own, so there are two addresses. | |
| Dell | The support page of the device, by its service tag | The address has the language `en-us` in it. Change it if you want another one. |
| HPE | The device in HPE PartSurfer: product and spare parts | No warranty. Also for older ProLiant servers that name HP as their manufacturer. |
| Apple | The page about warranty and AppleCare | Apple asks you to type the characters of a picture first. |

There is no button when

- the device has no serial number, or one that this manufacturer cannot have given (a service tag of Dell has seven characters, for example)
- the device is a virtual machine
- the manufacturer is not in the table.

The manufacturers do not document these addresses, so a new version of a website can break one. What was tried is under [Status and limitations](../status.md#source-adapters).

> [!NOTE]
> The serial number is part of the address. The manufacturer gets it when someone clicks the button, and only then: TopFeed itself never opens these pages.

## Change an address

Type the new address next to the manufacturer and save. The button uses it at once, without a sync run. Empty the field to go back to the address of TopFeed, which shows in grey.

## Add a manufacturer

**Without a button** lists the manufacturers of your physical devices that have none, those with the most devices first.

1. Open the support website of the manufacturer, search one of your devices by its serial number and look at the address in the browser. If it contains the serial number, it can be used here.
2. Click **Add** next to the manufacturer and paste the address.
3. Replace the serial number in it with `{serial}`.
4. Click **Try it**. It opens the page of one of your devices, also before you save.
5. Save.

| Placeholder | Becomes |
| --- | --- |
| `{serial}` | The serial number, as the source reports it |
| `{model}` | The model, for example for a search on the website |

- **The name** must be the one the sources report, or its first words: "Panasonic" also stands for "Panasonic Connect Co., Ltd.". Spellings of well-known manufacturers count as one, for example "HP Inc." and "Hewlett-Packard". HP is not HPE.
- **The address** must start with `https://`, and the name of the website cannot have a placeholder in it.
- **Without a placeholder**, the button opens the same page for every device. That can still help, for example for a page where you paste the serial number.

**HP computers:** HP has a [warranty check](https://support.hp.com/us-en/check-warranty) where you type the serial number, but no documented address that opens a device. `https://partsurfer.hp.com/Search.aspx?searchText={serial}` may show the spare parts. It is not confirmed: add it and click **Try it**.

**Samsung:** no page that opens a device by its serial number is known.
