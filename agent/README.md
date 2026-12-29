# TopFeed push agent

Two scripts collect the inventory of a device and send it to `POST /api/v1/ingest/device`:

| Script | Platforms | Needs |
|---|---|---|
| `topfeed-agent.ps1` | Windows 10/11, Windows Server 2016+ | Windows PowerShell 5.1 or PowerShell 7 |
| `topfeed-agent.sh` | Linux (Debian/Ubuntu, RHEL/Rocky/Alma, SUSE, Arch, Alpine with bash), macOS 12+ | bash 3.2+, curl |

Run them elevated (administrator / root) for complete data: serial number, SMBIOS UUID, BitLocker, TPM, Falcon ID and the software of all user profiles need it. Without elevation the scripts still report what they can.

The TopFeed server serves both scripts with its own URL already filled in:

- `https://<server>/agent/windows` (also `/agent/topfeed-agent.ps1`)
- `https://<server>/agent/unix` (also `/agent/topfeed-agent.sh`)

These downloads never contain a key. The admin UI (Agent deployment) shows ready-made commands and offers downloads with an enrollment key embedded.

## Registration and approval

No key is needed. On its first run the agent generates a random secret, stores it on the device and registers with `POST /api/v1/agent/enroll` (agent ID, secret, hostname, serial number, SMBIOS UUID, manufacturer, model, OS). From then on it authenticates every inventory with the headers `X-Agent-Id` and `X-Agent-Secret`. The server stores only a SHA-256 hash of the secret.

- **Without an enrollment key** the device is *pending*. Its inventory is accepted (`202 pending_approval`) and held, and the server shows which TOPdesk asset it would write to (found by serial number, MAC or device ID, or "not in TOPdesk yet"). The administrators get an alert "Devices waiting for approval". Under **Agent approvals** an administrator approves (optionally "create the TOPdesk asset") or rejects the request. After approval the held inventory is processed in the next sync run; the agent itself needs nothing.
- **With an enrollment key** (an API key with scope `ingest`, for mass rollout via Intune, GPO or Jamf) the device is approved at once. The key is only used for this one registration and is removed from the device's configuration afterwards.
- A **rejected** device gets `403` and sends nothing useful until it is reinstalled.
- A **revoked** credential gets `401`; the agent registers again without a key, so a revoked device always needs a new manual approval.
- A registration with an agent ID that already has an approved credential is flagged in the approval list (expected after a reinstall, otherwise possibly impersonation). Pending requests without contact for 30 days are removed.
- An approval covers **one machine**: the serial number and SMBIOS UUID the agent reported when it was approved. If an approved agent later reports a different serial number or UUID, its inventory is not processed and it goes back to *pending* with a warning (expected after a mainboard replacement; otherwise the secret may have been copied to another machine).
- **Wiped or reinstalled device:** the agent state is gone, so the device registers with a new agent ID. The request is flagged "another approved agent already reports this serial number and UUID"; approving it (or an enrollment key) revokes the old agent of that machine.

Secret storage: Windows elevated `%ProgramData%\TopFeed\agent-secret` (DPAPI machine scope, folder SYSTEM/Administrators only); Windows not elevated `%LOCALAPPDATA%\TopFeed` (DPAPI user scope); Linux `/var/lib/topfeed/agent-secret`, macOS `/Library/Application Support/TopFeed/agent-secret` (root only, mode 600); not as root `~/.topfeed-agent-secret`.

## Windows

```powershell
# One-liner (elevated: installs the scheduled task; not elevated: sends one report)
irm https://topfeed.example.ch/agent/windows | iex

# Same, approved at once with an enrollment key
$env:TOPFEED_ENROLLMENT_KEY='tf_xxx'; irm https://topfeed.example.ch/agent/windows | iex

# One-liner with parameters
& ([scriptblock]::Create((irm https://topfeed.example.ch/agent/windows))) -Install -EnrollmentKey tf_xxx

# Downloaded script
.\topfeed-agent.ps1 -Server https://topfeed.example.ch -Install
.\topfeed-agent.ps1 -DryRun            # print the payload, send nothing
.\topfeed-agent.ps1 -Uninstall
```

Parameters: `-Server`, `-EnrollmentKey` (optional, alias `-ApiKey`), `-Install`, `-Uninstall`, `-DryRun`, `-IntervalHours` (1 to 24, default 4), `-NoSoftware`.
Environment variables for the `iex` form: `TOPFEED_SERVER`, `TOPFEED_ENROLLMENT_KEY`, `TOPFEED_INTERVAL_HOURS`, `TOPFEED_DRY_RUN=1`, `TOPFEED_NO_SOFTWARE=1`, `TOPFEED_ACTION=install|run|uninstall`.

