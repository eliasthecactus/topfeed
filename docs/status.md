# Status and known limitations

This page says plainly what has been verified and what has not. Read it before you connect TopFeed to production systems.

!!! danger "Nothing has been run against real systems"
    TopFeed has only been exercised with its built-in demo data, with recorded sample responses in unit tests and with a local PostgreSQL database. No real TOPdesk, Active Directory, Intune, CrowdStrike, Splashtop or vCenter has been connected so far. Expect to find differences when you do. Keep dry run on until you have reviewed the planned changes.

## What was tested and how

| Area | How it was tested | Not tested |
| --- | --- | --- |
| Matching, merging, software, alert rules | Unit tests in `tests/TopFeed.Core.Tests` | Behaviour with real, messy fleet data |
| Sync pipeline end to end | Integration tests with PostgreSQL and the demo fleet (`tests/TopFeed.Integration.Tests`) | Real integrations |
| Source adapters | Unit tests with canned HTTP and LDAP responses (`tests/TopFeed.Sources.Tests`) | Any live API |
| TOPdesk client | Unit tests against assumed request and response shapes (`tests/TopFeed.Topdesk.Tests`) and the in-memory demo TOPdesk | A real TOPdesk instance |
| Unix agent script | macOS with bash, Ubuntu and Rocky containers, systemd timer | macOS LaunchDaemon installation as root |
| Windows agent script | PowerShell 7 on macOS and PSScriptAnalyzer (syntax and logic only) | Data collection and the scheduled task on real Windows |
| Sign-in | Local administrator: first-start setup, the closed setup after the time limit and its reopening after a restart, sign-in, wrong password, lockout, password change and sign-out, in integration tests and clicked through in headless Chrome against a container | Entra ID sign-in and app roles. The sign-in code for Entra ID was changed when the local administrator was added and has not been run since. |
| Built-in HTTPS and certificates | Self-signed certificate at start and its renewal (integration test); signing request signed by a test authority made with OpenSSL, `.pfx` upload, PEM certificate with RSA and with EC key, rejected uploads, switch back to self-signed, each checked with `openssl s_client` against a running container | A real certificate authority, real browsers trusting the result, agents connecting over it |
| Trusted certificate authorities | Integration test with a local TLS server: refused before the upload, accepted after it, a wrong host name still refused, refused again after removal | Any real system. LDAPS, SMTP and the Entra ID token requests use the same check but were not exercised. |
| Administrator from the configuration | Integration test: unusable password refused, creation from a password file with an own user name, a later password change is kept at the next start, reset plus password sets it again. A local instance was started with `LocalAdmin__Password` and the sign-in worked. | A container secret mounted by Docker or Kubernetes |
| Agents and an untrusted certificate | Against a local instance with the self-signed certificate: the Unix script and the Windows script (PowerShell 7 on macOS) stop at once with a hint without the option, and register and deliver with `--insecure` / `-Insecure` / `TOPFEED_INSECURE=1`. The switch on the Agent deployment page and the downloaded script were checked in headless Chrome. | Windows PowerShell 5.1, the Windows one-liner, and an installed agent's scheduled runs with the stored option |
| Certificate expiry alert | Unit test of the rules; integration test: an uploaded certificate and a trusted CA with a few days left each produce one e-mail to the administrators, no repeat in the next run, resolved after the renewal | The TOPdesk incident channel for this type, the alert for an already expired certificate in a full run |
| Admin UI | All pages were opened in Chrome (desktop and phone width, light and dark) with an automated layout check; the agent approval flow and table sorting were clicked through; the Certificates page was clicked through in a container | Entra ID sign-in, the Viewer role, other browsers |
| Container images | Both images were built and started with Docker on macOS (arm64): health check, setup page, restart with kept data, clean stop, `topfeed-backup` in the all-in-one image, the standard image against a separate PostgreSQL container | The `linux/amd64` build, the compose files end to end, restore from a backup, long-running production operation |
| Release workflow | Read through only | It has not run on GitHub yet. No image has been published. |

