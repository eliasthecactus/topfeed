# Security

This page describes the security model as it is implemented: who can do what, how secrets are stored, and which paths need to be reachable from where.

> [!WARNING]
> The optional sign-in with Active Directory and Entra ID is tested against stand-ins, not against a real directory. Verify roles and sign-out in your environment before you rely on them. See [Status and known limitations](../status.md).

## Trust boundaries

```mermaid
flowchart LR
    subgraph Outside["Device networks"]
        AG["Push agents"]
        IP["Integration proxies"]
    end
    subgraph Internal["Admin network"]
        AD["Admins and viewers"]
        MON["Monitoring"]
        BI["Excel and Power BI"]
        AI["AI assistants"]
        TD["Card inside TOPdesk"]
    end
    PX["HTTPS: the application itself,<br/>or a reverse proxy in front"]
    subgraph Stack["TopFeed stack"]
        APP["Application"]
        DB[("PostgreSQL")]
        KEY[("Key ring")]
    end
    AG -->|"/api/v1/ingest/*, /api/v1/agent/*, /agent/*"| PX
    IP -->|"/api/v1/proxy/*"| PX
    AD -->|"Admin UI, sign-in"| PX
    MON -->|"/health/*, /api/v1/health"| PX
    BI -->|"/odata/*"| PX
    AI -->|"/mcp"| PX
    TD -->|"/embed/asset"| PX
    PX --> APP
    APP --> DB
    APP --- KEY
```

## Who authenticates how

