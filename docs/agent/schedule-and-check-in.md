# Schedule and check-in

From agent 1.3 the installed agent checks in with TopFeed every 10 minutes. A check-in is a small request without any inventory (`POST /api/v1/agent/checkin`). TopFeed answers whether a full report is due, and the agent collects and sends everything only then. So TopFeed keeps the rhythm, and you change it without touching the devices. From agent 1.9 there is one more occasion: the agent also reports when the installed software changed.

```mermaid
flowchart TD
    T["Schedule, every 10 minutes"] --> G{"Next check-in due?"}
    G -->|"no"| X["Nothing to do"]
    G -->|"yes"| C["Check in with TopFeed"]
    C -->|"report due"| R["Collect and send the inventory"]
    C -->|"update offered"| U["Update the script, then report"]
    C -->|"nothing due"| S{"Installed software changed?"}
    S -->|"yes"| R
    S -->|"no"| X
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
| Software was installed, updated or removed since the last report (agent 1.9 and later). | |

More details:

- **Check-in interval.** The schedule on the device always runs every 10 minutes. With a longer interval on the Agent deployment page (15, 30 or 60 minutes) the agent skips runs until the next check-in is due, so you can reduce the load without reinstalling.
- **Changed software (agent 1.9 and later).** After each accepted report the agent keeps a fingerprint of the software in it. When a check-in finds nothing due, the agent reads the list of installed software again, without sending it, and reports only when the fingerprint is another one. The agent's log then says "Report due: software was installed, updated or removed since the last report." On Windows the computer, the Store apps and each user have their own fingerprint, so a user who logs on or off is no change. Devices that wait for approval and agents installed with `-NoSoftware` / `--no-software` do not compare.
- **Without an answer.** When TopFeed cannot be reached, or is older than 0.5 and has no check-in, the agent reports on its own every `-IntervalHours` / `--interval` hours, as before.
- **A report still running.** On Linux and macOS a check-in that finds the previous run still going is skipped. On Windows the task does not start a second instance.
- **Data arrives in the next sync run.** The agent sends within one check-in interval; TopFeed merges the data in its next sync run.
- **Agents before 1.3** do not check in. They report on their own timer until they are updated. The device page shows this.

The device page also shows the version of the agent, its last check-in and last full report, when the next report is expected and which server address it used. The version of each report is stored as the value "Agent version" of the push agent record, so you see which script sent the data, and you can map it to TOPdesk.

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
| Network adapters | 32, each with at most 16 IP addresses, 8 gateways and 8 DNS servers. One without an address, or with one of more than 40 characters (a tunnel, InfiniBand), is left out; the rest of the inventory counts |
| Disks | 16 |
| Own values (`custom_values`) | 50, names of at most 40 lower-case letters, digits or underscores, values of at most 1'000 characters |
| Accounts and access (`access`) | 500 entries per list, 50 SSH keys per account; a value of the wrong kind is read as unknown, never refused |

The full payload format is in the [API reference](../developers/api.md#post-apiv1ingestdevice).
