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
| Hardware | CPU, RAM, disks (model, size, type) |
| Security | Disk encryption of the OS volume (BitLocker on Windows) with method and protectors, Secure Boot, TPM presence and version |
| IDs in other systems | Entra device ID, Active Directory object GUID, Intune device ID, Falcon agent ID, Splashtop ID, domain |
| User | Last logged-on user |
| Network | Adapters with MAC address, type, bus, physical flag, description and IP addresses |
| Software | Installed software with name, version, publisher, scope, MSI upgrade code or package family name, architecture |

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
| `-IntervalHours <n>` | Report interval, 1 to 24, default 4. |
| `-NoSoftware` | Does not collect software. With `-Install` it is stored in `config.json` and applies to every scheduled run. |
| `-NonPersistentVdi` | Marks the device as a non-persistent virtual desktop, which is reset at every log-off. TopFeed then treats it like a persistent VDI device (class "VDI"). Stored in `config.json` with `-Install`. |
| `-Insecure` | Accepts a server certificate the device does not trust, for example the self-signed one. Alias `-SkipCertificateCheck`. See [Untrusted server certificate](#untrusted-server-certificate). |
| `-Insecure:$false` | Checks the certificate again, also when the script or the installation has `-Insecure` switched on. |

What `-Install` creates:

| Item | Value |
| --- | --- |
| Folder | `%ProgramData%\TopFeed` |
| Configuration | `%ProgramData%\TopFeed\config.json` |
| Scheduled task | "TopFeed Agent", runs as SYSTEM every N hours with a random delay of up to 30 minutes, and 10 minutes after boot |
| Log | `%ProgramData%\TopFeed\agent.log` |
| Secret | `%ProgramData%\TopFeed\agent-secret`, protected with DPAPI (machine scope). Without administrator rights: `%LOCALAPPDATA%\TopFeed`, DPAPI user scope. |

For Intune or GPO deployment, download the script from the Agent deployment page. The server address, and the enrollment key if you chose one, are already written into it. Then run it with `-Install`.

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
| `--interval HOURS` | Report interval when installed, default 4. |
| `--no-software` | Does not collect software. With `--install` it is stored in the configuration and applies to every scheduled run. |
| `--insecure` | Accepts a server certificate the device does not trust. Alias `-k`. See [Untrusted server certificate](#untrusted-server-certificate). |
| `--no-insecure` | Checks the certificate again, also when the script or the installation has `--insecure` switched on. |
| `--help` | Prints the usage text. |

What `--install` creates:

| Item | Linux | macOS |
| --- | --- | --- |
| Script | `/usr/local/lib/topfeed/topfeed-agent.sh` | `/Library/Application Support/TopFeed/topfeed-agent.sh` |
| Configuration (mode 600) | `/etc/topfeed/agent.conf` | `/Library/Application Support/TopFeed/agent.conf` |
| Schedule | systemd timer `topfeed-agent.timer` (10 minutes after boot, then every N hours, random delay up to 30 minutes). Without systemd: `/etc/cron.d/topfeed-agent`. | LaunchDaemon `ch.topfeed.agent` |
| Agent ID and secret | `/var/lib/topfeed/agent-id`, `/var/lib/topfeed/agent-secret` | `/Library/Application Support/TopFeed/agent-id`, `agent-secret` |
| Log | `/var/log/topfeed-agent.log` | `/Library/Logs/topfeed-agent.log` |

Without root, the agent ID and secret are kept in the home directory (`~/.topfeed-agent-id`, `~/.topfeed-agent-secret`).

The Unix script takes a run lock, so two runs on the same machine do not overlap. A lock left behind by a run that died is removed after 30 minutes.

## Untrusted server certificate

A fresh TopFeed server uses a self-signed certificate, and devices do not trust it. The agents check the certificate by default and stop with a clear message when the check fails. The proper fix is a certificate from an authority your devices trust (see [Deployment](deployment.md#certificates)).

Until then, or for a test, the agents can skip the check:

| Platform | Option |
| --- | --- |
| Windows | `-Insecure` (alias `-SkipCertificateCheck`) |
| Linux and macOS | `--insecure` (alias `-k`) |
| Both | Environment variable `TOPFEED_INSECURE=1` |

The connection stays encrypted, but the device can no longer tell the real server from someone pretending to be it. Use it inside your own network and remove it once the server has a certificate the devices trust.

- The **Agent deployment** page has a switch "Agents accept an untrusted server certificate". It is on while the server uses its self-signed certificate. The install commands and the downloadable scripts on that page then contain the option.
- An installation remembers the option (`config.json` on Windows, `agent.conf` on Linux and macOS), so the scheduled runs use it too. Every run writes a warning to the agent log.
- To switch it off, install again without the option. A new installation does not take the option over from the old one. A downloaded script that has the option built in keeps it; there, add `--no-insecure` (Linux and macOS), `-Insecure:$false` (Windows) or `TOPFEED_INSECURE=0`.

=== "Windows, one command"

    ```powershell
    $env:TOPFEED_INSECURE='1'; if ($PSVersionTable.PSVersion.Major -ge 6) { irm -SkipCertificateCheck https://topfeed.example.com/agent/windows | iex } else { [Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }; irm https://topfeed.example.com/agent/windows | iex }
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
- They run only when the agent runs as administrator or root, and only when nobody else can change them. On Windows the folder inherits the permissions of the installation folder (SYSTEM and Administrators only); if another user or group may write there, no script is run and the log says so. On Linux and macOS the folder and each script must belong to root and must not be writable by group or others.
- Updating the agent (installing it again) keeps the folder. Uninstalling removes it.
- `-DryRun` or `--dry-run` shows the values under `custom_values`, so you can check a script before the values reach TopFeed.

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
| Clock | `collected_at` at most 5 minutes in the future and at most 30 days old |
| Software entries | 5'000 |
| Network adapters | 32, each with at most 16 IP addresses |
| Disks | 16 |
| Own values (`custom_values`) | 50, names of at most 40 lower-case letters, digits or underscores, values of at most 1'000 characters |

The full payload format is in the [API reference](api.md#post-apiv1ingestdevice).

## Troubleshooting

| Symptom in the agent log | Meaning | What to do |
| --- | --- | --- |
| "Registered. An administrator has to approve this device" | The device waits on the Agent approvals page. | Approve it, or use an enrollment key. |
| "Inventory delivered. Waiting for approval" | The data was received and is held. | Approve the device. The held data is processed in the next run. |
| "Credential not accepted; registering again" | The server does not know the secret, or the agent was revoked. | The agent registers again by itself and needs a new approval. |
| "This device was rejected by an administrator" | The request was rejected. | Nothing is accepted from this agent ID. Uninstall and reinstall the agent to get a new ID, then approve it. |
| "Server not reachable" | Network or DNS problem. | The next scheduled run tries again. |
| "This device does not trust the certificate of ..." | The server still uses its self-signed certificate, or one from an authority this device does not know. The run stops at once. | Install a trusted certificate on the server, or see [Untrusted server certificate](#untrusted-server-certificate). |
| HTTP 422 `identity_missing` | The device is approved, but the report has no serial number or UUID (Linux and macOS: run without root). It is not processed; the approval stays. | Run the agent as root or administrator. The installed schedule does that already. |
| HTTP 429 | The rate limit was reached. | Do not run the agent more often than the limit allows. |