| Caller | Mechanism | Scope |
| --- | --- | --- |
| Local administrator | User name and password, session cookie | Admin UI and `POST /api/v1/admin/run`, admin role |
| Local viewers | User name and password, session cookie | Admin UI, viewer role |
| People from Active Directory (optional) | User name and password, checked by a domain controller over LDAPS or StartTLS; then a session cookie | Admin UI and `POST /api/v1/admin/run`, role from the page [Sign-in](../admin/sign-in.md) |
| People from Entra ID (optional) | OpenID Connect; then a session cookie | Admin UI and `POST /api/v1/admin/run`, role from the page Sign-in or an app role |
| Push agent, reporting | `X-Agent-Id` and `X-Agent-Secret`, one credential per device | `POST /api/v1/ingest/device` |
| Push agent, registering | Nothing, or an enrollment key | `POST /api/v1/agent/enroll` |
| [Integration proxy](../admin/integration-proxies.md#security) | `X-Proxy-Secret`, one secret per proxy, after an admin approved it | `/api/v1/proxy/*`: registration, contact, records of its integrations, requests of push agents behind it |
| Monitoring | API key with purpose `monitoring` | Details of `GET /api/v1/health` |
| Excel and Power BI | API key with purpose `reporting`, as the password of a Basic sign-in or in `X-API-Key` | `GET /odata/v1/*` |
| AI assistants (off by default) | API key with purpose `assistant`, in `Authorization: Bearer` or in `X-API-Key` | `POST /mcp` |
| Card inside TOPdesk (off by default) | Card key of one asset in the address | `GET /embed/asset`, the card of this asset |
| Dashboards behind a link (none until an admin creates one) | Key of the link in the address | `GET /view`, the dashboards of this link |
| Anyone | None | `/health/live`, `/health/ready`, the state field of `/api/v1/health`, the agent script downloads, the sign-in page, and the setup page while no administrator exists |

### Admin UI

- Roles: `TopFeed.Viewer` can read, `TopFeed.Admin` can change. An admin is also a viewer.
- Every page requires at least the viewer role.
- Every change action checks the admin role in server-side code (Blazor Server runs page logic on the server). The read-only state of inputs is not the only protection.
- The local administrator always has the admin role, local viewers always the viewer role. For people from Active Directory and Entra ID the list on the page [Sign-in](../admin/sign-in.md) decides, and in Entra ID also an app role.
- A content security policy allows scripts, fonts and connections only from TopFeed itself, no scripts written into a page, and no page of TopFeed inside another site's frame. The one exception is the [card inside TOPdesk](#cards-inside-topdesk), while an admin has it switched on. Styles written into a page are allowed, because the interface library needs them.

### The local administrator

- The account does not exist after installation. It is created on the setup page, which only accepts a password during the first 5 minutes after the process starts (`LocalAdmin__SetupWindowMinutes`). After that a restart is needed. It can be created only once.
- The password needs at least 12 characters. Only a salted hash is stored (ASP.NET Core Identity password hasher, PBKDF2).
- After 5 failed sign-ins in a row from one client address, sign-in from that address is locked for 5 minutes, whatever user name was tried. Other addresses are not affected, so a stranger cannot lock the administrator out. The counter lives in memory and starts again at a restart.
- Sign-in and setup are also limited to 20 attempts per client address in 5 minutes.
- The session cookie is `HttpOnly` and `SameSite=Lax` and lasts 12 hours, extended while in use. A local session ends when the password is changed (all sessions, including the one that changed it), when the account is reset with `LocalAdmin__Reset`, and when local sign-in is switched off. Open pages notice within a minute and go to the sign-in page; another instance of TopFeed notices within 30 seconds.
- Creation, password changes, a lock and a reset are written to the audit log.
- `LocalAdmin__Reset=true` removes the account at start. Whoever can change the container's configuration can therefore take over the administrator. That is the same level of access as reading the database and the key ring.
- `LocalAdmin__Password` (or `LocalAdmin__PasswordFile`) creates the account at start without the browser setup, for unattended installations. It only applies while no administrator exists and never replaces a password that was changed later. The password is then readable by everyone who can read the container's configuration, so prefer the file form with a container secret, change the password after the first sign-in and remove the setting.
- The account stays on next to Active Directory and Entra ID: it is the way back in when they do not work. The web interface cannot switch it off. Its name is only checked in TopFeed, so its password never goes to a domain controller.
- `LocalAdmin__Enabled=false` in the configuration switches the local accounts off. Sign-in is then with Active Directory or Entra ID only.
- Next to Active Directory or Entra ID the setup page is only offered when `LocalAdmin__Reset=true` or `LocalAdmin__Enabled=true` is set explicitly; otherwise create the account with `LocalAdmin__Password` or `LocalAdmin__PasswordFile`. An installation that never had a local administrator therefore does not offer the setup to the first visitor after a restart.
- Without a session, `/api/*` answers 401 or 403 and never a redirect to Microsoft.
- With Active Directory or Entra ID set up, the pages are not forced to the setup form while no local administrator exists: their people can sign in even if nobody chose a local password in time.

### People from Active Directory and Entra ID

- Nobody gets in by having an account: a person or one of the person's groups must be in the list on the page [Sign-in](../admin/sign-in.md), or have an app role in Entra ID. Only an administrator can change the list, and every change is in the audit log.
- **Active Directory.** The connection is always encrypted and the certificate is checked; there is no option without. TopFeed looks the person up with its own account, and only asks Active Directory about the password of somebody who may sign in. The password is neither stored nor logged. An empty password is refused before it gets there, because LDAP would take it for an anonymous sign-in.
- A failed sign-in says the same for a wrong password, an unknown name and a person without access, and takes at least a second in every case. Only who enters the right password learns that it has expired or must be changed.
- After 4 wrong passwords for one person within 15 minutes, from all addresses together, TopFeed stops asking Active Directory about this person. So a stranger cannot lock the account there. The limits per client address apply as well.
- There is no second factor with Active Directory. Use Entra ID with Conditional Access if you need one.
- **Entra ID.** One tenant only: "common" and "organizations", which let in people of every company, are refused. TopFeed gets a signed ID token and keeps the name, the ID and the groups that are in the list, not the token.
- The role is worked out again at every request from the current list. Membership in groups and whether the account is enabled are asked again after 5 minutes; for Entra ID this needs a client secret. If the directory does not answer, a session goes on for at most 12 hours.
- Sign-out of somebody who came through Entra ID also ends the Entra ID session (OpenID Connect sign-out). Otherwise the next page would sign the person in again at once. The other way round it does not work.
- The password of TopFeed's account in Active Directory and the client secret are encrypted in the database and never shown again.

### Local viewers

- An administrator adds and removes them on the page [Sign-in](../admin/sign-in.md#local-users) and sets new passwords there. At most 200; for more people use Active Directory or Entra ID.
- The rules for the password, its storage, the lock after failed sign-ins and the session are those of the local administrator. A viewer can change the own password, nothing else.
- Removing a viewer, a new password and switching local sign-in off end the sessions of that viewer, open pages within a minute.
- A user name exists only once. A viewer stays a viewer: to give someone admin rights, use Active Directory or Entra ID.
- `LocalAdmin__Reset=true` and a reset of the data keep the viewers. "Reset everything" removes them.
- Adding, removing and password changes are in the audit log, without the password.

> [!CAUTION]
> **The first minutes after a fresh start**
>
> Until the administrator exists, anyone who can reach the port during the setup time can choose the password and becomes the administrator. Start a fresh installation on a trusted network and complete the setup at once. If nobody does, the time limit closes the door until the next restart, so a forgotten installation cannot be claimed later. Note that every restart of an installation that still has no administrator opens the setup again.

> [!CAUTION]
> **Development mode has no sign-in**
>
> With `ASPNETCORE_ENVIRONMENT=Development` and no Entra ID configuration, every request is treated as an admin. This mode exists for local work and demos. Never use it on a server that others can reach.

### Push agents

- Each agent creates its own secret (32 to 200 characters). The server stores only a SHA-256 hash and compares in constant time.
- **Push agents need no API key.** A report is authenticated by the agent's own ID and secret.
- A credential only works after approval, by an admin or through an enrollment key.
- The approval is pinned to the machine's serial number and SMBIOS UUID. A report with different values is held and the agent goes back to pending. See [identity pinning](../agent/enrolment.md#identity-pinning).
- Approving a new agent for a machine revokes the old agent of that machine.
- A stolen secret therefore allows one thing: sending inventory that claims to be that same machine, until the agent is revoked.

### Enrollment keys

- Form `tf_<prefix>_<secret>`, stored as a SHA-256 hash, shown once.
- Anyone with the key can register devices that are approved without review. Keep the key out of public scripts and repositories, use a separate key per rollout, and revoke it when the rollout is done.
- The agent removes the key from its configuration after the first successful registration.
- The anonymous script downloads (`/agent/windows`, `/agent/unix`) never contain a key.

### Keys for Excel and Power BI

- Same form and storage as enrollment keys: `tf_<prefix>_<secret>`, only a SHA-256 hash is stored, shown once.
- A key can read the tables of the [Excel and Power BI](../guide/excel-and-power-bi.md) feed and nothing else. The feed cannot change anything. Other keys do not open it.
- **One key reads the whole feed**, including personal data such as the user of a device. There is no restriction per department. Use one key per report or person, and revoke it when it is no longer needed.
- An admin can take single TOPdesk fields out of the feed. Local accounts and remote access details from the push agent are out until an admin adds them.
- The feed is only served over HTTPS (except in Development). Without a key for it, it gives nothing.
- Creating and revoking a key and every change of the fields is in the audit log. Single requests are not; the list of keys shows when a key was last used.
- What was loaded into a file stays there after a key is revoked. Protect the reports like the data itself.

### Keys for AI assistants

Off by default. See [AI assistants](../guide/ai-assistants.md).

- Same form and storage as the other keys. A key can use the read-only tools at `/mcp` and nothing else, and only while an admin has AI assistants switched on. Other keys do not open it.
- **What is read leaves your network** when the model of the assistant runs at a provider, including names of users. An admin can keep back single fields for all assistants. A field that is off for Excel and Power BI is off here too. Who logged on last, local accounts and remote access are off until an admin adds them.
- Values come from devices, and a text in them can try to give an assistant orders. No tool here changes anything, so such a text can do no harm in TopFeed. It can in other tools the same assistant may use.
- It is only served over HTTPS (except in Development), and requests from pages of other sites are refused.
- Creating and revoking a key and every change of the switch and the fields is in the audit log. Single questions are in the server log, with the names of the key and the tool.

### Cards inside TOPdesk

Off by default. See [TOPdesk card](../admin/topdesk-card.md).

- The widget in TOPdesk opens `/embed/asset?key=...`. The key is the ID of the asset and a signature (HMAC-SHA256, 128 bits) with a secret only TopFeed has. No key can be worked out from another one.
- **Whoever has a key and can reach TopFeed sees this one card without signing in.** It is read-only and has personal data (the primary user and changes of it, IP addresses, open alerts) and says whether the drives are encrypted, but it has no local accounts, no SSH keys and not the user who logged on last. Remote access and firewall are on it only when an admin switches them on: they tell where a device can be attacked.
- Keys do not expire. "New keys" replaces the secret and makes all of them useless at once. A single key cannot be revoked.
- Only this page may be shown in a frame, and only by the TOPdesk addresses an admin entered. It has no script and no form, and its content security policy allows neither.
- It is only served over HTTPS (except in Development), browsers do not store it, and it is limited to 600 requests per client address and minute.
- TopFeed's log has only the path of a request, not the key. A reverse proxy may log the whole address: see [Reverse proxy](./reverse-proxy.md#card-inside-topdesk).
- Switching the card or its remote access on or off, every change of the addresses and new keys are in the audit log, without the secret.

### Dashboard links

No link exists until an admin creates one. See [Dashboards](../guide/dashboards.md#links).

- The address is `/view?key=...`. The key has 256 random bits. TopFeed stores its SHA-256 hash, shows the key once and compares in constant time.
- Without a valid key the answer is an empty 404, the same for no key, a wrong, a revoked and an expired one, and over plain HTTP (except in Development).
- **Whoever has a link sees its dashboards without signing in.** They are read-only. What is on them is up to the admins: numbers only, or lists with names of devices and users. The page for new links says when a dashboard has such names. A list of devices without encryption is useful to an attacker as well, so think about who walks past the screen.
- A link opens only the dashboards chosen for it. It gives no session, no cookie and no way to another page or to the API.
- Each link can expire and can be revoked by itself. A page that is open goes blank within a minute.
- The page may load only TopFeed's own script and style sheet, has no form and cannot be shown in a frame. Browsers do not store it.
- TopFeed's log has only the path of a request, not the key. A reverse proxy may log the whole address, and the browser of the screen keeps it in its history: see [Reverse proxy](./reverse-proxy.md#dashboards-behind-a-link).
- Creating, changing and revoking a link and every change of a dashboard are in the audit log, without the key.

### Limits by address

Off by default. See [Network access](../admin/network-access.md).

- The rules are checked for every request before anything else answers: before sign-in, keys, links and the redirect to HTTPS. What belongs to no part of its own counts as the web interface, so nothing is open by accident.
- The address comes from the connection. `X-Forwarded-For` counts only from a trusted proxy.
- An address that stands for many clients (the gateway of a container's network, a proxy that is not trusted or does not name its client) counts only when it is in a list itself, never through a network around it. A proxy that is not trusted and adds no header of its own cannot be told from a client.
- An address is no proof of who somebody is. The rules replace neither sign-in nor keys.
- When the rules are changed, open pages of addresses that are no longer allowed lose their connection.
- Whoever can change the container's configuration can switch the rules off with `NetworkAccess__Enabled=false`.

## What a hostile sender can and cannot do

| Attempt | Result |
| --- | --- |
| Send inventory without a credential | `401 enrollment_required` |
| Register many fake devices without a key | Requests wait as pending. Limits: 50 pending per address, 2'000 in total, 30 registrations per address and hour. Nothing is processed without approval. Pending requests without contact expire after 30 days. |
| Reuse an approved agent's secret for another machine | The serial number or UUID differs, the payload is held and the agent returns to pending. |
| Register a new agent that claims the serial of an existing machine | The request carries a warning. If an admin approves it, the old agent is revoked. The decision is in the audit log. |
| Send huge or deeply nested payloads | Rejected: 10 MB body limit, JSON depth 16, limits on list sizes. |
| Flood the ingest endpoint | Rate limit per agent (10 per hour) and per client address (1'000 per hour, `Ingest:PerAddressPerHour`). The per-agent limit is counted per enrolled agent after its ID and secret were checked, so a sender that only names or makes up an `X-Agent-Id` cannot use up an agent's requests; requests without a valid credential are held by the per-address limit. Devices behind one NAT address share that limit; raise it if needed. |

Inventory data is **claims made by a device**. TopFeed treats it accordingly: matching needs hard identifiers, hostname alone never creates a full link, and everything can be reviewed in dry run.

## Secrets at rest

| Secret | Storage |
| --- | --- |
| Integration passwords, tokens, client secrets, the SMTP password | Encrypted with ASP.NET Data Protection in the database. Write-only in the UI. Masked in the audit log. |
| Private key of the HTTPS certificate, and the key of a pending signing request | Encrypted with ASP.NET Data Protection in the database. Never shown and never written to the audit log. |
| Passwords of the local administrator and the viewers | Salted hash only |
| Data Protection key ring | Files in `DataProtection:KeyDirectory` (`/keys` volume, `/data/keys` in the all-in-one image). Optionally encrypted with a certificate (`DataProtection:CertificatePath` or `DataProtection:CertificateThumbprint`). In production TopFeed writes a warning to the log at start while the key ring is not encrypted or lies in the default folder. |
| Secret of the card keys | Encrypted with ASP.NET Data Protection in the database. Never shown and never written to the audit log. The keys themselves are in TOPdesk, and in the details of the changes TopFeed made there. |
| Agent secrets | SHA-256 hash only |
| API keys, keys of dashboard links | SHA-256 hash and a visible prefix |
| Database password | The `.env` file on the host. Keep it at mode 600. The all-in-one image has no database password: its PostgreSQL only accepts the container's own user on a unix socket. |

Consequences:

- A database dump alone does not reveal integration passwords or the HTTPS private key. A dump **plus** the key ring does. Protect the backup folder, which contains both.
- If the key ring is lost, stored integration secrets cannot be decrypted. Enter them again. The HTTPS certificate cannot be read either: the application then creates a new self-signed one at start. The card keys stop working, and the next sync run writes new ones.

## Network exposure

- The application serves HTTPS itself on port 8443 (published as 443 by the compose files) with the certificate from the Certificates page. Plain HTTP on port 8080 is bound to `127.0.0.1` by the compose files. It redirects to HTTPS, except `/health/*`.
- A reverse proxy in front is optional.
- If forwarded headers are enabled, only the proxies and networks you list are trusted for `X-Forwarded-*`. Without that, rate limits and the recorded source address would see the proxy's address or a forged one.
- Without a proxy that does it, the page Network access limits by address who may open the web interface, the cards, the dashboards, the feed, the assistants, the agent paths and the health checks. Off by default. See [Network access](../admin/network-access.md).
- If agents report from outside, publish only `/api/v1/ingest/*`, `/api/v1/agent/*` (`enroll`, `checkin`, `extensions`) and `/agent/*`. Keep the admin UI on the internal network. See [Reverse proxy](./reverse-proxy.md#publish-only-what-agents-need).
- Excel and Power BI need `/odata/v1/*` over HTTPS and nothing else. Open it only for the networks that use it. See [Excel and Power BI behind a reverse proxy](./reverse-proxy.md#excel-and-power-bi).
- AI assistants need `/mcp` over HTTPS and nothing else, and only when they are switched on. See [AI assistants behind a reverse proxy](./reverse-proxy.md#ai-assistants).
- The card inside TOPdesk needs `/embed/asset` from the browsers of the people who work in TOPdesk, not from the TOPdesk server. See [Card inside TOPdesk](./reverse-proxy.md#card-inside-topdesk).
- Dashboards behind a link need `/view` from the screens and browsers that show them. See [Dashboards behind a link](./reverse-proxy.md#dashboards-behind-a-link).
- The application redirects HTTP to HTTPS and, outside Development, sends HSTS.

Outbound connections go to TOPdesk, Microsoft Graph, Azure Resource Manager, the Falcon API, Splashtop, vCenter, your domain controllers (LDAPS), your mail server and, only if you add the [Lenovo integration](../sources/lenovo.md), `supportapi.lenovo.com`, which gets the serial numbers of your Lenovo devices. TOPdesk is only accepted over HTTPS. vCenter certificate validation is on by default.

## Server certificate

- At the first start the application creates a self-signed certificate (RSA 2048, valid 397 days) and replaces it 30 days before it expires. It checks at start and every 12 hours.
- **A self-signed certificate is not trusted by browsers or by the push agents.** Install a certificate from an authority your devices trust before you roll out agents. As a stopgap the agents can be told to skip the check (`-Insecure` on Windows, `--insecure` on Linux and macOS, see [Untrusted server certificate](../agent/server-address.md#untrusted-server-certificate)). The connection stays encrypted, but the device can no longer tell the real server from someone pretending to be it. Use it inside your own network and remove it once the server has a certificate the devices trust. An agent that skips the check sends its inventory and its secret to whoever answers under the server's address. There is no certificate pinning.
- An admin can create a signing request on the Certificates page. The private key is created in the application and stays there. Or upload an existing certificate with its key.
- An upload is checked: the key must belong to the certificate, the certificate must be within its validity and usable for server authentication. The names in the certificate are not compared with the address you use.
- Uploaded certificates are not renewed automatically. The alert "Certificate expires" tells the administrators 30 days before the end and again after it, by e-mail or TOPdesk incident as set under Notifications. See [Alerts](../guide/alerts.md#certificate-expiry).
- Every change is in the audit log with subject, fingerprint and expiry.

## Trusted certificate authorities

A container does not see the certificate store of its host. If an internal system uses a certificate from your company PKI, upload the authority on the Certificates page.

| | |
| --- | --- |
| Used for | TOPdesk, vCenter, Microsoft Graph and Azure with the Entra ID token requests for them, the sign-in with Entra ID and Active Directory, CrowdStrike, SentinelOne, Tenable OT Security, Splashtop, the Lenovo warranty lookup, LDAPS to Active Directory, SMTP |
| Not used for | The PostgreSQL connection and the certificate named in `DataProtection__CertificateThumbprint`. These use the system store (`SSL_CERT_DIR`). |
| How it decides | The system's authorities are tried first. Only if the chain is not trusted there, it is checked again against the uploaded root certificates. That second check also requires the certificate to be meant for servers (extended key usage "server authentication", or none at all): a client or user certificate from the same PKI is refused. |
| Still checked | The host name. An uploaded authority never makes a certificate for another name acceptable. There is no "trust everything" switch. |
| Not checked | Revocation, for chains that end in an uploaded root. Internal revocation lists are often not reachable from a container. |
| Accepted files | PEM, DER or `.p7b`, several certificates per file, at most 50 in total. Files with a private key and expired certificates are rejected. |
| Takes effect | For new connections at once. |

Upload the root certificate. An intermediate certificate is not trusted by itself: it only helps to build the chain when a server does not send it, either to an uploaded root or to a root the system already trusts.

Connections are kept for at most 5 minutes, so a connection made while an authority was trusted ends soon after the authority is removed. Outbound API clients keep no cookies and follow no redirects: a server that answers with a redirect gets an error, not a second request (with session headers) to another address.

An uploaded authority can vouch for **any** host name TopFeed connects to, including public ones. Upload only authorities you control. Adding and removing is in the audit log.

This was tested against a local TLS test server in the integration tests. A real system with a certificate from an uploaded authority is not confirmed.

## Least privilege for integrations

Give each integration account read access only, with one exception:

| Integration | Access needed |
| --- | --- |
| Active Directory | Read computer objects below the base DN |
| Intune | App registration with the Graph application permission `DeviceManagementManagedDevices.Read.All`. Only if software is read: `DeviceManagementConfiguration.ReadWrite.All`, which Microsoft lists as the narrowest permission for report exports (there is no read-only one); TopFeed only starts the "Discovered apps" export with it. |
| SentinelOne | API token of a service user with the role Viewer |
| Tenable OT Security | API key of a user with the role Read Only |
| CrowdStrike | API client with read access to hosts (and Discover, if software is read; and Zero Trust Assessment, if the scores are read) |
| Splashtop | On-Prem gateway: an API client with the narrowest scope that reads computers and the inventory. Cloud: an API token with "Read only". |
| vCenter | Read-only role |
| Lenovo warranty | A client ID with the role `WebAPI.Warranty` only |
| Azure | App registration with the role Reader on the subscriptions, or a custom role with `Microsoft.Resources/subscriptions/read`, `Microsoft.Compute/virtualMachines/read`, `Microsoft.Compute/disks/read` and `Microsoft.Network/networkInterfaces/read`. No Graph permission. |
| TOPdesk | Operator with an application password. Read and write on asset management for the mapped templates. Create incidents only if you use that channel. |

## Audit

- Every settings change, every integration change and every manual decision (link, unlink, accept, dismiss, approve, reject, revoke, mute) is stored with user, time, old and new value.
- Every write to the outside is stored as an action with its state: planned, executed or failed.
- Field values keep a history per device, 180 days by default. Sync runs and their actions are kept 90 days, the audit log for good. See [Configuration](./configuration.md) for the limits.
- Audit entries, alerts and errors can be forwarded to a syslog server or SIEM (Syslog page, RFC 5424 over UDP, TCP or TLS). See [Syslog](./syslog.md).

## Not implemented

Planned in the specification and not in the code: device certificates for agents, a signed compiled agent, separate listeners for agent and admin traffic, separate database roles. See [Status and known limitations](../status.md#planned-not-built).
