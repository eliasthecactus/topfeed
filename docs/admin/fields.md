# Custom fields, value rules and model names

The **Fields** page (`/fields`) has three tabs. **Custom fields** adds your own fields next to the built-in ones. **Value rules** change the values a source sends before TopFeed matches and merges the records, for example to split `11 (26200)` into the OS version `11` and the OS build `26200`. **Model names** gives the model numbers of Lenovo a readable name.

## Custom fields

A custom field has a name (shown in the UI), a key and an optional description. Its key in the data is `custom_` plus the key, for example `custom_risk_score`.

| Column | Meaning |
| --- | --- |
| Name | For example "Risk score" |
| Key | Lower-case letters, digits and underscores, at most 40. Filled in from the name; it cannot be changed after saving, because agent scripts and mappings use it. |
| Description | Optional |
| Records | How many records carry a value from the push agent |

A custom field is filled in one of two ways:

- by a **value rule** that writes to it, for example "Combine `{manufacturer} {model}` into Full model"
- by the **push agent**: scripts in its `custom.d` folder print `name=value` lines, see [Own values from the push agent](../agent/own-values.md)
- by a **tag** of an Azure VM, see [Azure](../sources/azure.md)

Once a field exists you can:

- map it to a TOPdesk field on the **TOPdesk mapping** page, like `model`
- use it in **template routing** (which template a device belongs in)
- set its source order on the **Rules** page
- see it on the device page with the source it came from

**Values without a field** lists names that agents send, and tags of [Azure](../sources/azure.md) VMs (`azure_tag_...`), that have no custom field yet. Their values are stored and shown on the device page under the name, but you can map them and use them in rules only after **Add as field**.

Removing a custom field leaves the values on the records. Mappings and rules that use the field can then no longer be chosen; check them on the TOPdesk mapping page.

## Value rules

A rule reads one value of a record, runs it through its steps and writes the result.

| Setting | Meaning |
| --- | --- |
| Name | For your overview |
| On | Switched-off rules are kept but not applied |
| Source | All sources or one, for example only Intune |
| Reads | The value the rule starts with |
| Writes to | The same field (default) or another one, also a custom field |
| Conditions | Optional, all must hold. They test the record's values, like the conditions of template routing, but without groups. |
| Steps | Run from top to bottom, each on the result of the one before |

Steps:

| Step | What it does | Example |
| --- | --- | --- |
| Extract with a pattern | Regular expression. The first group (in brackets) becomes the value, without brackets the whole match. Further groups can be written to other fields. No match: the value stays. | `^(\d+)\s*\((\d+)\)` with group 2 to OS build: `11 (26200)` gives OS version `11` and OS build `26200` |
| Replace | Text, or a regular expression with `$1` and so on in the replacement. Without case distinction. | `Microsoft ` → empty: `Microsoft Windows 11` gives `Windows 11` |
| Text before | Keeps the text before the first occurrence of the separator | `.`: `nb-1001.corp.example.ch` gives `nb-1001` |
| Text after | Keeps the text after the last occurrence of the separator | `\`: `CORP\jdoe` gives `jdoe` |
| Translate (table) | Looks the value up in a table, without case distinction. An entry may use the wildcards `*` (any text) and `?` (one character); with **Regular expressions** on, each entry is a regular expression and "becomes" can use its groups (`$1`). An exact entry wins, then the first entry that matches. "Anything else becomes" applies to values not in the table; empty keeps them. | `Hewlett-Packard` → `HP Inc.`, `VMW*` → `Virtual`, `^(Latitude\|Precision)` → `Dell $1` |
| Combine | Text with placeholders: `{value}` is the current value, `{model}`, `{os_version}`, `{custom_risk_score}` and so on are other values of the same record | `{manufacturer} {value}` |
| Upper case, lower case, capitalize words | | `LATITUDE 7440` → `Latitude 7440` |
| Remove extra spaces | Trims and turns double spaces into one | |
| Value if empty | Sets a value when there is none | `unknown` |

Rules:

- The rules run in order; a later rule sees what the earlier ones wrote.
- An empty result removes the value from the record, so another source can supply it.
- The hostname and the serial number cannot be written by a rule, because matching relies on them. They can be read.
- A regular expression that takes longer than 200 ms is stopped and the value stays as it was.
- Each rule has a **Try a value** box that runs only that rule on a value you type. **Try the rules** runs all rules on this page, saved or not, on the 5'000 most recently received records and lists what would change. Neither stores anything.

### When the rules apply

- A record that a source sends goes through the rules before it is stored. The record keeps the values as the source sent them: on the device page, the record panel shows both ("As sent").
- Saving the Fields page applies the rules again to all stored records, from the values as sent. Only records whose values really change are written, and only their devices are marked. They are merged again in the next sync run, and the changes to TOPdesk appear in the dry run like any other change.
- Matching works with the result. A change of the model or the operating system sends the record through matching again.

## Model names

Windows has the name of the model in one place, for example "HP EliteBook 840 G9". Lenovo writes a number there, `21D8006XMZ`, and the name "ThinkPad P15v Gen 3" somewhere else, where only the push agent looks. So Intune, CrowdStrike and most other tools report the number.

TopFeed shows the name in the field **Model** and keeps the number in the field **Model number** (`model_number`), which you need for spare parts and orders.

- **How it knows the name:** the first four characters of the number are the machine type (`21D8`), and all computers of a machine type have the same name. When one source reports a computer with the number and another one, usually the push agent, reports the same serial number with the name, TopFeed learns the name for the machine type. From then on every computer of this type has it, also those without an agent. Nothing is looked up on the internet.
- **When computers disagree**, the name most of them have counts. A name that was learned stays, also when the computer it came from is gone.
- **When nobody knows the name**, the model stays the number. The **Model names** tab lists these machine types first: type the name there, and it is used from the next sync run on. The support page of Lenovo shows it when you enter the machine type.
- **A name you type counts more** than the learned one, for every device of the machine type whose number a source reports. Empty the field to go back to the learned name.

The name goes to TOPdesk like any other change of the model: it shows in the dry run, and a model someone changed by hand in TOPdesk stays when the field respects manual edits. To have the number in TOPdesk too, map **Model number** to a field on the [TOPdesk mapping](./topdesk-mapping.md) page.

[Template routing](./template-routing.md) and [matching](../guide/matching.md) use the name as well: "Model contains ThinkPad" also holds for a computer that is only in Intune.

> [!NOTE]
> A [value rule](#value-rules) that translates the numbers into names goes on working, but it replaces the number, so **Model number** stays empty for these devices. Remove the rule when you want both.

## The Fields page

Path `/fields`. Three tabs: **Custom fields** (your own fields, and the values agents send without a field, with **Add as field**), **Value rules** (rules that change the values of the sources before merging, with **Try a value** per rule and **Try the rules** on the stored records) and **Model names** (the machine types of Lenovo your sources report, with the number of devices, the name and where it is from).
