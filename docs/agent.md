# Push agent

The push agent is a script that runs on the device itself, collects inventory and sends it to TopFeed over HTTPS. It is the most accurate source, because it sees the hardware directly and knows the IDs the device has in other systems.

There are two scripts:

| Script | Platforms | Needs |
| --- | --- | --- |
| `topfeed-agent.ps1` | Windows 10 and 11, Windows Server 2016 and later | Windows PowerShell 5.1 or PowerShell 7 |
| `topfeed-agent.sh` | Linux (Debian, Ubuntu, RHEL, Rocky, Alma, SUSE, Arch, Alpine with bash) and macOS 12 and later | bash 3.2 or later, curl |

!!! warning "Test status"
    The Unix script was run on macOS and in Ubuntu and Rocky containers, including the systemd timer. The macOS LaunchDaemon installation as root was not tested. The Windows script has **not been run on real Windows**: only its syntax and logic were checked with PowerShell 7 on macOS and with PSScriptAnalyzer. Test it on a few machines with `-DryRun` first.

## What the agent collects

| Group | Data |
| --- | --- |
| Identity of the machine | Hostname, serial number, SMBIOS UUID, manufacturer, model, chassis type, virtual or physical |
| Operating system | Family, name, version, build |
| Hardware | CPU, RAM, built-in drives: model, size, type and (from agent 1.7) the volumes on them with size, used space and encryption. USB drives and memory cards are left out. |
| Security | Disk encryption of the OS volume (BitLocker on Windows) with method and protectors, Secure Boot, TPM presence and version |
| IDs in other systems | Entra device ID, Active Directory object GUID, Intune device ID, Falcon agent ID, Splashtop ID, domain |
| User | Last logged-on user |
| Network | Adapters with MAC address, type, bus, physical flag, description, IP addresses, default gateways, DNS servers and whether the address comes from DHCP |
| Software | Installed software with name, version, publisher, scope, MSI upgrade code or package family name, architecture |
| Accounts and access | Only when the device and TopFeed both allow it (agent 1.8): local accounts, administrators, user profiles, fingerprints of SSH keys, Remote Desktop, SSH, WinRM and the firewall. See [Accounts and access](#accounts-and-access). |

Software collection can be switched off with `-NoSoftware` or `--no-software`. Anything else can be added with your own scripts, see [Own values](#own-values).

On Windows, per-user installations are read for users who are logged on. Profiles that are not loaded are not read, and the report says so with the flag `all_user_profiles_enumerated`. If more than 5'000 software entries are found, the list is cut and `software_inventory_complete` is false.

Run the agent with administrator or root rights. Without them the serial number, the SMBIOS UUID, the Falcon ID and the Store apps may be missing.

!!! warning "Unverified registry locations"
    Where Windows stores the Splashtop ID (value `SUUID`) and the Falcon agent ID is assumed from documentation and was not confirmed on real installations.

## How a run works

```mermaid
flowchart TD
    A["Start (schedule or manual)"] --> L["Take the run lock"]
    L --> C["Collect inventory"]
    C --> D{"Dry run?"}
    D -->|"yes"| P["Print the JSON, stop"]
    D -->|"no"| S{"Secret stored?"}
    S -->|"no"| E["Create secret, register<br/>POST /api/v1/agent/enroll"]
    S -->|"yes"| I
    E --> I["Send inventory<br/>POST /api/v1/ingest/device"]
    I --> R{"Answer"}
    R -->|"202 accepted"| OK["Done"]
    R -->|"202 pending_approval"| W["Done. Data is held until an admin approves."]
    R -->|"401"| F["Delete the secret,<br/>register again, send once more"]
    R -->|"403"| X["Rejected by an admin. Stop."]
    R -->|"429 or 5xx or unreachable"| T["Retry, then wait for the next scheduled run"]
```

- The **agent ID** is a random UUID that the agent creates on its first run and keeps in a file.
- The **secret** is a random value that the agent creates itself and sends once when it registers. The server stores only a hash.
- The agent needs **no API key** to report. Each report carries the headers `X-Agent-Id` and `X-Agent-Secret`.
- An **enrollment key** is optional. It only saves the approval step. It is removed from the agent's configuration after the first successful registration.

See [Enrolment and approval](agent-enrolment.md) for the server side.

## Install on Windows

Run in PowerShell as administrator. Replace the server address with yours. The **Agent deployment** page of the admin UI shows these commands with your address filled in.

=== "One command, wait for approval"

    ```powershell
    irm https://topfeed.example.com/agent/windows | iex
    ```

=== "One command, with enrollment key"

    ```powershell
    $env:TOPFEED_ENROLLMENT_KEY='tf_xxx'; irm https://topfeed.example.com/agent/windows | iex
    ```

=== "One command, explicit parameters"

    ```powershell
    & ([scriptblock]::Create((irm https://topfeed.example.com/agent/windows))) -Install -EnrollmentKey tf_xxx
    ```

=== "Downloaded script"

    ```powershell
    .\topfeed-agent.ps1 -Server https://topfeed.example.com -Install
    ```

Running the command again on a device that has the agent installs the server's current script over it. The agent keeps its ID, its approval and what it learned from TopFeed. Certificate check, updates and extensions are set as the command says. Without elevation the command does not report from a device that has the agent: it would register a second agent for the user, so it stops with a message.

Test and remove:

```powershell
.\topfeed-agent.ps1 -Server https://topfeed.example.com -DryRun
.\topfeed-agent.ps1 -Uninstall
```

| Parameter | Meaning |
| --- | --- |
| `-Server <url>` | Base URL of TopFeed. |
| `-EnrollmentKey <key>` | Optional. Approves the device without waiting for an admin. Alias `-ApiKey`. |
| `-Install` | Copies the script to `%ProgramData%\TopFeed`, writes `config.json` and registers the scheduled task. |
| `-Uninstall` | Removes the task and the installation. |
| `-DryRun` | Collects and prints the data, sends nothing. |
| `-Update` | Downloads the current script from the server and installs it with the same settings. See [Update the agent](#update-the-agent). |
| `-Scheduled` | Used by the scheduled task: checks in first and reports only when TopFeed asks for it. |
| `-IntervalHours <n>` | Report interval when TopFeed cannot be asked (unreachable, or a TopFeed before 0.5), 1 to 24, default 4. Normally TopFeed sets the rhythm. |
| `-NoSoftware` | Does not collect software. With `-Install` it is stored in `config.json` and applies to every scheduled run. |
| `-NonPersistentVdi` | Marks the device as a non-persistent virtual desktop, which is reset at every log-off. TopFeed then treats it like a persistent VDI device (class "VDI"). Stored in `config.json` with `-Install`. |
| `-Insecure` | Accepts a server certificate the device does not trust, for example the self-signed one. Alias `-SkipCertificateCheck`. See [Untrusted server certificate](#untrusted-server-certificate). |
| `-Insecure:$false` | Checks the certificate again, also when the script or the installation has `-Insecure` switched on. |

What `-Install` creates:

| Item | Value |
| --- | --- |
| Folder | `%ProgramData%\TopFeed` |
| Configuration | `%ProgramData%\TopFeed\config.json` |
| Scheduled task | "TopFeed Agent", runs as SYSTEM every 10 minutes (random delay up to 2 minutes) and 5 minutes after boot, with `-Scheduled` |
| Log | `%ProgramData%\TopFeed\agent.log`, renamed to `agent.log.1` at 1 MB |
| Warnings for TopFeed | `%ProgramData%\TopFeed\notes.json`, see [Warnings and errors in TopFeed](#warnings-and-errors-in-topfeed) |
| Secret | `%ProgramData%\TopFeed\agent-secret`, protected with DPAPI (machine scope). Without administrator rights: `%LOCALAPPDATA%\TopFeed`, DPAPI user scope. |

`%ProgramData%` lets every user create folders, so `-Install` never keeps a folder that is already there. It creates a new folder that only SYSTEM and Administrators can open from the moment it exists, copies into it what the earlier folder holds and SYSTEM and Administrators control alone (`config.json`, the agent ID and secret, the state, `custom.d`, `managed.d`, the log), then moves the earlier folder away, moves the new one into its place and deletes the earlier one. Before the scheduled task is registered it checks that `%ProgramData%\TopFeed` is the folder it created. So a folder another user prepared, or still holds open, is not taken over, whatever its owner and permissions look like.

- A file is not copied when it belongs to another user, when other users can change it, when it is a link (junction, symbolic link) or when it has a second name elsewhere (hard link). The installation goes on; the log names each such file. The earlier folder then stays as `TopFeed.old-<id>` beside the new one until the next installation or update, so you can check the file and copy it back as administrator. The hard-link check uses what PowerShell and `fsutil` report and counts as best effort.
- Links are removed, never followed, also by `-Uninstall`.
- If the earlier folder cannot be moved because it is in use (a console standing in it, an open file), nothing is changed and the installation ends with an error. Close what uses the folder and install again.
- If the installation fails while the folder is not under the sole control of SYSTEM and Administrators and a scheduled task of an earlier installation exists, the task is removed and the log and the Application event log say so: SYSTEM must not run a script from a folder others can write to.
- A scheduled run that finds the folder open to other users does nothing and writes one entry to the Application event log (source "TopFeed Agent").
- Without `-Install`, an elevated run uses the folder only when SYSTEM and Administrators alone control it, and creates it that way when it is missing.

Agents installed with 1.5.2 or older get the new folder with their next update or installation.

For Intune, group policy and Ansible, use the ready-made files described in [Roll out to many devices](#roll-out-to-many-devices).

## Install on Linux and macOS

Run as root.

=== "One command, wait for approval"

    ```bash
    curl -fsSL https://topfeed.example.com/agent/unix | sudo bash -s -- --install
    ```

=== "One command, with enrollment key"

    ```bash
    (echo "TOPFEED_ENROLLMENT_KEY='tf_xxx'"; curl -fsSL https://topfeed.example.com/agent/unix) | sudo bash -s -- --install
    ```

    The key goes into the script stream instead of onto the command line: command lines are visible to every local user (`ps`) while the agent runs.

=== "Downloaded script"

    ```bash
    sudo bash topfeed-agent.sh --server https://topfeed.example.com --install
    ```

Test and remove:

```bash
bash topfeed-agent.sh --dry-run
sudo bash topfeed-agent.sh --uninstall
```

| Option | Meaning |
| --- | --- |
| `--server URL` | Base URL of TopFeed. |
| `--enrollment-key KEY` | Optional. Approves the device without waiting for an admin. Alias `--api-key`. |
| `--install` | Installs the script and schedules runs. |
| `--uninstall` | Removes the schedule, the installation, the agent ID and the secret. |
| `--dry-run` | Collects and prints the data, sends nothing. |
| `--update` | Downloads the current script from the server and installs it with the same settings. See [Update the agent](#update-the-agent). |
| `--scheduled` | Used by the schedule: checks in first and reports only when TopFeed asks for it. |
| `--interval HOURS` | Report interval when TopFeed cannot be asked (unreachable, or a TopFeed before 0.5), default 4. Normally TopFeed sets the rhythm. |
| `--no-software` | Does not collect software. With `--install` it is stored in the configuration and applies to every scheduled run. |
| `--insecure` | Accepts a server certificate the device does not trust. Alias `-k`. See [Untrusted server certificate](#untrusted-server-certificate). |
| `--no-insecure` | Checks the certificate again, also when the script or the installation has `--insecure` switched on. |
| `--help` | Prints the usage text. |

What `--install` creates:

| Item | Linux | macOS |
| --- | --- | --- |
| Script | `/usr/local/lib/topfeed/topfeed-agent.sh` | `/Library/Application Support/TopFeed/topfeed-agent.sh` |
| Configuration (mode 600) | `/etc/topfeed/agent.conf` | `/Library/Application Support/TopFeed/agent.conf` |
| Schedule | systemd timer `topfeed-agent.timer` (5 minutes after boot, then every 10 minutes, random delay up to 2 minutes). Without systemd: `/etc/cron.d/topfeed-agent`, every 10 minutes. | LaunchDaemon `ch.topfeed.agent`, every 10 minutes |
| Agent ID and secret | `/var/lib/topfeed/agent-id`, `/var/lib/topfeed/agent-secret` | `/Library/Application Support/TopFeed/agent-id`, `agent-secret` |
| Log | `/var/log/topfeed-agent.log`, also in the journal under systemd | `/Library/Logs/topfeed-agent.log` |
| Warnings for TopFeed | `/var/lib/topfeed/notes` | `/Library/Application Support/TopFeed/notes` |

From agent 1.8 the log is renamed to `topfeed-agent.log.1` when it reaches 1 MB, so it never holds more than about 2 MB. Agents before 1.8 did not rotate it on Linux and macOS, and on macOS they wrote every line of a scheduled run twice.

Without root, the agent ID and secret are kept in the home directory (`~/.topfeed-agent-id`, `~/.topfeed-agent-secret`).

As root the agent uses its folders (script, configuration, state) only when each is a real folder (no symlink) that belongs to root and is not writable by group or others, and when the folders above it belong to root and are not writable by everyone. Folders above that are symbolic links are followed, and the folders the link leads through must pass as well. `--install` also stops when one of them already contains something root did not create: an entry of another user, a symlink, or a folder writable by group or others. The message names the folder or entry; check it and remove it, then run the command again. A scheduled run that finds such a folder stops without reading the configuration or sending anything. The exception is `custom.d`: a file of another user, a symlink or a file writable by others in it does not stop an installation or update. The agent does not run it and the installation log names it.

The Unix script takes a run lock, so two runs on the same machine do not overlap. A lock left behind by a run that died is removed after 30 minutes.

## Roll out to many devices

The Agent deployment page, section "Roll out to many devices", offers ready-made files. Each contains the agent script with what is chosen on the page: the server address, the enrollment key, the certificate setting and whether TopFeed may update the agent and run extensions. They start without parameters, install the agent when it is missing and leave an installed agent alone (it keeps its ID and approval). The agent script itself is unchanged inside them.

| File | For | What it does |
| --- | --- | --- |
| `topfeed-agent-install.ps1` | Intune platform script (Windows), GPO computer startup script | Installs the agent as SYSTEM when the scheduled task or `config.json` is missing. The agent script is inside, gzip-compressed and Base64-encoded (Intune takes scripts up to 200 KB); its SHA-256 is checked before it is written to a folder only SYSTEM and Administrators can open and run with `-Install` in 64-bit Windows PowerShell. Exit code 0 or 1. |
| `topfeed-agent-detect.ps1` | Intune Remediations, detection | Exit code 1 when the scheduled task is missing or disabled, the installation is incomplete, or the agent has not reported for 7 days (counted from the installation when it has not reported yet). Prints the reason or "Healthy, last report ...". |
| `topfeed-agent-remediate.ps1` | Intune Remediations, remediation | Like the install script, but installs again in any case. |
| `topfeed-agent-install.sh` | Intune shell script (macOS), Jamf, any tool that runs a script as root on macOS or Linux | Installs the agent when its `agent.conf` is missing (`FORCE=1` installs again). The agent script follows in a here-document, readable as it is. |
| `topfeed-agent.yml` | Ansible (Linux) | Installs the agent on hosts without `/etc/topfeed/agent.conf`. The script is in the playbook, marked `!unsafe` so Ansible copies it without templating; the copy is removed afterwards. |

A file with an enrollment key in it is a credential: its download is recorded in the audit log. Without a key every device waits for approval.

=== "Intune (Windows)"

    1. Intune admin center: **Devices > Scripts and remediations > Platform scripts > Add > Windows 10 and later**.
    2. Upload `topfeed-agent-install.ps1`. Run this script using the logged on credentials: **No**. Enforce script signature check: **No**. Run script in 64 bit PowerShell Host: **Yes**.
    3. Assign it to a device group. Intune runs a platform script once per device; the result is under **Device status**.

=== "Intune Remediations"

    1. **Devices > Scripts and remediations > Remediations > Create**.
    2. Detection script `topfeed-agent-detect.ps1`, remediation script `topfeed-agent-remediate.ps1`. Logged-on credentials **No**, signature check **No**, 64-bit PowerShell **Yes**.
    3. Assign it to a device group with the schedule **Daily**.

    Remediations alone also install the agent on devices that never had it. They need the Windows license Microsoft requires for Remediations (for example Windows Enterprise E3 or E5).

=== "Group policy"

    1. Copy `topfeed-agent-install.ps1` to a share the computers can read, for example `\\corp.example.ch\NETLOGON`.
    2. Group Policy Management: a policy linked to the OU with the computers, **Computer Configuration > Policies > Windows Settings > Scripts (Startup/Shutdown) > Startup**.
    3. On the **Scripts** tab add `powershell.exe` with the parameters `-NoProfile -ExecutionPolicy Bypass -File \\corp.example.ch\NETLOGON\topfeed-agent-install.ps1`. The "PowerShell Scripts" tab follows the execution policy and may block the unsigned script.

    Every user who can read the share can read an enrollment key in the file. Let only Domain Computers read it, give the key an end date and delete it after the rollout.

=== "Intune (macOS)"

    1. **Devices > Scripts and remediations > Platform scripts > Add > macOS**.
    2. Upload `topfeed-agent-install.sh`. Run script as signed-in user: **No**. Hide script notifications: **Yes**. Script frequency: **Every 1 day** (it does nothing where the agent is installed, so this reinstalls a removed agent). Retries: **3**.

=== "Linux (Ansible)"

    ```bash
    ansible-playbook -i inventory.ini topfeed-agent.yml
    ```

    The playbook needs `become` (sudo) on the hosts. Limit it with `-l <group>`.

## Untrusted server certificate

A fresh TopFeed server uses a self-signed certificate, and devices do not trust it. The agents check the certificate by default and stop with a clear message when the check fails. The proper fix is a certificate from an authority your devices trust (see [Deployment](deployment.md#certificates)).

Until then, or for a test, the agents can skip the check:

| Platform | Option |
| --- | --- |
| Windows | `-Insecure` (alias `-SkipCertificateCheck`) |
| Linux and macOS | `--insecure` (alias `-k`) |
| Both | Environment variable `TOPFEED_INSECURE=1` |

The connection stays encrypted, but the device can no longer tell the real server from someone pretending to be it. Use it inside your own network and remove it once the server has a certificate the devices trust. Agents from 1.4 still check TopFeed's signature on updates and check-in answers (see [Signed updates and answers](#signed-updates-and-answers)), but the inventory and the agent secret are only as safe as the connection.

- The **Agent deployment** page has a switch "Agents accept an untrusted server certificate". It is on while the server uses its self-signed certificate. The install commands and the downloadable scripts on that page then contain the option.
- An installation remembers the option (`config.json` on Windows, `agent.conf` on Linux and macOS), so the scheduled runs use it too. Every run writes a warning to the agent log.
- To switch it off, install again without the option. A new installation does not take the option over from the old one. A downloaded script that has the option built in keeps it; there, add `--no-insecure` (Linux and macOS), `-Insecure:$false` (Windows) or `TOPFEED_INSECURE=0`.

=== "Windows, one command"

    ```powershell
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; $env:TOPFEED_INSECURE='1'; if ($PSVersionTable.PSVersion.Major -ge 6) { irm -SkipCertificateCheck https://topfeed.example.com/agent/windows | iex } else { if (-not ('TopFeedTrustAll' -as [type])) { Add-Type 'using System.Net.Security; using System.Security.Cryptography.X509Certificates; public static class TopFeedTrustAll { public static bool Accept(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) { return true; } public static RemoteCertificateValidationCallback Callback { get { return new RemoteCertificateValidationCallback(Accept); } } }' }; [Net.ServicePointManager]::ServerCertificateValidationCallback = [TopFeedTrustAll]::Callback; irm https://topfeed.example.com/agent/windows | iex }
    ```

=== "Linux and macOS, one command"

    ```bash
    curl -fsSLk https://topfeed.example.com/agent/unix | sudo bash -s -- --install --insecure
    ```

=== "Downloaded script"

    ```
    .\topfeed-agent.ps1 -Server https://topfeed.example.com -Insecure -Install
    sudo bash topfeed-agent.sh --server https://topfeed.example.com --insecure --install
    ```

## Environment variables

Both scripts read these variables. Note that `sudo` drops the environment unless you use `sudo -E`.

| Variable | Meaning |
| --- | --- |
| `TOPFEED_SERVER` | Server address |
| `TOPFEED_ENROLLMENT_KEY` | Enrollment key |
| `TOPFEED_INTERVAL_HOURS` | Report interval |
| `TOPFEED_DRY_RUN=1` | Dry run |
| `TOPFEED_NO_SOFTWARE=1` | No software collection |
| `TOPFEED_NON_PERSISTENT_VDI=1` | Windows only: same as `-NonPersistentVdi` |
| `TOPFEED_INSECURE=1` | Accept an untrusted server certificate |
| `TOPFEED_INSECURE=0` | Check the certificate, also when the script or the installation says otherwise |
| `TOPFEED_ALLOW_UPDATE=1` / `0` | Allow (or not) updates started by TopFeed, same as `-AllowUpdate` / `--allow-update` |
| `TOPFEED_ALLOW_EXTENSIONS=1` / `0` | Run (or not) extensions from TopFeed, same as `-AllowExtensions` / `--allow-extensions` |
| `TOPFEED_COLLECT_ACCESS=1` / `0` | Collect (or not) accounts and access, same as `-CollectAccess` / `--collect-access` |
| `TOPFEED_ACTION=install|run|uninstall` | Action for the Windows one-liner, where parameters cannot be passed |

Order of precedence: parameter, then environment variable, then the installed configuration, then the configuration block inside the script.

## Own values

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

The values are sent as `custom_values` and stored as custom fields (`custom_risk_score`). Add the field on the [Fields page](fields.md), which also lists the names agents already send; then map it to TOPdesk like any other field.

Safety:

- The scripts run with the agent's rights, SYSTEM or root, on every report, each for at most 60 seconds. A script that fails or takes too long is logged and skipped; the report is sent anyway.
- They run only when the agent runs as administrator or root, and only when nobody else can change them. On Windows the folder inherits the permissions of the installation folder (SYSTEM and Administrators only); if another user or group may write there, no script is run and the log says so. On Linux and macOS the folder (a real folder, no symlink) and each script must belong to root and must not be writable by group or others.
- Updating the agent (installing it again) keeps the folder. Uninstalling removes it.
- `-DryRun` or `--dry-run` shows the values under `custom_values`, so you can check a script before the values reach TopFeed.

To roll a script out to many devices without copying it, use an extension (next section).

## Extensions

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

To see the values quickly after a change, use "Report on every check-in for 2 hours" on the device page; then add the field on the [Fields page](fields.md).

!!! warning "Extensions run code on the devices"
    Whoever is an admin in TopFeed can run scripts as SYSTEM or root on every device that allows extensions. That is why the option is off by default and lies with the device. Every change on the Extensions page is in the audit log with the full script. Approved devices can download the scripts that apply to them: put no passwords or keys into a script.

Switching off: install the agent again without the option (`-AllowExtensions:$false` / `--no-allow-extensions` also works for an update by hand). The agent deletes `managed.d`.

## Accounts and access

From agent 1.8 the agent can report who can use the device and how it can be reached. It is off by default, and it takes two switches, because the data says much about a device:

1. **The device** allows it with an option at install, kept until the install command runs again: `-CollectAccess` (or `TOPFEED_COLLECT_ACCESS=1`) on Windows, `--collect-access` on Linux and macOS. On the Agent deployment page, step 4, the switch "Collect accounts and access" adds it to the commands and downloads. `-CollectAccess:$false` / `--no-collect-access` switches it off with an update by hand.
2. **TopFeed** takes the data only while "Take accounts and access from the agents" is on (Agent deployment page, tab "Schedule and updates", section "Accounts and access"). The check-in answer tells the agents, so they do not even collect it otherwise, and a report that brings it anyway is stripped before it is stored. Switching it off removes the data of each device with its next report.

What the agent sends:

| Part | Windows | Linux | macOS |
| --- | --- | --- | --- |
| Local accounts | All local accounts: enabled, full name, last logon, password last set, password never expires, SID | Accounts with UID 0 and from `UID_MIN` to `UID_MAX` of `/etc/login.defs` (not `nobody`): can log on, full name, last logon, password last set and expiry, UID | Accounts with a UID from 500 (and root): can log on, full name, last logon, password last set, UID |
| Groups that give rights | Administrators, Remote Desktop Users, Remote Management Users (found by their SID, in every language) | sudo, wheel, admin | admin, the groups that may use Remote Login and Screen Sharing |
| User profiles | Profiles of domain and Entra ID users with folder, last used and whether signed in | Folders in `/home` with their owner and the last logon | Folders in `/Users` with their owner and the last logon |
| SSH keys | `.ssh\authorized_keys` in each profile, `administrators_authorized_keys` | The files of `AuthorizedKeysFile` of each account | The files of `AuthorizedKeysFile` of each account |
| Remote access | Remote Desktop on, with Network Level Authentication, port; OpenSSH server, its port and whether it takes passwords and root; WinRM; firewall per profile | SSH server running or enabled, port, passwords, root login; firewall (firewalld or ufw) | Remote Login (SSH) with the same settings, Screen Sharing, Remote Management, the application firewall |

Of an SSH key the agent sends its type, size, SHA-256 fingerprint, comment and options (such as `from="..."`), never the key itself. No password or password hash leaves the device.

Where TopFeed shows it:

- The device page has the tab "Accounts and access" with all of it, and the "Push agent" section says whether the device collects it.
- Remote Desktop, NLA and its port, SSH server, passwords, root login and port, WinRM, firewall, Screen Sharing, Remote Management, the number of local accounts that can log on, the local administrators and the number of SSH keys are [fields](fields.md): map them to TOPdesk and filter them in [Explore](explore.md) (group "Accounts and access"). A value the agent could not tell is no value, not "no".
- Optionally a grid on the asset lists the local accounts (TOPdesk mapping page, special field "Local accounts"). It holds no last logon, so it is written only when an account, its rights or its password settings change.

Limits and notes:

- At most 500 entries per list and 50 SSH keys per account; a longer list is cut and the tab says so. Texts are cut at 255 characters.
- What the agent cannot read is listed on the tab, the rest is sent anyway. Without root on Linux, `/etc/shadow` cannot be read: the password dates and expiry are missing.
- A file of SSH keys is read only when it is a real file (no symlink or junction) of at most 1 MB.
- Linux: the sudoers files are not read, only the groups above. Other firewalls than firewalld and ufw are not recognized (no value). The SSH settings come from `sshd -T` when the agent runs as root, else from `sshd_config` and its `Include` files.
- macOS: the last logon comes from `last`, which keeps only some weeks. Password expiry is not known.
- Windows: the OpenSSH server's settings come from `%ProgramData%\ssh\sshd_config`. A domain account in Administrators is listed under its domain name (`CORP\Domain Admins`); its members are not resolved.

## Schedule and check-in

From agent 1.3 the installed agent checks in with TopFeed every 10 minutes. A check-in is a small request without any inventory (`POST /api/v1/agent/checkin`). TopFeed answers whether a full report is due, and the agent collects and sends everything only then. So TopFeed keeps the rhythm, and you change it without touching the devices.

```mermaid
flowchart TD
    T["Schedule, every 10 minutes"] --> G{"Next check-in due?"}
    G -->|"no"| X["Nothing to do"]
    G -->|"yes"| C["Check in with TopFeed"]
    C -->|"report due"| R["Collect and send the inventory"]
    C -->|"update offered"| U["Update the script, then report"]
    C -->|"nothing due"| X
    C -->|"no answer"| O{"Own interval passed?"}
    O -->|"yes"| R
    O -->|"no"| X
```

A full report is due when:

| Reason | Where you set it |
| --- | --- |
| The agent has not reported yet. | |
| The last report is older than the report interval (default 4 hours). | Agent deployment page, "Report schedule" |
| An admin requested data. The request ends when the report arrives. | Device page, panel "Push agent", "Request data now" |
| The device is in faster reports: a report on every check-in for 2 hours, then back to normal by itself. Useful while you test a script in `custom.d`. | Device page, "Report on every check-in for 2 hours" |

More details:

- **Check-in interval.** The schedule on the device always runs every 10 minutes. With a longer interval on the Agent deployment page (15, 30 or 60 minutes) the agent skips runs until the next check-in is due, so you can reduce the load without reinstalling.
- **Without an answer.** When TopFeed cannot be reached, or is older than 0.5 and has no check-in, the agent reports on its own every `-IntervalHours` / `--interval` hours, as before.
- **A report still running.** On Linux and macOS a check-in that finds the previous run still going is skipped. On Windows the task does not start a second instance.
- **Data arrives in the next sync run.** The agent sends within one check-in interval; TopFeed merges the data in its next sync run.
- **Agents before 1.3** do not check in. They report on their own timer until they are updated. The device page shows this.

The device page also shows the version of the agent, its last check-in and last full report, when the next report is expected and which server address it used. The version of each report is stored as the value "Agent version" of the push agent record, so you see which script sent the data, and you can map it to TOPdesk.

## Update the agent

The Agent deployment page shows which script version the server hands out and how many agents run an older one. There are three ways to update:

| Way | How |
| --- | --- |
| By hand on the device | Windows (elevated): `& "$env:ProgramData\TopFeed\topfeed-agent.ps1" -Update`, or the install command again. Linux: `sudo bash /usr/local/lib/topfeed/topfeed-agent.sh --update`. macOS: `sudo bash '/Library/Application Support/TopFeed/topfeed-agent.sh' --update`. |
| For one device from TopFeed | Device page, "Update the agent". The agent updates itself at its next check-in. Only devices that allow it (see below). |
| For all devices | Agent deployment page, "Update older agents automatically". Every agent older than the server's script that allows it updates itself at its next check-in. |

An automatic update that fails is not tried again at every check-in. The agent remembers the version and tries it again 24 hours later; the reason is in the agent's log on the device (the check-in has no field for it, so TopFeed does not show it). An update by hand tries at once.

### Allowing updates from TopFeed

From agent 1.5 the device decides whether TopFeed may start an update. It is off by default; install with `-AllowUpdate` / `--allow-update` (or `TOPFEED_ALLOW_UPDATE=1`, or the switch "Allow updates started by TopFeed" on the Agent deployment page, step 4) to allow it. Without it the agent tells in its log that a newer version is available, and only the update command on the device replaces it. The device page shows the setting under "Updates from TopFeed".

The setting is part of the installation: `-Install` / `--install` writes it, and only the next install changes it. An update keeps it. Agents installed before 1.5 allowed updates from TopFeed; when one of them updates itself to 1.5, updates stay allowed and the configuration now says so. To switch off, run the install command without the option, or update by hand with `-AllowUpdate:$false` / `--no-allow-update`.

The update downloads the script from the address the agent uses and checks it: TopFeed's signature (agents from 1.4, see below), a valid TopFeed agent script (version line, syntax) and a version that is not older than the running one. Then it installs the script again with the same settings: server, report interval, certificate setting and software option. The registration, the `custom.d` folder and the other addresses stay. The new script then sends a full report at once, so TopFeed shows the new version right away.

The device page shows under "Replaces itself" whether an agent can update itself and how it checks the download.

!!! warning "Agents before 1.4 that skip the certificate check"
    An agent before 1.4 installed with `-Insecure` / `--insecure` never replaces itself on its own: without TopFeed's signature it cannot tell the real server from someone pretending to be it, and the script runs as SYSTEM or root. Run the install command on those devices once more; from 1.4 on they update themselves.

Agents before 1.3 do not know `-Update` / `--update`. Run the install command from the Agent deployment page on the device again: it replaces the script and keeps the registration.

!!! warning "Windows agents 1.5 to 1.6.2 without extensions allowed"
    On Windows these agents cannot update themselves: the update stops with "The update did not complete; the previous script stays installed" and nothing above it. The old script started the new one with `-AllowExtensions:$false` (or `-AllowUpdate:$false`), which Windows PowerShell 5.1 does not pass on to a script. Run the install command from the Agent deployment page on the device once (as administrator): it installs the current agent and keeps the registration. From 1.6.3 on, updates work, and a failed update shows what the installation said, on the screen and as the reason on the device page.

## Signed updates and answers

TopFeed has its own signing key (RSA 3072, created on the first start). It signs every agent script it hands out and every check-in answer. Agents from 1.4 save the public key when they are installed and from then on:

- install an update only when the script carries TopFeed's signature with that key,
- follow a check-in answer (report due, update, other addresses, check-in interval) only when it is signed with that key and repeats the random value and the agent ID the agent sent. An old answer played again does not count.

From agent 1.5.2 the install command checks the same way: started from the one-line command, the script fetches the copy it installs from the server once more, and installs it only when it carries TopFeed's signature with the key in the running script and is a valid agent script. An agent without a key keeps the other addresses from a check-in answer only when the answer came over a verified HTTPS connection. Downloads that start on HTTPS do not follow a redirect to plain HTTP, and on Windows the agent follows no redirect at all for an HTTPS address. When the server answers with a redirect, the agent does not try again: it logs where the redirect points, so you can use that address as server address (from agent 1.5.3).

This holds also for agents that skip the certificate check, so they update themselves as well. It also protects against anything between the agent and TopFeed that could change traffic, for example a reverse proxy.

```mermaid
sequenceDiagram
    participant A as Agent (key K saved)
    participant T as TopFeed
    A->>T: check-in (random value, key ID of K)
    T-->>A: answer, signed with K
    Note over A: wrong signature or wrong random value: ignore, try the next address, else own schedule
    A->>T: GET /agent/windows?key=ID of K
    T-->>A: script, signed with K
    Note over A: install only with a valid signature and a newer version
```

Where the key comes from:

| Case | The agent gets the key |
| --- | --- |
| Install command or downloaded script | Written into the script by TopFeed; `-Install` / `--install` saves it. |
| Update from 1.3 to 1.4 | The 1.3 agent updates only over a verified connection; the new script saves the key. |
| Agent without a key that checks the certificate | From its next check-in answer. |
| Agent without a key that skips the certificate check | Not from a check-in. Run the install command again. |

The **Agent deployment** page shows the key ID, its fingerprint and how many agents trust it.

**Creating a new key.** "Create a new key" on that page makes a new current key. TopFeed keeps the older keys: an agent with an older key receives the new one in its next check-in answer, signed with the key it trusts, and saves it. Agents that are offline for a while switch when they come back. A new key does not help if the private key was stolen, because whoever has it can sign a handover as well. Then run the install command on the devices again.

**Limits.**

- The first installation trusts what it downloads. If someone can change the traffic during an installation that skips the certificate check, they can hand over a script with their own key. Install over a verified connection where you can.
- The signature does not encrypt. With the certificate check off, the inventory and the agent secret can be read on the way. A certificate the devices trust stays the proper fix.
- The private key is stored in the database, protected with the server's Data Protection keys. Back up both together (see [Deployment](deployment.md)). If TopFeed loses the key, it creates a new one, and the agents reject its answers until the install command runs on them again. The device page says so.
- Linux and macOS need `openssl` to check the signature. Without it the agent works like an agent without a key: it updates only over a verified connection.

## Several server addresses

Some devices reach TopFeed under another address, for example through a reverse proxy from outside the network. Add such addresses on the Agent deployment page under "Server address":

- Choose the address above the commands. The install commands and downloads then use it, and the agents on those devices are installed with it.
- **Also as fallback** (on by default): every agent receives the address at its check-in and tries it when its own address does not answer. A notebook installed in the office then still reports from home through the proxy. The agent sends its secret to these addresses as well, so list only addresses that lead to this TopFeed.
- The device page shows under "Reaches TopFeed at" which address the agent used last.
- Behind a reverse proxy, name the proxy on the Certificates page ("Reverse proxy") or in `ForwardedHeaders` in the [configuration](configuration.md), so TopFeed sees the address of each device and not only the proxy's. Rate limits and the address on the Agent approvals page depend on it. See [Deployment](deployment.md#nginx) for an nginx example that lets only agents through.

## Agent dry run and server dry run

These are two different things.

| | Agent dry run (`-DryRun`, `--dry-run`) | Server dry run |
| --- | --- | --- |
| Where | On the device | In the admin UI |
| Effect | The agent prints the JSON it would send and sends nothing. | The server accepts and processes agent data normally, but does not write to TOPdesk. |

## Limits on the server side

| Limit | Value |
| --- | --- |
| Request body | 10 MB |
| Reports per agent | 10 per hour by default (`Ingest:PerAgentPerHour`) |
| Check-ins per agent | 30 per hour by default (`Ingest:CheckInsPerAgentPerHour`); every 10 minutes is 6 |
| Check-ins per client address | 20'000 per hour by default (`Ingest:CheckInPerAddressPerHour`), for many devices behind one NAT address |
| Extension downloads per client address | 20'000 per hour by default (`Ingest:ExtensionDownloadsPerAddressPerHour`) |
| Script downloads per client address | 300 per minute by default (`Ingest:ScriptDownloadsPerAddressPerMinute`), installs and updates; an agent that is refused tries again at its next check-in |
| Clock | `collected_at` at most 5 minutes in the future and at most 30 days old |
| Software entries | 5'000 |
| Network adapters | 32, each with at most 16 IP addresses, 8 gateways and 8 DNS servers |
| Disks | 16 |
| Own values (`custom_values`) | 50, names of at most 40 lower-case letters, digits or underscores, values of at most 1'000 characters |
| Accounts and access (`access`) | 500 entries per list, 50 SSH keys per account; a value of the wrong kind is read as unknown, never refused |

The full payload format is in the [API reference](api.md#post-apiv1ingestdevice).

## Warnings and errors in TopFeed

From agent 1.8 an installed agent keeps the warnings and errors it writes to its log and sends them with its next report. An accepted report clears them on the device, so each report brings what happened since the one before.

- The device page shows them in the "Push agent" section, under "Warnings and errors from the last report", with how often each came and when last. A waiting registration shows them on the Agent approvals page.
- An error raises the alert [Push agent reports errors](alerts.md) (administrators). It resolves with the next report that brings no error. Warnings only show on the device page.
- The same message with other numbers counts as one (for example an exit code). The agent keeps at most 20, the newest, each cut to 500 characters. TopFeed keeps them only from the last report.
- Left out: problems that solve themselves in the same run, such as a request that worked on the next attempt, and "Server not reachable", which TopFeed sees itself from the missing report.
- Only the installed agent run as administrator or root keeps them. A run by hand without these rights writes to its log only.
- An agent before 1.8 sends none: the device page says so.

TopFeed's audit log records what admins do in TopFeed; it does not hold the agent's messages.

## Troubleshooting

| Symptom in the agent log | Meaning | What to do |
| --- | --- | --- |
| "Registered. An administrator has to approve this device" | The device waits on the Agent approvals page. | Approve it, or use an enrollment key. |
| "Inventory delivered. Waiting for approval" | The data was received and is held. | Approve the device. The held data is processed in the next run, and the agent sends fresh data at its next check-in. |
| "Credential not accepted; registering again" | The server does not know the secret, or the agent was revoked. | The agent registers again by itself and needs a new approval. |
| "This device was rejected by an administrator" | The request was rejected. | Nothing is accepted from this agent ID. Uninstall and reinstall the agent to get a new ID, then approve it. |
| "Server not reachable" | Network or DNS problem. | The next scheduled run tries again. |
| "Server rejected the inventory (HTTP 400): invalid JSON ... `$.identity.intune_device_id`" | Agents up to 1.5.5 on Windows PowerShell 5.1 sent the Intune ID of an enrolled device as an object. TopFeed before 0.12 refused that. | Update TopFeed: from 0.12 it reads that form, and agent 1.6 sends plain text. Nothing to do on the device. |
| "Server rejected the inventory (HTTP 400)" with another reason | The inventory breaks a [limit](#limits-on-the-server-side). | The Agent approvals page and the server log show the reason as well ("Last inventory refused"). |
| A device asks for approval again and again | Windows agents before 1.6.2 could not read their saved credential back ("Cannot find an overload for FromBase64String"), so every run registered anew. Update the agent to 1.6.2 (approve the waiting request once more, or run the install command again). Otherwise: the agent lost its credential and registered anew. Each registration needs a new approval (an enrollment key is only used for the first one). | From agent 1.6.1 the request on the Agent approvals page says why ("Why the agent registered"): no saved credential, one it cannot read (folder copied from another machine, cloned VM), or one TopFeed did not accept (revoked, for example because another request of the device was approved), with the account the agent ran as. Older agents write it to their log only. |
| "Server rejected the inventory (HTTP 400): invalid JSON ..." | Windows PowerShell 5.1 wrote a value as an object. | From TopFeed 0.12.2 such a text field is read as empty and the rest of the inventory counts; agent 1.6.1 sends plain values only. Other JSON errors name the field. |
| "The server ... answered with a redirect to ..." | The address answers with a redirect (HTTP 301, 302, 307, 308), for example from `http` to `https`, to another host name or to a sign-in page of a proxy. The agent does not follow it. | Use the address named in the message as server address (install again with it). If it is a sign-in page, exclude `/api/v1/` and `/agent/` from the proxy's sign-in. |
| "Not taken over into the new ..." (Windows) | The installation left out files that SYSTEM and Administrators do not control alone. | Check the named files in `TopFeed.old-<id>`. To keep one, copy it into `%ProgramData%\TopFeed` as administrator. |
| "... is ignored: it does not belong to root" (Linux, macOS) | A file in `custom.d` is not root's. It is not run. | `chown root` and `chmod 700` the file, or remove it. |
| "... could not be replaced by the new folder, because it is in use" (Windows) | A program stands in `%ProgramData%\TopFeed` or has a file open there. Nothing was changed. | Close it and install or update again. |
| "THE TASK WAS REMOVED" (Windows, also in the Application event log) | The installation failed and the folder is not under the sole control of SYSTEM and Administrators. The device no longer reports. | Check the folder, run `-Uninstall`, install again. |
| "The automatic update to agent ... failed; the agent tries it again in 24 hours" | See the lines before it for the reason. | Fix the cause, or run the update by hand on the device. |
| "TopFeed not reachable for the check-in; reporting on the agent's own schedule" | No address answered the check-in. | The agent reports on its own interval until TopFeed answers again. Check the network, or add another address (see [Several server addresses](#several-server-addresses)). |
| "Reached TopFeed at ... (... did not answer)" | The agent's own address did not answer, another one did. | Nothing, if that is expected (for example a notebook outside the office). |
| "TopFeed offers agent ..., but the certificate check is off and the agent has no TopFeed key" | An update is available, but the agent can check neither the server nor the script. | Run the install command on the device again. |
| "The answer from ... is not signed with the TopFeed key this agent trusts" | The check-in answer had no valid signature: something changed it on the way, or TopFeed has a different key (for example a new database). The agent ignores it and reports on its own schedule. | Check the device page, "Replaces itself". With a key TopFeed does not have, run the install command again. |
| "The answer from ... belongs to another check-in" | A correctly signed but old answer came back (played again). The agent ignores it. | Check what is between the device and TopFeed. |
| "The downloaded agent is not signed with the TopFeed key this agent trusts" | The update download had no valid signature. Nothing was changed. | As above. |
| "TopFeed has a new signing key; the agent now trusts ..." | An admin created a new key; the agent took it over. | Nothing. |
| "The downloaded file is not a valid TopFeed agent script" | The update download was not the agent script (for example a proxy login page). | Nothing was changed. Check the address, then update by hand. |
| "This device does not trust the certificate of ..." | The server still uses its self-signed certificate, or one from an authority this device does not know. The run stops at once. | Install a trusted certificate on the server, or see [Untrusted server certificate](#untrusted-server-certificate). |
| HTTP 422 `identity_missing` | The device is approved, but the report has no serial number or UUID (Linux and macOS: run without root). It is not processed; the approval stays. | Run the agent as root or administrator. The installed schedule does that already. |
| HTTP 429 | The rate limit was reached. | Do not run the agent more often than the limit allows. |
