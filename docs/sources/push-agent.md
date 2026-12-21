# Push agent as a source

| | |
| --- | --- |
| What is read | Hostname, serial number, SMBIOS UUID, manufacturer, model, chassis type, virtual flag, OS family, name, version and build, CPU, RAM, built-in drives with their volumes, used space and encryption, Secure Boot, TPM, network adapters with MAC and IP addresses, last logged-on user, domain, and the installed software. |
| Record ID | The agent ID, a random UUID created on the device at first run. |
| Identifiers for matching | Agent ID, serial number, SMBIOS UUID, MAC addresses of physical adapters, hostname, plus the IDs the device knows about itself in other systems: Entra device ID, Active Directory object GUID, Intune device ID, Falcon agent ID, Splashtop ID. |
| Last seen | The collection time of the newest accepted payload. |
| How often | The agent checks in every 10 minutes and sends a full report when TopFeed asks for it: every 4 hours by default, or sooner when requested on the device page. The server processes the queue in every run. |
| Disabled | There is no disabled state. A revoked or rejected agent can no longer deliver data. |
| Ownership | Always treated as corporate. |

The cross-system IDs are what makes the push agent valuable for matching: one agent record can tie the Intune, CrowdStrike, Active Directory and Splashtop records of the same machine together without relying on names.

Details: [Push agent](../agent/overview.md) and [Enrolment and approval](../agent/enrolment.md).
