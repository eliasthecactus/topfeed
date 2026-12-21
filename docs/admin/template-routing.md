# Template routing

Routing decides which template a device belongs in. The rules are checked from top to bottom, and the first rule whose conditions all hold decides. When none holds, the device goes in the fallback template.

By default there are three rules: Type (TopFeed) is server, phone or tablet, to the template of that name; everything else goes in the fallback template, Computer. To put everything in one template, remove the rules. To split notebooks and desktops, add a template and a rule "Form factor is desktop".

A condition tests one value of the device:

| Value | Examples |
| --- | --- |
| Type (TopFeed) | computer, server, phone, tablet, OT device, network device, IoT device: what TopFeed derives from the data |
| Form factor (chassis type) | notebook, desktop, tablet, server, virtual |
| Model, Manufacturer, Operating system | `ThinkPad`, `Lenovo`, `Windows 11` |
| Virtual | yes or no |
| Device type (Intune), OU path, Domain, Hostname | `Clients/Notebooks`, `NB-` |
| Server type, Server role | virtual or bare metal; os or hypervisor |
| Reported by | a source, for example Intune |

Comparisons: is, is not, contains, does not contain, starts with, matches (regular expression), is empty, is not empty. They ignore upper and lower case. For an unknown device a condition holds when one of its records has the value.

The form factor (chassis type) is reported by the push agent, CrowdStrike and Intune. TopFeed brings them to one vocabulary: notebook, desktop, tablet, phone, server, virtual. "Laptop" (CrowdStrike, Intune) becomes notebook, "Mini Tower" becomes desktop.

Routing is used in two places:

- **New assets**: the template proposed when you create an asset on the Devices page, and the one used when an approved push agent creates its asset.
- **Existing assets**: a rule with **Flag assets that are in another template** switched on raises a **Wrong template** alert for an asset it holds for that is in another template, and the device page says so. Switched off, the rule only decides where new assets go. The default rules do not flag; new rules do. The fallback template never flags. TopFeed never moves an asset to another template.

**Try the routing** runs the routing on the page, saved or not, on the current data: how many assets a rule holds for, which would be flagged, and how many are in another template without being flagged. Nothing is changed.
