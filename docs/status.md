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
| Sign-in | Development mode with the local admin | Entra ID sign-in and app roles |
| Admin UI | All pages were opened in Chrome (desktop and phone width, light and dark) with an automated layout check; the agent approval flow and table sorting were clicked through | Entra ID sign-in, the Viewer role, other browsers |
| Docker Compose stack | Described in `deploy/README.md` | Long-running production operation |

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
| Manual run by API | `POST /api/v1/admin/run` needs an admin session. Outside Development that means a browser sign-in with Entra ID. There is no API key for it. |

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
