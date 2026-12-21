# Extensions

Extensions are scripts you write once on TopFeed's **Extensions** page; the agents fetch them and run them like the scripts in `custom.d`. They need agent 1.5, and a device runs them only when it was installed with the option for it. That is off by default:

| System | Option at install | Folder the agent keeps them in |
| --- | --- | --- |
| Windows | `-AllowExtensions` (or `TOPFEED_ALLOW_EXTENSIONS=1`) | `%ProgramData%\TopFeed\managed.d` |
| Linux | `--allow-extensions` | `/var/lib/topfeed/managed.d` |
| macOS | `--allow-extensions` | `/Library/Application Support/TopFeed/managed.d` |

On the Agent deployment page, step 4 "What TopFeed may do on the device", the switch "Run extensions from TopFeed" adds the option to the commands and downloads. The device keeps the setting until the install command runs again on it, with or without the option; TopFeed cannot change it.

How it works:

1. Each extension has a name (also its file name on the device), a platform (Windows, or Linux and macOS together, or only one of them), and runs on all devices of that platform that allow extensions or only on the device names you list. A listed name matches the full name or the short name.
2. At every check-in TopFeed lists the extensions for the device, each with the SHA-256 of its script, in the signed answer.
3. The agent accepts the list only from an answer signed with the TopFeed key it trusts (agents without a key run no extensions). It downloads new and changed scripts from `GET /api/v1/agent/extensions/{name}`, checks each against the SHA-256 from the signed list, and removes scripts that are no longer listed.
4. At every report it runs them, then the scripts in `custom.d`. Same rules as for own values: SYSTEM or root, 60 seconds each, `name=value` lines, at most 50 values. A value from `custom.d` wins over an extension value with the same name.

To see the values quickly after a change, use "Report on every check-in for 2 hours" on the device page; then add the field on the [Fields page](../admin/fields.md).

> [!WARNING]
> **Extensions run code on the devices**
>
> Whoever is an admin in TopFeed can run scripts as SYSTEM or root on every device that allows extensions. That is why the option is off by default and lies with the device. Every change on the Extensions page is in the audit log with the full script. Approved devices can download the scripts that apply to them: put no passwords or keys into a script.

Switching off: install the agent again without the option (`-AllowExtensions:$false` / `--no-allow-extensions` also works for an update by hand). The agent deletes `managed.d`.

## The Extensions page

Path `/extensions`. Scripts the push agents run on the devices that allow extensions, with their values sent as custom fields. Per extension: name, platform, description, on or off, all devices of the platform or only listed device names (with the devices that match), and the script. The page counts the devices that run extensions. Changes reach the agents at their next check-in.
