# SentinelOne

| | |
| --- | --- |
| Connection | Management API 2.1 of your console (`https://<console>/web/api/v2.1/`) with the API token of a service user. Only GET requests are sent. |
| Permissions | The role **Viewer** on the account or sites to read. The token expires on the date chosen when it was created: reading then fails with HTTP 401 and the "Sync failure" alert follows. |
| What is read | All agents, in pages of 500: computer name, serial number, model, operating system, domain, processor, memory, network interfaces with MAC and IP addresses, agent version, site, last active date. The model often arrives as "Vendor - Model"; the vendor is split off only if TopFeed knows it. |
| Record ID | The agent ID. A reinstalled agent has a new one and is linked again by its serial number. |
| Identifiers for matching | Agent ID, serial number, hostname. The type of a network interface is unknown, so its MAC address alone never links. |
| Last seen | The agent's last active date. |
| Disabled | Not used. SentinelOne can decommission agents by itself when they are offline for a while, so this says no more than the last active date. Decommissioned agents keep their record, marked in the sources grid; "Decommissioned agents: Leave out" drops them. They are queried separately. If that query fails, the result is marked incomplete, so no record is deleted in that run. Uninstalled agents are left out. |
| Software | Optional (`includeSoftware`), one request per agent in every run, 4 at a time. After 5 failed requests the rest is skipped with a warning, and the last known software stays. The date of installation comes along. |

The last logged-on user is not taken over: SentinelOne reports it without its domain, and the value in TOPdesk would change between two spellings.

> [!WARNING]
> **Not tested against a real console**
>
> Requests and field names follow public integrations with SentinelOne, because its API reference is only available in the console. Use "Test connection" and check the first records on the Devices page.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `baseUrl` | | Address of the management console |
| `apiToken` | | API token of a service user |
| `decommissioned` | `keep` | `leave_out` ignores decommissioned agents |
| `includeSoftware` | off | Read installed applications (one request per agent) |
