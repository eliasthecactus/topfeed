# Roll out to many devices

The Agent deployment page, section "Roll out to many devices", offers ready-made files. Each contains the agent script with what is chosen on the page: the server address, the enrollment key, the certificate setting and whether TopFeed may update the agent and run extensions. They start without parameters, install the agent when it is missing and leave an installed agent alone (it keeps its ID and approval). The agent script itself is unchanged inside them.

| File | For | What it does |
| --- | --- | --- |
| `topfeed-agent-install.ps1` | Intune platform script (Windows), GPO computer startup script | Installs the agent as SYSTEM when the scheduled task or `config.json` is missing. The agent script is inside, gzip-compressed and Base64-encoded (Intune takes scripts up to 200 KB); its SHA-256 is checked before it is written to a folder only SYSTEM and Administrators can open and run with `-Install` in 64-bit Windows PowerShell. Exit code 0 or 1. |
| `topfeed-agent-detect.ps1` | Intune Remediations, detection | Exit code 1 when the scheduled task is missing or disabled, the installation is incomplete, or the agent has not reported for 7 days (counted from the installation when it has not reported yet). Prints the reason or "Healthy, last report ...". |
| `topfeed-agent-remediate.ps1` | Intune Remediations, remediation | Like the install script, but installs again in any case. |
| `topfeed-agent-install.sh` | Intune shell script (macOS), Jamf, any tool that runs a script as root on macOS or Linux | Installs the agent when its `agent.conf` is missing (`FORCE=1` installs again). The agent script follows in a here-document, readable as it is. |
| `topfeed-agent.yml` | Ansible (Linux) | Installs the agent on hosts without `/etc/topfeed/agent.conf`. The script is in the playbook, marked `!unsafe` so Ansible copies it without templating; the copy is removed afterwards. |

A file with an enrollment key in it is a credential: its download is recorded in the audit log. Without a key every device waits for approval.

## Intune (Windows)

1. Intune admin center: **Devices > Scripts and remediations > Platform scripts > Add > Windows 10 and later**.
2. Upload `topfeed-agent-install.ps1`. Run this script using the logged on credentials: **No**. Enforce script signature check: **No**. Run script in 64 bit PowerShell Host: **Yes**.
3. Assign it to a device group. Intune runs a platform script once per device; the result is under **Device status**.

## Intune Remediations

1. **Devices > Scripts and remediations > Remediations > Create**.
2. Detection script `topfeed-agent-detect.ps1`, remediation script `topfeed-agent-remediate.ps1`. Logged-on credentials **No**, signature check **No**, 64-bit PowerShell **Yes**.
3. Assign it to a device group with the schedule **Daily**.

Remediations alone also install the agent on devices that never had it. They need the Windows license Microsoft requires for Remediations (for example Windows Enterprise E3 or E5).

## Group policy

1. Copy `topfeed-agent-install.ps1` to a share the computers can read, for example `\\corp.example.ch\NETLOGON`.
2. Group Policy Management: a policy linked to the OU with the computers, **Computer Configuration > Policies > Windows Settings > Scripts (Startup/Shutdown) > Startup**.
3. On the **Scripts** tab add `powershell.exe` with the parameters `-NoProfile -ExecutionPolicy Bypass -File \\corp.example.ch\NETLOGON\topfeed-agent-install.ps1`. The "PowerShell Scripts" tab follows the execution policy and may block the unsigned script.

Every user who can read the share can read an enrollment key in the file. Let only Domain Computers read it, give the key an end date and delete it after the rollout.

## Intune (macOS)

1. **Devices > Scripts and remediations > Platform scripts > Add > macOS**.
2. Upload `topfeed-agent-install.sh`. Run script as signed-in user: **No**. Hide script notifications: **Yes**. Script frequency: **Every 1 day** (it does nothing where the agent is installed, so this reinstalls a removed agent). Retries: **3**.

## Linux (Ansible)

```bash
ansible-playbook -i inventory.ini topfeed-agent.yml
```

The playbook needs `become` (sudo) on the hosts. Limit it with `-l <group>`.
