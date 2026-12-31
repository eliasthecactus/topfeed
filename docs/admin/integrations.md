# Integrations

Path `/integrations`. A table of all integrations with three switches each: **On**, **Dry run**, **Demo data**.

- **Add** or edit an integration in the side panel. The fields depend on the type (for Splashtop also on cloud or On-Prem gateway). Secrets are write-only.
- **How to set it up with least privilege**, in the side panel: per type the account or app registration to create, the exact rights and the addresses TopFeed must reach. Open when you add an integration.
- **Test connection** checks the credentials without storing data. Not available for the push agent.
- **Sync now** starts a manual run that reads only this integration.
- **Delete** removes the integration. Records it already delivered stay in the database.

Switching "Dry run" off asks for confirmation.

An integration marked "through" and a name is read by an [integration proxy](./integration-proxies.md) in another network. Its connection and its credentials are set there. Here you decide about dry run and can pause it.

## Properties of an integration

Edited on the **Integrations** page. Common properties of every integration:

| Property | Meaning |
| --- | --- |
| ID | Lower-case letters, digits and dashes. Cannot be changed later. Examples: `topdesk`, `intune`, `vcenter-1`. The push agent always has the ID `push-agent`. |
| Name | Display name |
| Type | TOPdesk, Push agent, Active Directory, Intune, CrowdStrike, Splashtop, vCenter, Azure, SentinelOne, Tenable OT Security, Lenovo warranty. TOPdesk, the push agent and Lenovo exist once; the other types can be added several times (for example two vCenters). The type cannot be changed later. |
| On | Disabled integrations are not read. Their existing records stay. |
| Dry run | Holds back every write caused by data from this integration, software included. Not for TOPdesk and Lenovo: use the global or per-kind switches on the Dry run page. See [Dry run](../guide/dry-run.md). |
| Demo data | Uses the built-in demo fleet instead of the real system. Cannot be switched on in Production. |
| Interval | Minutes between reads, 5 to 10'080. Not for TOPdesk, the push agent and Lenovo: TOPdesk is read, pushed data is processed and new Lenovo devices are looked up in every sync run (`Scheduler__IntervalMinutes`). |

Secrets (passwords, tokens, client secrets) are write-only. They are stored encrypted, never shown again and replaced only when you type a new value.

The side panel shows, for each type, **How to set it up with least privilege**: the account or app to create, the rights it needs and the addresses TopFeed must reach. It is open when you add an integration.

The settings of each type are on its page under [Sources](../sources/overview.md). The push agent has no connection settings.
