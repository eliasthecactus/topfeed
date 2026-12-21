# Own values

The agent can send values it does not collect itself, for example a risk score from the registry or the output of a command. Put a script into the `custom.d` folder of the installed agent:

| System | Folder | Scripts |
| --- | --- | --- |
| Windows | `%ProgramData%\TopFeed\custom.d` | `*.ps1`, `*.cmd`, `*.bat` |
| Linux | `/etc/topfeed/custom.d` | executable files |
| macOS | `/Library/Application Support/TopFeed/custom.d` | executable files |

Each script prints one line per value, `name=value`. Names are lower-case letters, digits and underscores (at most 40, upper-case letters are turned into lower case), values at most 1'000 characters. Lines starting with `#` and other lines are ignored. If two scripts print the same name, the later script (by file name) wins. At most 50 values are sent.

```powershell
# %ProgramData%\TopFeed\custom.d\risk.ps1
$risk = (Get-ItemProperty 'HKLM:\SOFTWARE\Vendor\Agent' -ErrorAction SilentlyContinue).RiskScore
if ($risk) { "risk_score=$risk" }
```

```bash
#!/bin/sh
# /etc/topfeed/custom.d/50-backup  (chmod 700, owned by root)
echo "last_backup=$(cat /var/lib/backup/last-success 2>/dev/null)"
```

The values are sent as `custom_values` and stored as custom fields (`custom_risk_score`). Add the field on the [Fields page](../admin/fields.md), which also lists the names agents already send; then map it to TOPdesk like any other field.

Safety:

- The scripts run with the agent's rights, SYSTEM or root, on every report, each for at most 60 seconds. A script that fails or takes too long is logged and skipped; the report is sent anyway.
- They run only when the agent runs as administrator or root, and only when nobody else can change them. On Windows the folder inherits the permissions of the installation folder (SYSTEM and Administrators only); if another user or group may write there, no script is run and the log says so. On Linux and macOS the folder (a real folder, no symlink) and each script must belong to root and must not be writable by group or others.
- Updating the agent (installing it again) keeps the folder. Uninstalling removes it.
- `-DryRun` or `--dry-run` shows the values under `custom_values`, so you can check a script before the values reach TopFeed.

To roll a script out to many devices without copying it, use an [extension](./extensions.md).
