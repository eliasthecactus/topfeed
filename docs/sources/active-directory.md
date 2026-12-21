# Active Directory

| | |
| --- | --- |
| Connection | Simple bind over LDAPS (port 636, default), StartTLS (port 389) or, if you choose it, unencrypted LDAP (port 389). Without encryption the bind password crosses the network in clear text, and domain controllers that require LDAP signing refuse the bind. Only bind and search are used: TopFeed never writes to Active Directory. |
| What is read | Computer accounts below the base DN, in pages of 1'000 and without an upper limit, with the filter `(objectCategory=computer)` unless you set another one. The base DN can be the domain root: the references Active Directory then adds to other partitions (`CN=Configuration`, `DC=DomainDnsZones`, `DC=ForestDnsZones`) are skipped and never followed, so the bind password is only ever sent to the configured domain controller. A domain controller that does not hold the base DN and only points to another server is reported as an error. Attributes: `objectGUID`, `cn`, `dNSHostName`, `operatingSystem`, `operatingSystemVersion`, `lastLogonTimestamp`, `pwdLastSet`, `userAccountControl`, `distinguishedName`, `whenChanged`, `description`. |
| Record ID | `objectGUID` |
| Identifiers for matching | The object GUID (same ID space as the Entra device ID for hybrid joined devices) and the hostname. No serial, no MAC. |
| Last seen | The later of `lastLogonTimestamp` and `pwdLastSet`. Both are coarse: Active Directory replicates `lastLogonTimestamp` with a delay of up to about two weeks. This is why the staleness timeout for Active Directory is 45 days. |
| Disabled | The account is disabled (`userAccountControl` bit `0x2`). |
| Link | Through the object GUID reported by a push agent or Intune, otherwise by name only. |

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `server` | | DNS name of the domain controller. With LDAPS or StartTLS it must be a name in its certificate. |
| `security` | `ldaps` | Connection security: `ldaps` (encrypted, port 636), `starttls` (encrypted, port 389) or `none` (port 389, the bind password and all data in clear text) |
| `port` | 636 with LDAPS, 389 otherwise | |
| `baseDn` | | Search base |
| `filter` | `(objectCategory=computer)` | LDAP filter |
| `bindDn` | | Account for the bind |
| `password` | | Secret |

`searchTimeoutMinutes` (default 30): a run whose search takes longer fails with a clear message instead of hanging. Connecting, StartTLS and signing in together may take 30 seconds, and so may the check of the search base in "Test connection".