## TOPdesk API assumptions

`src/TopFeed.Infrastructure/Topdesk/TopdeskClient.cs` marks about a dozen places as "Unverified". They concern:

- how template field definitions are read (`GET /assetmgmt/templates/{id}`)
- the query parameters of the asset list (template, archived, fields, paging, modification date filter)
- the shape of asset responses
- how field values must be typed in update requests
- creating assets (`POST /assetmgmt/assets` with `type_id`)
- the archive and unarchive endpoints
- writing data grid fields and their maximum size
- creating, deleting and listing asset links
- looking up incident category and operator group, and the maximum request length

If any of these differ in your TOPdesk version, reads or writes will fail or behave differently. A failed write is recorded as a failed action in the run and does not stop the run.

## Source adapters

| Source | Open points |
| --- | --- |
| Splashtop | The field names of the Open API response are not confirmed. The adapter accepts several aliases and the request path is configurable. A CSV export can be used instead. |
| Intune | Some optional properties are requested and dropped again if Graph rejects them. The software report export was only tested with sample data. |
| CrowdStrike | The query for hidden hosts and the Discover applications API were only tested with sample data. |
| vCenter | Host hardware through the SOAP API is optional and was only tested with sample data. |
| Active Directory | LDAPS bind and paging were only tested with a stubbed connection. |
| Push agent on Windows | The registry locations for the Splashtop ID (`SUUID`) and the Falcon agent ID are not confirmed on real installations. |

## Behaviour you might not expect

These points come from reading the code. They are not bugs in the documentation.

| Topic | What the code does |
| --- | --- |
| MAC matching | The MAC step only runs for records without a valid serial number. A record with a serial that matches no asset goes on to the hostname step, not to the MAC step. See [Matching](matching.md). |
| "Linked by name only" threshold | The default score needed for a name-only link from Active Directory or Splashtop is 0, so one unambiguous hostname hit without veto is enough. |
| "Only in TOPdesk" alert | The rule fires when no source has any record with a last-seen date for the asset. The setting "TOPdesk only days" exists but the rule does not use it. |
| "Missing security agent" alert | The 7 day windows are fixed in code. There is no setting in the UI. |
| Activity filter | A device is "active" when it has at least one record and "no source" when it has none. The inventory page also offers "Inactive", but nothing sets that state at the moment. Inactivity is reported through the "Inactive device" alert instead. |
| TOPdesk read | Every run reads all assets of the mapped templates. There is no delta read yet. |
| Digest | Only a daily digest exists. |
| E-mails in dry run | Nothing is sent, but the baseline report and immediate notifications are planned again in every run, because the "sent" marker is only set after a real send. Expect repeated planned e-mails in the dry run list. |
| Ingest rate limit | The limit is counted per value of the `X-Agent-Id` header before the credential is checked. It limits honest agents. It is not a defence against a sender that changes the header. |
| Manual run by API | `POST /api/v1/admin/run` needs an admin session. Outside Development that means a browser sign-in. There is no API key for it. |
| Self-signed certificate and agents | Agents refuse the self-signed certificate unless they are started with `-Insecure` / `--insecure`. That option skips the check completely; there is no certificate pinning. It was run with the Unix script and with the Windows script under PowerShell 7 on macOS. The Windows PowerShell 5.1 path and the Windows one-liner were not run. |
| First-start setup | Whoever reaches the port during the setup time of a fresh installation can create the administrator. See [Security](security.md#the-local-administrator). |
| Certificate expiry alert | The alert is evaluated in sync runs. It is not raised while no TOPdesk integration is enabled (scheduled runs are skipped) or while runs fail before the alert step, for example because TOPdesk cannot be read. The Certificates page and the log warn independently of that. In dry run the notification is planned, not sent. |
| Sign-in lock | The counter for failed sign-ins is kept in memory and is reset by a restart. |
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
- Automatic retention jobs for history tables
- A guard that pauses software removal when a source suddenly reports far fewer titles
- Reading only changed assets from TOPdesk
