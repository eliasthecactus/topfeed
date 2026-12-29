# How the push agent works

The push agent is a script that runs on the device itself, collects inventory and sends it to TopFeed over HTTPS. It is the most accurate source, because it sees the hardware directly and knows the IDs the device has in other systems.

There are two scripts:

| Script | Platforms | Needs |
| --- | --- | --- |
| `topfeed-agent.ps1` | Windows 10 and 11, Windows Server 2016 and later | Windows PowerShell 5.1 or PowerShell 7 |
| `topfeed-agent.sh` | Linux (Debian, Ubuntu, RHEL, Rocky, Alma, SUSE, Arch, Alpine with bash) and macOS 12 and later | bash 3.2 or later, curl |

> [!WARNING]
> **Test status**
>
> The Unix script was run on macOS and in Ubuntu and Rocky containers, including the systemd timer. The macOS LaunchDaemon installation as root was not tested. The Windows script has **not been run on real Windows**: only its syntax and logic were checked with PowerShell 7 on macOS and with PSScriptAnalyzer. Test it on a few machines with `-DryRun` first.

## What the agent collects

| Group | Data |
| --- | --- |
| Identity of the machine | Hostname, serial number, SMBIOS UUID, manufacturer, model, chassis type, virtual or physical |
| Operating system | Family, name, version, build |
| Hardware | CPU, RAM, built-in drives: model, size, type and (from agent 1.7) the volumes on them with size, used space and encryption. USB drives and memory cards are left out. |
| Security | Disk encryption of the OS volume (BitLocker on Windows) with method and protectors, Secure Boot, TPM presence and version, and (from agent 1.10) whether a [BIOS password](#bios-password) is set |
| IDs in other systems | Entra device ID, Active Directory object GUID, Intune device ID, Falcon agent ID, Splashtop ID, domain |
| User | Last logged-on user |
| Network | Adapters with MAC address, type, bus, physical flag, description, IP addresses, default gateways, DNS servers and whether the address comes from DHCP |
| Software | Installed software with name, version, publisher, scope, MSI upgrade code or package family name, architecture and (from agent 1.10) the day it was [installed or last updated](../guide/software.md#since-when-a-product-is-installed), on Windows and on Linux with dpkg or rpm |
| Accounts and access | Only when the device and TopFeed both allow it (agent 1.8): local accounts, administrators, user profiles, fingerprints of SSH keys, Remote Desktop, SSH, WinRM and the firewall. See [Accounts and access](./accounts-and-access.md). |

Software collection can be switched off with `-NoSoftware` or `--no-software`. Anything else can be added with your own scripts, see [Own values](./own-values.md).

On Windows, per-user installations are read for users who are logged on. Profiles that are not loaded are not read, and the report says so with the flag `all_user_profiles_enumerated`. If more than 5'000 software entries are found, the list is cut and `software_inventory_complete` is false.

Run the agent with administrator or root rights. Without them the serial number, the SMBIOS UUID, the Falcon ID and the Store apps may be missing.

> [!WARNING]
> **Unverified registry locations**
>
> Where Windows stores the Splashtop ID (value `SUUID`) and the Falcon agent ID is assumed from documentation and was not confirmed on real installations.

### BIOS password

From version 1.10 the agent reports whether the BIOS is protected by a password, and whether the computer asks for one before it starts. It only reads whether one is **set**. The password cannot be read this way, and the agent never sets or changes one.

| Maker | Windows | Linux |
| --- | --- | --- |
| HP | The BIOS interface of business models (`root\HP\InstrumentedBIOS`) | Kernel 6.6 or later |
| Dell | The BIOS interface of business models from about 2018 on (`root\dcim\sysman\wmisecurity`). On older ones with Dell Command \| Monitor, which has to be installed | Kernel 5.11 or later |
| Lenovo | The BIOS interface of ThinkPad, ThinkCentre and ThinkStation (`root\wmi`) | Kernel 5.14 or later |

- The agent must run as administrator or root, as the installed one does.
- HP: a power-on password that was just set or removed may show only after a restart.
- Lenovo: a system management password counts as a BIOS password. A certificate in place of the password is shown as "Certificate". Drive passwords are not reported.
- **"Not reported" is not "not set".** Other makers, consumer models without the interface, virtual machines and Macs report nothing, and neither do devices with an older agent.

TopFeed shows it on the [card in TOPdesk](../admin/topdesk-card.md), in [Explore](../guide/explore.md) and on [dashboards](../guide/dashboards.md).

> [!NOTE]
> The answers of the three makers were checked with made-up data after their documentation, not on real devices. Compare one device of each maker with its BIOS setup before you rely on the numbers.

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

See [Enrolment and approval](./enrolment.md) for the server side.

## Agent dry run and server dry run

These are two different things.

| | Agent dry run (`-DryRun`, `--dry-run`) | Server dry run |
| --- | --- | --- |
| Where | On the device | In the admin UI |
| Effect | The agent prints the JSON it would send and sends nothing. | The server accepts and processes agent data normally, but does not write to TOPdesk. |

## The Deployment page in TopFeed

Path `/agent`. Two tabs. **Install**, step by step: choose whether devices need approval or use an enrollment key, check the server address, decide whether the agents accept an untrusted server certificate (the switch is on while the server uses its self-signed certificate), choose what TopFeed may do on the device (updates started by TopFeed, extensions, collecting accounts and access; all off by default), then copy the install command or download the script for Windows or for Linux and macOS. "Roll out to many devices" offers ready-made files with step-by-step instructions: an install script for Intune and group policy, a detection and remediation pair for Intune Remediations, a shell script for macOS and an Ansible playbook (see [Roll out to many devices](./roll-out.md)). **Schedule and updates**: "Report schedule" sets how often the agents send a full report and how often they check in, and whether older agents update themselves; it also shows the script version and how many agents run an older one. "Accounts and access" switches on whether TopFeed takes them from the agents and counts the agents whose device allows it (see [Accounts and access](./accounts-and-access.md)). "Signing key" shows the key TopFeed signs the agent script and its check-in answers with (ID, fingerprint, creation), how many agents trust it, an older key or a key TopFeed does not have, and lets admins create a new key after a confirmation (see [Signed updates and answers](./updates.md#signed-updates-and-answers)). Under "Server address" you add further addresses (for example a reverse proxy) and choose the one the commands use. The install section also has the update commands. "Own values" explains how scripts in the agent's custom.d folder send further values. A banner shows how many devices wait for approval.
