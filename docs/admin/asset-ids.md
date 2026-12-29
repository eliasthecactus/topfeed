# Asset-IDs of new assets

Each hardware template (on its tab under **Field mapping**) and the software template (under **Special fields**) can have a pattern for the Asset-ID of the assets TopFeed creates. Below the field the page shows what the pattern gives for one of your devices or software versions.

| Template | Values | Example | Gives |
| --- | --- | --- | --- |
| Hardware | `{hostname}`, `{serial}`, `{manufacturer}`, `{model}` and every other TopFeed value of the field list | `PC-{counter:5}` | `PC-00042` |
| Software | `{product}`, `{version}`, `{publisher}` | `SW-{product} {version}` | `SW-7-Zip 24.08` |

**Writing a pattern.** Text outside braces stays as it is. In braces:

| Placeholder | Gives |
| --- | --- |
| `{hostname}` | The value. Names are not case-sensitive. |
| `{model[3]}` | The first 3 characters |
| `{serial[-6]}` | The last 6 characters |
| `{hostname[2:5]}`, `{hostname[4:]}` | The 2nd to the 5th character; from the 4th on |
| `{model\|upper}` | Filters after `\|`, applied one after another: `upper`, `lower`, `nospace`, `alnum` (letters and digits only), `word` (the first word) |
| `{hostname\|before:.}`, `{model\|after:-}` | The text before or after the first `.` or `-` |
| `{model\|replace: :_}` | Every space replaced with `_` (`replace:X` alone removes X) |
| `{model\|default:PC}` | PC when the value is empty |
| `{counter}`, `{counter:5}` | The next free number, with at least 5 digits |

A cut comes before the filters: `{manufacturer[2]|upper}` gives `HP` for "HP Inc." and `DE` for "Dell Inc."; `{hostname|before:.|upper}` gives `NB-1013` for "nb-1013.kwo.local".

**The counter.** `{counter}` counts per form: `PC-{counter:5}` has one sequence, `{manufacturer[2]|upper}-{counter:4}` one per manufacturer (HP-0001, HP-0002, DE-0001). The next number is one above the highest Asset-ID of that form in TOPdesk, over all templates and archived assets too, and above the highest TopFeed ever gave, so the number of a deleted asset is not given again. On the Devices page the proposed name shows the next free number; the number is only taken when the asset is created. Should TOPdesk refuse the Asset-ID because an asset got it in the meantime, TopFeed takes the next number (up to five tries). An existing numbering continues: with assets up to `PC-00317` in TOPdesk, the next new one is `PC-00318`.

- **Empty pattern** (the default): TOPdesk's automatic numbering when the template has it switched on, else the hostname (hardware) or "product version" (software). A virtual machine [without a hostname](../sources/vcenter.md#virtual-machines-without-a-hostname) gets its name in vCenter or Azure, and any other machine without one its serial number.
- **With a pattern** the Asset-ID is sent even when the template numbers its assets.
- **A value is missing** (a machine without a serial number, say): a hardware asset gets its name as with an empty pattern, a software asset TOPdesk's numbering or "product version", so a pattern never gives the same Asset-ID to many assets. Add `|default:...` to use a text instead. TOPdesk needs every Asset-ID to be unique: use `{counter}` or values that are unique, like the serial number.
- A name that is too long is cut in its longest value, which then ends in "…"; the counter is never cut.
- On the Devices page the pattern only fills in the proposed name; it can be changed before the asset is created.
- Assets that exist keep their Asset-ID: the pattern applies to new assets only.
