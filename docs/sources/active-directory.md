# Active Directory

| | |
| --- | --- |
| Connection | Simple bind over LDAPS (port 636, default), StartTLS (port 389) or, if you choose it, unencrypted LDAP (port 389). Without encryption the bind password crosses the network in clear text, and domain controllers that require LDAP signing refuse the bind. Only bind and search are used: TopFeed never writes to Active Directory. |
| DNS names | Optional (`readDns`, off by default): static entries and aliases of the DNS zones, see [DNS names](#dns-names). |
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
| `readDns` | off | "Also read DNS names": read the DNS zones on this domain controller, see [DNS names](#dns-names) |

`searchTimeoutMinutes` (default 30): a run whose search takes longer fails with a clear message instead of hanging. Connecting, StartTLS and signing in together may take 30 seconds, and so may the check of the search base in "Test connection".

## DNS names

With **Also read DNS names**, TopFeed reads the DNS zones that Active Directory stores and shows each device the names that lead to it: `erp.corp.example.com` with the address of the server, `files.example.com` as an alias of it. They are on the [device page](../guide/devices.md#device-page) (tab Network), on the [TOPdesk card](../admin/topdesk-card.md) and in the [search](../guide/search.md), and you can map them to TOPdesk.

### What you need

- The domain controller you entered must also be a **DNS server**. Otherwise it has no copy of the zones, and "Test connection" says so.
- The account usually needs nothing more. Every domain account can read the zones and what an administrator entered there. What computers registered themselves is hidden from it by default, and TopFeed can do without (see [A name is missing](#a-name-is-missing)).
- No further port. TopFeed reads the zones over the same LDAP connection and sends no DNS queries.

### Which zones

**All** forward zones the domain controller has: those of the domain, those of the forest, those in an application partition of your own and old ones below `CN=System`. "Test connection" lists them. TopFeed looks at all of them together, so an alias in one zone can lead to a name in another one.

| Not read | Why |
| --- | --- |
| Zones of another domain | They are on the DNS servers of that domain. Add a second Active Directory integration for it. Aliases between the zones of two integrations work. |
| Zones in a file, secondary zones, stub zones and conditional forwarders | They are not stored in Active Directory. The same is true of every DNS server that is not from Microsoft. |
| Reverse zones, `_msdcs` and other names with an underscore | They name no device, or only for Windows itself. |

### Which device gets a name

- **Static entries** (A and AAAA) belong to the device that has the address. Entries a computer registers by itself are left out: they only repeat its hostname.
- An **alias** (CNAME) is followed to its end, also over several aliases and zones. It belongs to the device with that name or address, even when the entry at the end is not static. If no zone that was read has an entry for the name at the end, or the account cannot read it, the alias belongs to the device with that **hostname**, as long as only one has it and it reports no other domain.
- An address counts only while **one** device has it. When two report it, the one that reported it in the last 7 days wins; if both did, nobody gets the name. Machines without an asset count as well.
- **Computers, phones and tablets** get a name through their address only if the address is fixed, or the name is their own hostname. Otherwise a notebook at home would become the printer that has the same address in the office. Servers, virtual machines and OT devices have no such limit.
- Two machines with the same hostname in two zones stay apart when a source reports their full name or domain.
- Addresses in the [ignored IP ranges](../admin/rules.md#matching) give no name, and neither do archived assets.

TopFeed compares names and addresses in every sync run, so a name follows an address that moves. It reads the zones as often as the computers; choose **Sync now** on the Integrations page to see the first names at once. If a zone cannot be read, the run shows a warning and the entries known before stay.

### A name is missing

Look at the last run under **Sync runs**. Two lines are about DNS:

| Line | Meaning |
| --- | --- |
| `3 DNS zone(s) with 840 entries, 310 more that the account cannot read` | What was read. Without this line the switch is off, or Active Directory was not read in this run. |
| `DNS names: 95 on 60 device(s), changed on 2` | How many of them lead to a device |

- **Entries the account cannot read** are usually those computers registered themselves, and nothing is lost: TopFeed leaves them out anyway and finds the end of an alias by the hostname. If a static entry or an alias is among them, allow the account to read the zone: in the DNS console under **Properties**, **Security**, for the zone and all descendant objects.
- **An alias leads to a name that is not the hostname of the device**, and the entry of that name cannot be read: the same permission helps.
- **No device has the address** of a static entry, or two have it: compare it with the addresses on the tab Network.

### In TOPdesk

Map these values under [TOPdesk mapping](../admin/topdesk-mapping.md#field-mapping) to text fields. Nothing is written until you do.

| Value | Content |
| --- | --- |
| `dns_names` | The static entries with an address, separated by commas |
| `dns_aliases` | The aliases |

A list is cut at 1'000 characters. TOPdesk refuses a text that is longer than its field, so choose one that is long enough.

Unlike other values, a DNS name does not stay in TOPdesk when it is gone: TopFeed then empties the field it filled. It leaves a text alone that somebody typed there. While only this integration is in [dry run](../guide/dry-run.md), only the DNS names wait on the Changes page, and everything else about the device is written.
