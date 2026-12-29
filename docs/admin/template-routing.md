# Template routing

Routing decides which template a device belongs in. The rules are checked from top to bottom, and the first rule that holds decides. When none holds, the device goes in the fallback template.

By default there are three rules: Type (TopFeed) is server, phone or tablet, to the template of that name; everything else goes in the fallback template, Computer. To put everything in one template, remove the rules. To split notebooks, desktops and virtual desktops, see the [examples](#examples).

A condition tests one value of the device:

| Value | Examples |
| --- | --- |
| Type (TopFeed) | computer, server, phone, tablet, OT device, network device, IoT device: what TopFeed derives from the data |
| Form factor (chassis type) | notebook, desktop, tablet, server, virtual |
| Model, Manufacturer, Operating system | `ThinkPad`, `Lenovo`, `Windows 11` |
| Virtual machine | yes or no, for clients and servers alike. From vCenter, Azure, the push agent and Tenable OT Security |
| Device type (Intune), OU path, Domain, Hostname | `Clients/Notebooks`, `NB-` |
| Server type, Server role | virtual or bare metal; os or hypervisor |
| Reported by | a source, for example Intune |

Comparisons: is, is not, contains, does not contain, starts with, matches (regular expression), is empty, is not empty. They ignore upper and lower case. An operating system can be written as TopFeed [names it](../guide/merging.md#operating-system) ("Windows 11 Enterprise") or as a source does ("Microsoft Windows 11 Enterprise"). For an unknown device a condition holds when one of its records has the value.

The form factor (chassis type) is reported by the push agent, CrowdStrike and SentinelOne, as far as they know it, and by Intune if Microsoft Graph [delivers it](../sources/intune.md#device-type-and-form-factor). TopFeed brings them to one vocabulary: notebook, desktop, tablet, phone, server, virtual. "Laptop" (CrowdStrike, Intune) becomes notebook, "Mini Tower" becomes desktop. A device that only other sources report has no form factor.

**Type (TopFeed)** of a virtual machine: with Windows 10, 11 or another Windows for workstations it is a computer, otherwise a server.

## And, or, groups

A rule says how its conditions are combined:

| Choice | The rule holds when |
| --- | --- |
| all of these hold | every condition holds ("and") |
| at least one of these holds | one condition is enough ("or") |
| none of these holds | no condition holds ("not") |

**Add group** puts conditions together that count as one, like brackets. A group has its own choice and can contain groups, up to three levels deep. So "Virtual machine is yes, and at least one of: hostname starts with VDI-, directory OU contains Clients" is one condition and one group.

A rule or group without a condition cannot be saved.

## Examples

Notebooks, desktops and virtual desktops, each in a template of its own. Put the rules in this order:

| Rule | Conditions | Template |
| --- | --- | --- |
| Virtual desktops | all of: Type (TopFeed) is Computer, Virtual machine is Yes | Virtual |
| Notebooks | at least one of: Form factor is Notebook, *group* | Notebook |
| Desktops | at least one of: Form factor is Desktop, *group* | Desktop |

The *group* is for devices without a form factor, by their model: "all of: Form factor is empty, Model matches (regular expression) ...", for example

- notebooks: `Latitude|ThinkPad|EliteBook|ProBook|ZBook|MacBook|Surface Laptop`
- desktops: `OptiPlex|ThinkCentre|EliteDesk|ProDesk|Mac mini|iMac`

Use the names of your own models. The filter "Form factor is empty" in a rule, with **Try the routing**, shows how many devices need the group at all.

### Tablets of other makers

TopFeed recognises iPads and Samsung tablets [by their model](./topdesk-mapping.md#phones-and-tablets). For other Android tablets, add their models to the rule for tablets and move it above the rule for phones, because the first rule that holds decides:

| Rule | Conditions | Template |
| --- | --- | --- |
| Tablets | at least one of: Type (TopFeed) is Tablet, Model contains *part of the model name* | Tablet |
| Phones | Type (TopFeed) is Phone | Phone |

"Type (TopFeed)" of such a tablet stays Phone.

## Where routing is used

- **New assets**: the template proposed when you create an asset on the Devices page, and the one used when an approved push agent creates its asset.
- **Existing assets**: a rule with **Flag assets that are in another template** switched on raises a **Wrong template** alert for an asset it holds for that is in another template, and the device page says so. Switched off, the rule only decides where new assets go. The default rules do not flag; new rules do. The fallback template never flags. TopFeed never moves an asset to another template.

**Try the routing** runs the routing on the page, saved or not, on the current data: how many assets a rule holds for, which would be flagged, and how many are in another template without being flagged. Nothing is changed.