`-Install` never keeps a `%ProgramData%\TopFeed` folder that already exists (any user can create folders in `%ProgramData%` and keep them open). It creates a new folder that only SYSTEM and Administrators can open, copies into it what the earlier folder holds and SYSTEM and Administrators control alone (settings, agent ID and secret, state, `custom.d`, log), puts it in place of the earlier folder and checks the result before it registers the scheduled task "TopFeed Agent" (SYSTEM, a check-in every 10 minutes and 5 minutes after boot). Files of other users, links and hard links are not copied; the log names them and the earlier folder stays as `TopFeed.old-<id>` until the next installation. `config.json` holds server and interval, and an enrollment key only until the first registration (DPAPI-encrypted). `-Uninstall` removes the task and the folder without following links. Log: `%ProgramData%\TopFeed\agent.log`.

For Intune or GPO deployment, run the downloaded script with `-Install` as a platform script (system context) or startup script.

## Linux and macOS

```sh
# One-liner
curl -fsSL https://topfeed.example.ch/agent/unix | sudo bash -s -- --install

# Same, approved at once with an enrollment key
curl -fsSL https://topfeed.example.ch/agent/unix | sudo bash -s -- --install --enrollment-key tf_xxx

# Downloaded script
sudo bash topfeed-agent.sh --server https://topfeed.example.ch --install
bash topfeed-agent.sh --dry-run        # print the payload, send nothing
sudo bash topfeed-agent.sh --uninstall
```

Options: `--server`, `--enrollment-key` (optional, alias `--api-key`), `--install`, `--uninstall`, `--dry-run`, `--interval HOURS` (1 to 24, default 4), `--no-software`, `--help`.
Environment variables `TOPFEED_SERVER`, `TOPFEED_ENROLLMENT_KEY`, `TOPFEED_INTERVAL_HOURS`, `TOPFEED_DRY_RUN=1`, `TOPFEED_NO_SOFTWARE=1` work as well (`sudo` drops them unless you use `sudo -E`).

`--install` puts the script in `/usr/local/lib/topfeed` (macOS: `/Library/Application Support/TopFeed`), the configuration in `/etc/topfeed/agent.conf` (root only, mode 600) and schedules it. As root the agent uses these folders only when they are real folders (no symlink) of root, not writable by group or others; `--install` stops when one already contains something root did not create, except in `custom.d`: a file there that is not root's is left out with a warning. Schedule:

- Linux with systemd: `topfeed-agent.timer` (every N hours, 10 minutes after boot, 30 minutes random delay, catches up missed runs)
- Linux without systemd: `/etc/cron.d/topfeed-agent`
- macOS: LaunchDaemon `ch.topfeed.agent`

Log: `/var/log/topfeed-agent.log` (macOS: `/Library/Logs/topfeed-agent.log`). For Jamf or Intune on macOS, deploy the downloaded script (with an enrollment key filled in, if devices should not wait for approval) and run it with `--install`.

## Configuration order

Parameter → environment variable → installed configuration → values written into the script's configuration block (`ConfiguredServer`/`ConfiguredEnrollmentKey` in PowerShell, `CONFIGURED_SERVER`/`CONFIGURED_ENROLLMENT_KEY` in bash).

## What is sent

The payload follows spec section 8.2 (schema version 1.0): hostname, serial number, SMBIOS UUID, manufacturer, model, chassis type, virtualisation, OS, CPU, RAM, disks, BitLocker/FileVault/LUKS, Secure Boot, TPM, whether a BIOS password is set (HP, Dell, Lenovo; never the password), device IDs of Entra, AD, Intune, CrowdStrike and Splashtop where present, domain, last user, all network adapters with MAC, type, bus and IPs, and the installed software. The agent ID is a random UUID stored on the device (`agent-id`), so a reinstall of the agent keeps it as long as the file stays. The agent ID is not a secret; the secret is.

## Tested

| Flow | Result |
|---|---|
| macOS 27, bash 3.2: dry run, `curl \| bash` send | Payload valid, 202 accepted, record processed and clustered |
| Ubuntu 24.04 and Rocky Linux 9 containers: `curl \| bash --install` with cron, scheduled run, uninstall | Works |
| Ubuntu 24.04 with systemd: install, timer, service run, uninstall | Works |
| Linux without any scheduler | Install stops with a clear message |
| PowerShell 7 (macOS): `irm \| iex` dry run, scriptblock with parameters (202), file with wrong key (401, exit code 1) | Works |
| PSScriptAnalyzer: syntax and commands against Windows PowerShell 5.1 | No findings |
| Registration without key (bash on macOS, pwsh on macOS, Ubuntu container): pending, inventory held, after approval `accepted`; revoked → registers again and waits; rejected → error, exit code 1 | Works |
| Registration with enrollment key (bash, pwsh, Ubuntu `--install`): approved at once, key removed from `agent.conf`; wrong key → 401, exit code 1 | Works |
| In use on the devices of one real environment | Works |

Not covered by a test: the installation, scheduled task and update on Windows, and the macOS LaunchDaemon install as root (its plist is validated). `tests/agent-windows.ps1` checks what the agent collects on Windows.

Unverified values: the Splashtop device ID in the Windows registry (`SUUID`) and the Falcon AID registry path are taken from vendor documentation and community sources.
