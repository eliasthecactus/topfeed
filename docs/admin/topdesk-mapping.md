# TOPdesk mapping

Path `/topdesk-mapping`. Four tabs.

- **Templates**: the hardware templates TopFeed reads, the fallback template and the software template.
- **Template routing**: which template a device belongs in, with **Try the routing**. See [Template routing](./template-routing.md).
- **Field mapping**: per hardware template, which TopFeed value goes to which TOPdesk field, what happens when the field was changed in TOPdesk, and value translations for dropdown fields. **Copy fields** takes the fields of another template.
- **Special fields**: exclude from sync, mute alerts until, serial number, hostname, the optional sources grid, the software fields, and the optional links between software and devices.

**Reload fields from TOPdesk** reads the templates and their fields so that you can pick them from lists. If TOPdesk cannot be reached you can still type field IDs by hand.

## Templates

There are hardware templates and one software template.

**Hardware templates.** TopFeed reads the assets of every hardware template in the list. Each entry has a name in TopFeed, the TOPdesk template (name or ID) and its own fields. Which devices belong in which template is decided by [template routing](./template-routing.md); one template for everything is fine too.

| Name | Default TOPdesk template |
| --- | --- |
| Computer (fallback template) | `Computer` |
| Server | `Server` |
| Phone | `Phone` |
| Tablet | `Tablet` |

**Fallback template.** Where a device goes when no routing rule holds. It also lends its fields: a template that does not map the serial number or the hostname is read with the field of the fallback template.

**Software template.** By default `Software`. Leave it empty to write no software.

**What a device is** (computer, server, phone, tablet, OT device, network device or IoT device) TopFeed takes from its data, whatever template the asset is in: the operating system, the form factor, vCenter (a host or a VM; a VM with Windows 10, 11 or another Windows for workstations is a computer) and, for phones and tablets, the device type or the [model](#phones-and-tablets). The last three come only from [Tenable OT Security](../sources/tenable-ot.md). It decides the [inactivity threshold](./rules.md#inactivity) and whether server type and server role are set, and routing can test it as "Type (TopFeed)". The Devices page filters by it. A physical server whose data look like a desktop (a Linux tower without a server form factor, say) counts as a computer.

Earlier mappings are converted on first read, and where assets go does not change: up to 0.12 every template had a type and a device without a matching rule went in the first template of its type. That becomes routing ("Type (TopFeed) is server: Server"), after your own rules and without flagging, and the first computer template becomes the fallback template. A mapping of 0.2 (one template per type) is converted the same way.

### Phones and tablets

A device with iOS or Android is a phone, unless a source names it a tablet or its model is one of these:

| Tablet | Model |
| --- | --- |
| iPad | contains `iPad`: "iPad Air (5th generation)", "iPad13,16" |
| Samsung | a model number that starts with `SM-X`, `SM-T` or `SM-P`, for example "SM-X306B", or a name with "Galaxy Tab" |

The model is needed because Intune reports an iPad as iOS and an Android tablet as Android, [without saying that it is a tablet](../sources/intune.md#device-type-and-form-factor). Tablets of other makers have no common pattern in their model and count as phones. The inactivity threshold is the same for both. To put them in the template for tablets, [add their models to its routing rule](./template-routing.md#tablets-of-other-makers).

Their operating system family (`os_family`) is iOS or Android, for an iPad iOS.

## Field mapping

Per hardware template, a list of rows. A new template starts with the fields of the first Computer template; **Copy fields** takes them from another template.

| Column | Meaning |
| --- | --- |
| TopFeed value | The merged field, for example `model`, or a [custom field](./fields.md) |
| TOPdesk field | The target field ID |
| When changed in TOPdesk | "Respect manual edits" (default) or "TopFeed always wins". A field that was changed goes back to TopFeed when someone clears it in TOPdesk, see [Protection of manual changes](../guide/merging.md#protection-of-manual-changes) |
| Value translation | For dropdown fields: TopFeed value to TOPdesk option ID, for values that differ from the option name (equal names are translated by themselves) |

A TopFeed value can go into several TOPdesk fields, for example the hostname into "Hostname" and into "Asset tag": add a row for each. TopFeed reads the value back (for matching and the serial number) from the first of these rows; "Read from this field" under another row moves that one to the top. A TOPdesk field can take only one value: the page refuses to save two rows with the same TOPdesk field.

**Dropdown fields.** TOPdesk takes only the ID of one of the dropdown's options, never the text. At every sync TopFeed reads the options of the mapped fields from TOPdesk and turns the value into the option with the same name (case does not matter), or the one the value translation names. A value with no matching option is not written: the device page shows it under "Not written to TOPdesk", and the alert "Value not written to TOPdesk" names every device with that value, one alert per field and value. Add the option in TOPdesk or a translation, for example `VMware, Inc.` to the option "VMware". The next sync merges the affected devices again, writes the value and resolves the alert. For the operating system, an option or translation in the spelling of a source fits too: "Microsoft Windows 11 Enterprise" is taken for `Windows 11 Enterprise`, unless there is an option with exactly this name (see [Operating system](../guide/merging.md#operating-system)).

### Dates

`warranty_end`, `warranty_start` and `shipped_on` are days, written as `2027-05-11`. They fit a text field or a date field. TOPdesk returns a date field with a time; TopFeed compares only the day, in the time zone of the installation, so the same day is not written again. That a real TOPdesk accepts this form in a date field is not confirmed: try it on one template first. If TOPdesk refuses it, use a text field.

### When TOPdesk refuses a value

**A refused value holds back nothing else.** When TOPdesk refuses one field of an update (a wrong option, a value too long), TopFeed writes the other fields of the asset without it. The refused field shows as a failed change in the history and under "Not written to TOPdesk" on the device page, and is tried again in the next run. A failed write never stops the sync run: the run ends as "partial", the other devices are written as usual, and the change waits in the pending list. Only grids are different: after TOPdesk refused a grid write, the other writes of the same grid kind wait for the next run, see [How TopFeed writes a grid](./special-fields.md).

The defaults are listed under [Write-back](../guide/merging.md#write-back-and-manual-changes-in-topdesk).
