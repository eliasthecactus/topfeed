# Install on Windows

Run in PowerShell as administrator. Replace the server address with yours. The **Agent deployment** page of the admin UI shows these commands with your address filled in.

## One command, wait for approval

```powershell
irm https://topfeed.example.com/agent/windows | iex
```

## One command, with enrollment key

```powershell
$env:TOPFEED_ENROLLMENT_KEY='tf_xxx'; irm https://topfeed.example.com/agent/windows | iex
```

## One command, explicit parameters

```powershell
& ([scriptblock]::Create((irm https://topfeed.example.com/agent/windows))) -Install -EnrollmentKey tf_xxx
```

## Downloaded script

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
| `-Update` | Downloads the current script from the server and installs it with the same settings. See [Update the agent](./updates.md). |
| `-Scheduled` | Used by the scheduled task: checks in first and reports only when TopFeed asks for it. |
| `-IntervalHours <n>` | Report interval when TopFeed cannot be asked (unreachable, or a TopFeed before 0.5), 1 to 24, default 4. Normally TopFeed sets the rhythm. |
| `-NoSoftware` | Does not collect software. With `-Install` it is stored in `config.json` and applies to every scheduled run. |
| `-NonPersistentVdi` | Marks the device as a non-persistent virtual desktop, which is reset at every log-off. TopFeed then treats it like a persistent VDI device (class "VDI"). Stored in `config.json` with `-Install`. |
| `-Insecure` | Accepts a server certificate the device does not trust, for example the self-signed one. Alias `-SkipCertificateCheck`. See [Untrusted server certificate](./server-address.md#untrusted-server-certificate). |
| `-Insecure:$false` | Checks the certificate again, also when the script or the installation has `-Insecure` switched on. |

What `-Install` creates:

| Item | Value |
| --- | --- |
| Folder | `%ProgramData%\TopFeed` |
| Configuration | `%ProgramData%\TopFeed\config.json` |
| Scheduled task | "TopFeed Agent", runs as SYSTEM every 10 minutes (random delay up to 2 minutes) and 5 minutes after boot, with `-Scheduled` |
| Log | `%ProgramData%\TopFeed\agent.log`, renamed to `agent.log.1` at 1 MB |
| Warnings for TopFeed | `%ProgramData%\TopFeed\notes.json`, see [Warnings and errors in TopFeed](./troubleshooting.md#warnings-and-errors-in-topfeed) |
| Secret | `%ProgramData%\TopFeed\agent-secret`, protected with DPAPI (machine scope). Without administrator rights: `%LOCALAPPDATA%\TopFeed`, DPAPI user scope. |

`%ProgramData%` lets every user create folders, so `-Install` never keeps a folder that is already there. It creates a new folder that only SYSTEM and Administrators can open from the moment it exists, copies into it what the earlier folder holds and SYSTEM and Administrators control alone (`config.json`, the agent ID and secret, the state, `custom.d`, `managed.d`, the log), then moves the earlier folder away, moves the new one into its place and deletes the earlier one. Before the scheduled task is registered it checks that `%ProgramData%\TopFeed` is the folder it created. So a folder another user prepared, or still holds open, is not taken over, whatever its owner and permissions look like.

- A file is not copied when it belongs to another user, when other users can change it, when it is a link (junction, symbolic link) or when it has a second name elsewhere (hard link). The installation goes on; the log names each such file. The earlier folder then stays as `TopFeed.old-<id>` beside the new one until the next installation or update, so you can check the file and copy it back as administrator. The hard-link check uses what PowerShell and `fsutil` report and counts as best effort.
- Links are removed, never followed, also by `-Uninstall`.
- If the earlier folder cannot be moved because it is in use (a console standing in it, an open file), nothing is changed and the installation ends with an error. Close what uses the folder and install again.
- If the installation fails while the folder is not under the sole control of SYSTEM and Administrators and a scheduled task of an earlier installation exists, the task is removed and the log and the Application event log say so: SYSTEM must not run a script from a folder others can write to.
- A scheduled run that finds the folder open to other users does nothing and writes one entry to the Application event log (source "TopFeed Agent").
- Without `-Install`, an elevated run uses the folder only when SYSTEM and Administrators alone control it, and creates it that way when it is missing.

Agents installed with 1.5.2 or older get the new folder with their next update or installation.

For Intune, group policy and Ansible, use the ready-made files described in [Roll out to many devices](./roll-out.md).
