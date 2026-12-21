# Install on Linux and macOS

Run as root.

## One command, wait for approval

```bash
curl -fsSL https://topfeed.example.com/agent/unix | sudo bash -s -- --install
```

## One command, with enrollment key

```bash
(echo "TOPFEED_ENROLLMENT_KEY='tf_xxx'"; curl -fsSL https://topfeed.example.com/agent/unix) | sudo bash -s -- --install
```

The key goes into the script stream instead of onto the command line: command lines are visible to every local user (`ps`) while the agent runs.

## Downloaded script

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
| `--update` | Downloads the current script from the server and installs it with the same settings. See [Update the agent](./updates.md). |
| `--scheduled` | Used by the schedule: checks in first and reports only when TopFeed asks for it. |
| `--interval HOURS` | Report interval when TopFeed cannot be asked (unreachable, or a TopFeed before 0.5), default 4. Normally TopFeed sets the rhythm. |
| `--no-software` | Does not collect software. With `--install` it is stored in the configuration and applies to every scheduled run. |
| `--insecure` | Accepts a server certificate the device does not trust. Alias `-k`. See [Untrusted server certificate](./server-address.md#untrusted-server-certificate). |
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
