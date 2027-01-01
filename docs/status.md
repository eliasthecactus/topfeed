# Status and known limitations

This page says plainly what has been verified and what has not. Read it before you connect TopFeed to production systems.

> [!CAUTION]
> **One real environment is not every environment**
>
> TopFeed has been used in one real environment and worked there, with the systems listed below. Your versions, roles and data differ: expect to find differences, and keep dry run on until you have reviewed the planned changes.

## Used with real systems

| System | State |
| --- | --- |
| TOPdesk, Microsoft Intune, Active Directory, CrowdStrike Falcon, VMware vCenter, Splashtop On-Prem gateway, push agent | Used in one real environment, and it worked |
| SentinelOne, Tenable OT Security, Microsoft Azure, Splashtop cloud, Lenovo warranty | Tests with sample data only |

TopFeed also wrote to that TOPdesk, with dry run off. What is recorded is that these systems were used, not every single function. Optional parts and writes that nobody has confirmed one by one stay listed as open under [TOPdesk API assumptions](#topdesk-api-assumptions) and [Source adapters](#source-adapters).

## What was tested and how

| Area | How it was tested | Not tested |
| --- | --- | --- |
| Matching, merging, software, alert rules | Unit tests in `tests/TopFeed.Core.Tests`; since when software is installed through updates, a second source, a product merge and the upgrade in integration tests | Behaviour with real, messy fleet data |
| Sync pipeline end to end | Integration tests with PostgreSQL and the demo fleet (`tests/TopFeed.Integration.Tests`) | More than one real environment |
| Source adapters | Unit tests with canned HTTP and LDAP responses (`tests/TopFeed.Sources.Tests`) | The live APIs, in an automated test. See [Used with real systems](#used-with-real-systems) and [Source adapters](#source-adapters) |
| TOPdesk client | Unit tests with canned requests and responses (`tests/TopFeed.Topdesk.Tests`), those of the data grids shortened from a real TOPdesk, and the in-memory demo TOPdesk | The open [assumptions](#topdesk-api-assumptions) |
| Unix agent script | macOS with bash, Ubuntu and Rocky containers, systemd timer. A test on GitHub (`tests/agent-unix-changes.sh`) checks when a change of the software is reported, against a small server on the same computer; `tests/agent-unix-bios.sh` checks the BIOS passwords with made-up files, `tests/agent-unix-software.sh` the days of installation. Those were also read in a Debian container | The days of installation on a real system with rpm; macOS LaunchDaemon installation as root |
| Windows agent script | PowerShell 7 on macOS and PSScriptAnalyzer. A test on GitHub (`tests/agent-windows.ps1`) collects the inventory of a Windows Server with Windows PowerShell 5.1 and PowerShell 7 on every push; `tests/agent-windows-functions.ps1` checks when a change of the software is reported and what is said about BIOS passwords, with made-up data | The installation, the scheduled task and the update in an automated test; Windows clients; the BIOS password on a real HP, Dell or Lenovo |
| Sign-in | Local administrator: first-start setup, the closed setup after the time limit and its reopening after a restart, sign-in, wrong password, lockout, password change and sign-out, in integration tests and clicked through in headless Chrome against a container | |
| Sign-in with Entra ID | Against a web server that stands in for Microsoft, with signed tokens. Integration test through the whole application: a role from the token, no role, a token of another tenant or issuer, a cancelled and a forged sign-in, sign-out, and a certificate only an uploaded authority vouches for. In headless Chrome against a container, with and without the local administrator: administrator, viewer and no role, sign-out over a second host as with a federated organisation | A real tenant, Conditional Access, group assignment |
| Local viewers | Integration tests: added, signed in, own password change, password set by the administrator, removed, each ending the right sessions; names that are taken. In headless Chrome: a viewer added on the Account page signs in and sees five settings pages without a way to change them; the server refuses a run started by a viewer | Every single page as a viewer |
| Content security policy | All pages were opened in headless Chrome as administrator, documentation with diagrams included, without a blocked script, style or connection. The same for the sign-in and sign-out with Entra ID against a stand-in for Microsoft | Other browsers |
| Backup before an upgrade | Integration tests with a stand-in for `pg_dump`. With both images: an upgrade from 0.15.5 with a database change saved the database first; a folder that cannot be written stopped the upgrade with the database unchanged; in the all-in-one image the previous version ran again after restoring that backup | Large databases |
| History limits | Integration tests for each limit, what is kept, and a run in dry run | The first clean-up of a database with years of history |
| Built-in HTTPS and certificates | Self-signed certificate at start and its renewal (integration test); signing request signed by a test authority made with OpenSSL, `.pfx` upload, PEM certificate with RSA and with EC key, rejected uploads, switch back to self-signed, each checked with `openssl s_client` against a running container | A real certificate authority, real browsers trusting the result, agents connecting over it |
| Trusted certificate authorities | Integration test with a local TLS server: refused before the upload, accepted after it, a wrong host name still refused, refused again after removal | Any real system. LDAPS, SMTP and the Entra ID token requests of the sources use the same check but were not exercised. |
| Administrator from the configuration | Integration test: unusable password refused, creation from a password file with an own user name, a later password change is kept at the next start, reset plus password sets it again. A local instance was started with `LocalAdmin__Password` and the sign-in worked. | A container secret mounted by Docker or Kubernetes |
| Agents and an untrusted certificate | Against a local instance with the self-signed certificate: the Unix script and the Windows script (PowerShell 7 on macOS) stop at once with a hint without the option, and register and deliver with `--insecure` / `-Insecure` / `TOPFEED_INSECURE=1`. The switch on the Agent deployment page and the downloaded script were checked in headless Chrome. | Windows PowerShell 5.1, the Windows one-liner, and an installed agent's scheduled runs with the stored option |
| Certificate expiry alert | Unit test of the rules; integration test: an uploaded certificate and a trusted CA with a few days left each produce one e-mail to the administrators, no repeat in the next run, resolved after the renewal | The TOPdesk incident channel for this type, the alert for an already expired certificate in a full run |
| Fixes after the code review | Integration tests: a failed TOPdesk read counts as an integration failure and the alert step still runs (sync failure and certificate alert sent); sessions end after a password change and a reset; lockout per address; placeholder serial numbers and UUIDs; a report without identity is not processed; a client-only certificate from an uploaded CA is refused (the test fails without the fix); Intune keeps the optional properties Graph accepts. Against a local instance in headless Chrome: a password change sends the own and another browser to the sign-in page, and an open page goes there within a minute. With a dummy Entra ID configuration and no local administrator: the sign-in page offers Microsoft sign-in before and after the setup time. | Entra ID sign-in and sign-out against a real tenant; the per-address ingest limit under load |
| Alert coverage | Unit tests: a Windows VM seen only by vCenter raises "Missing security agent"; a VM that stays powered off raises "Inactive device" and not "Only in TOPdesk"; a device known only to vCenter without a date or only to Splashtop raises "Inactive device" after its threshold; "Only in TOPdesk" waits for the configured days. Integration tests: a device known only to Active Directory or only to Splashtop becomes an unknown device (the test fails without the fix), an AD record joins the group of the same hostname, a source that stops reporting a date keeps the last one. | These cases one by one with real data |
| Status rules and sources grid | Unit tests: every combination of the three status groups with the three source states gives the documented alert; data from before a status change is not fresh; the grid rows carry details and links. Integration test with the demo data: the grid is written once per asset and not again in the next run, and the states "active", "inactive" and "no source" are stored on the devices. | A confirmed write of a data grid to a real TOPdesk; the CrowdStrike host link; the Intune device link |
| Admin UI | All pages were opened in Chrome (desktop and phone width, light and dark) with an automated layout check; the agent approval flow and table sorting were clicked through; the Certificates page was clicked through in a container | Entra ID sign-in, other browsers |
| Excel and Power BI | Integration tests over HTTP: sign-in, filters, paging during a change, column types, fields that are switched off, trends; an independent OData reader checks the answers. In Excel for Mac, the devices, installations, software, trends and a saved view of the demo data were loaded, and a refresh was tried, through a local forwarder that added the key. Behind nginx and Caddy with the rules from the documentation: sign-in with a key and all rows over several answers, read with curl | Power BI (Desktop and service), Excel on Windows, the sign-in window of Excel with a key, the connection file, a fleet with several hundred thousand installations |
| Search box | Integration tests: a device by each of its values, machines without an asset, software, alerts, words with a special meaning in SQL. A fleet of 5'000 generated devices answered in 0.1 to 0.4 seconds. With the demo data in the browser, on desktop and phone width, light and dark, with mouse and keyboard | Browsers other than Chrome, the hint "Ctrl K" on Windows and Linux |
| AI assistants | Integration tests over HTTP with the official MCP client: switched off, without a key, with a wrong, revoked or other key, plain HTTP, another site; every tool against the database; wrong questions; each of the main values switched off and then looked for in every answer. Claude Code connected to a local instance with the command from the page | Real use by an assistant over days, VS Code, Claude in the browser or desktop app, Microsoft Copilot Studio, a certificate of a company's own authority, a reverse proxy in front |
| Card inside TOPdesk | Unit and integration tests: keys that are altered, of another asset or made with an older secret; allowed addresses; no other page in a frame; a card has only the chosen values and shows them as text; encryption, TPM and Secure Boot from what an agent sends; remote access only when it is switched on, and never accounts or SSH keys; keys written once, again after "New keys", and not in dry run. With the demo data in headless Chrome: a computer, a virtual machine, a host, a phone, a software asset and the message without a key, in a frame on a test page with another address, 900 and 420 pixels wide; a page whose address is not allowed is refused; the settings page was clicked through | A real TOPdesk: whether the frame loads there, what the widget does with an empty field, whether "Open in TopFeed" may open a new tab, what users of the Self-Service Portal see. Other browsers |
| Software page | Integration test through the whole application: versions and devices agree with the catalog, a device with two versions, a machine that is not in TOPdesk, one version only, a product that is gone. With the demo data in the browser | A catalog with thousands of products |
| Dashboards | Unit and integration tests: every ready tile with the numbers of the database, shares with devices that report nothing, the choice of templates, lines per day; the same empty answer without a key, with a wrong, revoked or expired one and over HTTP; a link opens only its own dashboards; the key is stored nowhere. With the demo data in headless Chrome: the four templates at 1366, 1920 and 3840 pixels and on a phone, light and dark; rotation, a restart of TopFeed and a revoked link while the page was open | The browser of a real television, days without a break, several hundred screens |
| Network access | Integration tests through the whole application: every part from an address of every other part, other spellings of the paths, a proxy that is trusted, not trusted or silent, two proxies in a row, made-up headers, many refused addresses, no start with rules that cannot be read. An open page that loses its connection: with a stand-in for the connection, and once by hand with a real one. Both images on Linux with Docker: the address of an IPv4 client arrives; the gateway of the network (IPv6, a connection from the host) and a proxy that is not trusted stay out although a network around them is allowed; the health check of the container and the switch in the configuration. The same with Docker Desktop on macOS. In the browser behind a small test proxy: rules, a change of the trusted proxy that would keep out the admin, and rules somebody else has changed | Rootless Docker, a container network with IPv6, Kubernetes, the bundled Caddy or nginx in front |
| Integration proxies | Integration tests with TopFeed and the proxy as whole programs, only the network between them simulated: registration, approval, records, "Sync now", pause, off, revoke, a connection cut during a delivery, a restart, a proxy installed anew, a push agent with its registration and signed answers. Unit tests of the proxy: its storage, versions that do not fit, answers that are not from TopFeed, real TLS connections with the confirmed key, a renewed certificate with the same key and one with another. In a browser with both programs on one computer, with demo data, at desktop and phone width, light and dark. The Unix agent 1.10 ran in an Ubuntu container through the proxy. The proxy image was built and started on macOS (arm64) | A real OT network with a firewall in between, a real system read through a proxy, the Windows agent through a proxy, large inventories over a slow line, an HTTP proxy on the way, weeks of operation |
| Container images | Both images were built and started with Docker on macOS (arm64): health check, setup page, restart with kept data, clean stop, `topfeed-backup` in the all-in-one image, the standard image against a separate PostgreSQL container. The compose stack was started, upgraded and rolled back with the backup made before the upgrade | The compose files with the reverse proxy, long-running production operation |
| Release workflow | It has published all 47 releases up to 0.17.0 for `linux/amd64` and `linux/arm64`, each after all tests and a start of both images, the last one also after an upgrade from the release before | An upgrade on GitHub that changes the database: 0.17.0 did not |

## TOPdesk API assumptions

`src/TopFeed.Infrastructure/Topdesk/TopdeskClient.cs` was written from TOPdesk's documentation. These parts work with a real TOPdesk:

- reading the templates with their fields, the asset list page by page, and the assets themselves
- updating the fields of an asset, with dropdown values as option IDs
- the request that creates an asset (`POST /assetmgmt/assets` with `type_id`)

For these it is not recorded that a real TOPdesk accepted them. Most are marked "Unverified" in the code:

- the modification date filter of the asset list, only used with `Topdesk__IncrementalReads`
- how the asset list shows an empty field: TopFeed takes an empty text, `null` and a field that is asked for but missing in the answer as empty
- whether number and date fields accept the text values TopFeed sends
- whether a template numbers its assets (`metadata.autoNumbering` of `GET /assetmgmt/assets/blank?templateId=`) and the maximum length of the Asset-ID (`GET /assetmgmt/fields/name`, v2 form); without an answer TopFeed sends the name, and shortens it after a "too long" refusal
- searching Asset-IDs over all templates (`GET /assetmgmt/assets?nameFragment=...&fields=name`, without `templateId`), for `{counter}` in an Asset-ID pattern; if TOPdesk refuses it, the counter only knows the assets TopFeed reads and skips a refused Asset-ID
- archiving with a reason, and taking an asset out of the archive (a real TOPdesk refuses to archive without a reason)
- writing data grid fields and their maximum size (the format follows the answers of a real TOPdesk)
- creating, deleting and listing asset links
- looking up incident category and operator group, and the maximum request length

If any of these differ in your TOPdesk version, reads or writes will fail or behave differently. A failed write is recorded as a failed action in the run and does not stop the run.

## Source adapters

| Source | Open points |
| --- | --- |
| Splashtop | On-Prem gateway: paths, sign-in and field names follow Splashtop's On-Prem API reference (3.38). Used with a real gateway (3.42). Not recorded is whether every detail arrives: the serial number, processor, memory, drives, domain and last user. Splashtop does not document their names, or only in an example. The serial number in the inventory appears only in Splashtop's example of a Mac, not in its schema, and the name of the BIOS serial number of a Windows computer is not documented. TopFeed looks for it under any likely name. Cloud: the field names of the Open API response are not confirmed; the adapter accepts several aliases and the request path is configurable. A CSV export can be used instead. |
| Splashtop, button that starts a session | Splashtop does not publish the link for On-Prem, so you enter it yourself. TopFeed checks where it leads, not whether it works. Not tried: a session with a real gateway, and the button on the card inside a real TOPdesk. |
| Intune | Used with a real tenant. Some optional properties are requested and dropped again if Graph rejects them. A tablet there had a management state, but no device type and no form factor, so [tablets are recognised by their model](./admin/topdesk-mapping.md#phones-and-tablets). That SM-X, SM-T and SM-P stand only for tablets follows public lists of Samsung's model numbers, not a document of Samsung. The risk level of a connected security partner follows Microsoft's documentation and was only tested with sample data. The software report export was only tested with sample data. |
| CrowdStrike | Used with a real tenant. Three parts are not confirmed there and were tested with sample data: the query for hidden hosts, the Discover applications API with the time of installation (its name follows CrowdStrike's own client library) and the Zero Trust scores. The scores follow CrowdStrike's own client library; not confirmed is that the filter `score:>=0` returns every assessed host. |
| SentinelOne | No official API reference was available; requests and field names follow public integrations and were only tested with sample data. Not confirmed: the name of the installation date, the page size of 500 (the console may allow less and then refuses the request), whether the plain list contains decommissioned agents (they are queried separately), and that installed applications come in one page (a list with a further page counts as incomplete, so nothing is removed because of it). |
| Tenable OT Security | The query follows Tenable's published schema and was only tested with sample data. Not confirmed: the page size of 200 for assets on every version (it is the default of Tenable's own library), which adapters an asset behind a router is listed with, and the risk score. |
| vCenter | Used with a real vCenter. Three optional parts are not confirmed there: host hardware and the notes of the virtual machines through the SOAP API were tested with sample data. The network details of a VM (addresses, gateway, DNS servers, DHCP, name of the port group) follow VMware's API reference and were only tested with sample data. |
| Azure | Requests and field names follow Microsoft's documentation. Not confirmed there: that Resource Graph returns the exact operating system name and version and the hostname inside the VM (the image and the configured name are used without them), and that the custom role with three actions is enough. |
| Lenovo warranty | Requests and field names follow Lenovo's documentation of the eSupport API 2.5 and were only tested with sample data. Not confirmed: how many serial numbers one request may have (TopFeed sends 50), the format of the dates and the field with the error code. |
| Support links | No manufacturer documents its address. **Lenovo page** is used with real computers; the site for servers is not confirmed. HPE PartSurfer and Apple take the serial number from the address, tried with made-up numbers. The address of Dell is one that other inventory tools use; it was not tried, because Dell refuses requests that do not come from a browser. |
| Active Directory | Used with a real domain. In the tests, sign-in and paging run against a stubbed connection; more than 1'000 computers (one page) are not confirmed. The DNS zones were only read from a small LDAP server of the tests, with entries built after Microsoft's description of the format, and not from a real domain controller yet. |
| Push agent on Windows | The registry locations for the Splashtop ID (`SUUID`) and the Falcon agent ID are not confirmed on real installations. |

## Behaviour you might not expect

These points come from reading the code. They are not bugs in the documentation.

| Topic | What the code does |
| --- | --- |
| Names of operating systems | The spellings come from the documentation of the systems, public samples and the push agent. Not every one was seen in a real environment: a name TopFeed does not recognise stays as the source writes it. A new Windows release shows with its build number until TopFeed knows its name. Windows builds 14393, 17763 and 26100 exist for clients and servers: a source that only says "Windows" is taken for a client. |
| Names of Lenovo models | A model of Lenovo counts as a number when it starts with a digit and has 4, 7 or 10 letters and digits. Models of servers that carry the number in brackets ("ThinkSystem SR650 -[7X06CTO1WW]-") stay as they are. See [Model names](./admin/fields.md#model-names). |
| MAC matching | The MAC step only runs for records without a valid serial number. A record with a serial that matches no asset goes on to the hostname step, not to the MAC step. See [Matching](./guide/matching.md). |
| "Linked by name only" threshold | The default score needed for a name-only link from Active Directory or Splashtop is 0, so one unambiguous hostname hit without veto is enough. |
| "Missing security agent" alert | The 7 day windows are fixed in code. There is no setting in the UI. |
| Activity column | "Active", "Inactive" and "No source" on the Devices page are set by the alert step of a sync run, from the inactivity thresholds. A device that just became silent shows "Active" until the next run. |
| Sources grid | The grid is rewritten only when its rows change. It carries no last-seen date. The link to CrowdStrike is built from the API region, the link to vCenter opens the vSphere client and not the VM. |
| TOPdesk read | Full reads are the default. Optional incremental reads need a working `modificationDate` filter. Check this on your TOPdesk instance before enabling them. |
| Digest | Only a daily digest exists. |
| E-mails in dry run | Nothing is sent, but the baseline report and immediate notifications are planned again in every run, because the "sent" marker is only set after a real send. Expect repeated planned e-mails in the dry run list. |
| Ingest rate limit | The per-agent limit counts only requests with a valid agent ID and secret, per enrolled agent. Requests without a valid credential are held only by the limit per client address (1'000 per hour by default), which devices behind one NAT address share. |
| Manual run by API | `POST /api/v1/admin/run` needs an admin session. Outside Development that means a browser sign-in. There is no API key for it. |
| Self-signed certificate and agents | Agents refuse the self-signed certificate unless they are started with `-Insecure` / `--insecure`. That option skips the check completely; there is no certificate pinning. In the tests it was run with the Unix script and with the Windows script under PowerShell 7 on macOS. The Windows PowerShell 5.1 path and the Windows one-liner are not part of them. |
| First-start setup | Whoever reaches the port during the setup time of a fresh installation can create the administrator. See [Security](./install/security.md#the-local-administrator). |
| Certificate expiry alert | The alert is evaluated in sync runs, also in runs that fail (for example when TOPdesk cannot be read). It is not raised while no TOPdesk integration is enabled, because scheduled runs are skipped then. The TOPdesk incident channel cannot be used while TOPdesk is down; e-mail still works. In dry run the notification is planned, not sent. |
| Sign-in lock | The counter for failed sign-ins is kept in memory per client address and is reset by a restart. Behind a reverse proxy the address is only right with `ForwardedHeaders__Enabled=true`; otherwise all users share the proxy's address and its lock. |
| Scheduled runs on an empty installation | While no TOPdesk integration is enabled, scheduled runs are skipped without an error. A manual run still reports the missing integration. |
| Trusted authorities and the database | Uploaded certificate authorities are not used for the PostgreSQL connection or for the key ring certificate. |

## Fixed problems worth knowing

| Problem | State |
| --- | --- |
| Admin UI did not work in a container | The published image did not contain `_framework/blazor.web.js`, so pages loaded without any interactivity. Local development runs were not affected, which is why it went unnoticed. Fixed in the project file; the release workflow now checks that the file is in the image. Images built from the repository before this fix have the problem. |
| Error page | Unhandled errors were redirected to `/error`, which did not exist. It now returns a plain error answer. |

## Planned, not built

These items appear in the specification (`spec.md`) but are not in the code. Do not rely on them.

- Device certificates (mutual TLS) for agents
- A compiled, signed agent in place of the scripts
- OpenTelemetry metrics and traces
- Weekly digests
- Health checks for expiring credentials of integrations
- Separate network listeners for the admin UI and the agent endpoints
- Two database roles (owner and application)
- A preview of the baseline before notifications start
- Per-source software loss thresholds. The current [write review](./guide/dry-run.md#reviewing-automatic-writes) uses fleet-wide installation counts by version.
- Required sources per device class: an alert when a device is missing from a source it should be in (for example every Windows client must be in Intune and CrowdStrike). Today all sources are treated alike, except for the "Missing security agent" alert.
