# Alerts and notifications

An **alert** is a finding that a person should look at. A **notification** is the message that tells someone about it. Alerts are evaluated at the end of every run. Notifications follow right after.

## Alert types

| Alert (name in the UI) | Raised when | On by default | Recipient group | Delivery |
| --- | --- | --- | --- | --- |
| **Unknown device** | A group of records from any source has no TOPdesk asset, has existed longer than the grace period (3 days) and was active within the last 7 days (21 days for a group known only to Active Directory, because AD updates its logon date only every 9 to 14 days). | Yes | Support | Digest |
| **Matching conflict** | An open conflict waits on the Devices page (tab Needs a decision): records point to different assets, or a serial or MAC belongs to two assets. | Yes | Support | Immediate |
| **Hardware changed** | A linked record kept its identity but now reports a serial number that differs from the one in TOPdesk. A change of only the mainboard UUID or the manufacturer raises no alert: TOPdesk has no field to update for it, and after a mainboard swap the vendor usually writes the old serial number to the new board. Resolves once the serial number in TOPdesk is the one the record reports. | Yes | Support | Digest |
| **Hostname match without evidence** | A "possible match" by hostname is open and the record was active within the last 14 days. | Yes | Asset managers | Digest |
| **Inactive device** | The status in TOPdesk says in use, but the sources show the device as inactive: not seen for longer than its threshold, or reported as disabled. A device that sources know but none of them reports as active (a VM that stays powered off, a device known only by name) is measured from the day its records were first linked. With "Set the status in TOPdesk" on (Rules, Inactivity), TopFeed sets the asset inactive instead, and this alert is not raised. | Yes | Asset managers | Digest |
| **Only in TOPdesk** | The status says in use or inactive, but no source has a record of the device, for longer than "TOPdesk only days" (30 by default). The days count from the last record any source delivered, or from when TopFeed first read the asset. By definition such a device is retired. | Yes | Asset managers | Digest |
| **Inactive or retired device still seen** | The status says inactive or retired, but the sources disagree: a source saw the device within the last 7 days and after the status was changed, or the asset is retired and a source still lists it. Also raised when a source has reported the device as disabled for at least 14 days and Splashtop or CrowdStrike still saw it at least 7 days after that. One alert per device, naming the sources. | Yes | Security | Digest |
| **Missing security agent** | A Windows device was seen by another source (Intune, Active Directory, vCenter, Azure, Splashtop or Tenable OT Security) within the last 7 days, but neither a security sensor (CrowdStrike, SentinelOne) nor the push agent has seen it for more than 7 days. Mobile devices and OT, network and IoT devices are excluded. | **No** | Security | Digest |
| **Security settings differ** | The push agent and Intune disagree about disk encryption: the agent reports the OS volume as protected or not, and Intune's "is encrypted" says the opposite. | Yes | Security | Digest |
| **Sync failure** | An integration failed three times in a row. TOPdesk counts too: a run whose TOPdesk read fails is a failure of the TOPdesk integration. | Yes | Administrators | Immediate |
| **Too many alerts at once** | The circuit breaker held back a flood of new alerts of one type. | Yes | Administrators | Immediate |
| **Manual edit in TOPdesk** | Someone changed a field in TOPdesk that TopFeed maintains, and the field is set to "Respect manual edits". | **No** | Asset managers | Digest |
| **Push agent waiting for approval** | One or more push agents registered without an enrollment key and wait for an admin. One alert per batch: a new request starts a new alert, approving or rejecting requests of an acknowledged batch does not. | Yes | Administrators | Immediate |
| **Certificate expires** | The uploaded HTTPS certificate or an uploaded trusted CA certificate has less than 30 days left, or has expired. See [Certificate expiry](#certificate-expiry). | Yes | Administrators | Immediate |
| **Wrong template** | A flagging [routing rule](configuration.md#template-routing) puts an asset in another TOPdesk template than the one it is in, for example a notebook in the Desktop template. TopFeed never moves assets; correct it in TOPdesk or adjust the rule. Not raised for archived assets. | Yes | Asset managers | Digest |
| **Duplicate serial number in Splashtop** | Splashtop lists two or more computers with the same serial number, for example after a reinstallation or because a machine was copied. The alert names them and says which one TopFeed uses. Resolves once only one is left in Splashtop. | Yes | Asset managers | Digest |
| **Push agent reports errors** | The push agent on a device logged errors and sent them with its last report, for example a failed update or an extension that broke. The details list the messages; the device page shows them with the warnings. Resolves with the next report that brings no error. Agent 1.8 and later. Not raised for devices whose alerts are muted. | Yes | Administrators | Digest |
| **Value not written to TOPdesk** | A value cannot be written to a TOPdesk field: the dropdown has no option for it, two TopFeed fields go to the same TOPdesk field, or TOPdesk refused it. One alert per field and value, naming the devices (for example every VM with the manufacturer "VMware, Inc."). The other fields of these assets are written. Resolves once the option or a [translation](configuration.md#field-mapping) exists, or the value is gone. Not raised for devices whose alerts are muted. | Yes | Administrators | Digest |

!!! note "Details on three newer types"
    - **Security settings differ** compares only the agent's disk encryption state with Intune's encryption flag. Secure Boot and TPM are collected but not compared. Both reports must be current: each source must have seen the device within its merge timeout (14 days by default, set under Rules), and weak links do not count.
    - **Missing security agent** uses fixed windows of 7 days. They cannot be changed in the UI yet. A device counts as Windows when a source reports a Windows OS family or OS name, so devices known only to Active Directory or Intune are covered too. A Windows VM that only vCenter sees counts as active as long as it is powered on.
    - **A powered-off VM** keeps the date vCenter or Azure last saw it powered on. When it stays off longer than the virtual server threshold (30 days), it raises "Inactive device", not "Only in TOPdesk".

### Inactivity thresholds

| Device kind | Days without contact (default) |
| --- | --- |
| Computer | 60 |
| Mobile device | 45 |
| Bare-metal server | 7 |
| Virtual server | 30 |

A disable signal from a source (disabled in Active Directory, retired or wiped in Intune, hidden in Falcon) raises the alert without waiting for the threshold. A disabled Active Directory account only counts for devices that are expected to be domain joined.

### Status in TOPdesk and what the sources show

Unless "Set the status in TOPdesk" is on (see [configuration](configuration.md)), TopFeed never changes the status of a hardware asset. It compares the status with what the sources show and raises an alert when the two do not fit.

TopFeed sorts the TOPdesk statuses into three groups. You set the lists under Rules, Inactivity.

| Group | Meaning | Statuses (default, case-insensitive) |
| --- | --- | --- |
| In use | The device is expected to report. | `in use`, `in gebrauch`, `active`, `aktiv`, and assets without a status |
| Inactive | The device still exists in at least one source, but is not in use. No fresh data is expected. | `inactive`, `inaktiv` |
| Retired | The device is gone and expected in no source. | `archived`, `archiviert`, `retired`, `disposed`, `ausgemustert`, and every archived asset |

A status in none of the lists, for example "in stock", is not checked. A status listed as both inactive and retired counts as retired.

The status is read from the field chosen as **Status** on the TOPdesk mapping page (Special fields), by default TOPdesk's `@status` (OPERATIONAL or IMPACTED, which says nothing about use). If that field is a dropdown, the lists hold its option names.

What the sources show is one of three states. The Devices page shows it in the "Activity" column.

| State | Meaning |
| --- | --- |
| Active | At least one source has fresh data: seen within the inactivity threshold. |
| Inactive | The device is in at least one source, but there is no fresh data, or a source reports it as disabled. |
| No source | No source has a record of the device. |

The alert that results:

| Status in TOPdesk | Sources: active | Sources: inactive | Sources: no source |
| --- | --- | --- | --- |
| In use | no alert | Inactive device | Only in TOPdesk (after 30 days) |
| Inactive | Inactive or retired device still seen | no alert | Only in TOPdesk (after 30 days): set the status to retired |
| Retired | Inactive or retired device still seen | Inactive or retired device still seen: a source still lists it | no alert |
| Other (for example in stock) | no alert | no alert | no alert |

!!! example "Someone sets a device to inactive, but it keeps reporting"
    `NB-1042` is set to "inactive" in TOPdesk on 03.11.2026. On 05.11.2026 Intune and CrowdStrike still see it. The next run raises "Inactive or retired device still seen: inactive in TOPdesk but still active", naming Intune and CrowdStrike with their dates. The alert closes by itself when the status is set back to in use, or when no source has seen the device for 7 days.

Data from before the status change does not count as fresh. TopFeed notes the time at which it noticed the change, and only sightings after that time raise the alert. For assets whose status has not changed since TopFeed first read them, every sighting within the last 7 days counts.

### Devices without alerts

No device alert is raised for an asset when

- the "exclude from sync" field is set
- the device is a non-persistent VDI machine
- the "mute alerts until" date in TOPdesk has not passed yet

### Certificate expiry

Certificates an administrator uploaded on the Certificates page are not renewed by TopFeed. The alert "Certificate expires" covers them:

| Certificate | Alert when |
| --- | --- |
| Uploaded HTTPS certificate of TopFeed | Less than 30 days left, and again (as a new alert) once it has expired |
| Uploaded trusted CA certificate | Less than 30 days left, and again once it has expired |
| Self-signed HTTPS certificate | Never. TopFeed renews it by itself 30 days before the end. |

- It goes to the group Administrators, immediately, through the channel set for this type under Notifications: e-mail, TOPdesk incident, both or off. While it stays open, a reminder follows every 7 days.
- It resolves by itself when the renewed certificate is installed, the CA certificate is removed, or the server goes back to a self-signed certificate.
- Alerts are evaluated in sync runs, also in runs that fail, for example because TOPdesk cannot be read. Without an enabled TOPdesk integration scheduled runs are skipped and no alert is raised. The Certificates page and the server log warn in any case.

## Life cycle of an alert

```mermaid
stateDiagram-v2
    [*] --> Open: condition detected
    Open --> Acknowledged: admin acknowledges
    Open --> Muted: admin mutes for N days
    Open --> Resolved: condition gone, or admin resolves
    Acknowledged --> Resolved: condition gone, or admin resolves
    Muted --> Open: mute period over, condition still there
    Muted --> Resolved: condition gone
    Resolved --> Open: condition returns
    Resolved --> [*]
```

- Alerts **resolve by themselves** when their condition is gone, for example when the unknown device gets an asset.
- If the condition comes back, the same alert is reopened and its occurrence counter goes up.
- **Mute** hides an alert for 1 to 3'650 days (30 by default).
- For a whole asset, set the "mute alerts until" date field in TOPdesk.

## Baseline

When you switch TopFeed on for an existing fleet, the first evaluation finds everything that has been wrong for years. Sending one notification per finding would be useless.

The first time an alert type is evaluated, all its findings are flagged as **baseline**. Baseline alerts:

- are shown on the Alerts page like any other alert
- are **not** sent as immediate notifications and are not part of the daily digest
- are sent once as a **baseline report** per recipient group and channel (subject "Baseline report (one-time cleanup list)"). Types whose channel is Off are left out.

Everything found later is a normal alert. "Push agent waiting for approval" and "Certificate expires" are never baseline.

## Circuit breaker

A broken source or a wrong setting can produce hundreds of alerts in one run. If one run creates more new alerts of one type than the limit, those alerts are held back for one day and a single "Too many alerts at once" alert is raised.

The limit is **25 or 1 % of the fleet, whichever is larger**. For 5'000 devices the limit is 50.

## Notifications

Configured on the **Notifications** page.

### Channels

Per alert type you choose:

| Channel | Effect |
| --- | --- |
| E-mail | Message to the recipient group. This is the default for all types. |
| TOPdesk incident | An incident is created with the configured category and operator group. |
| Both | E-mail and incident. |
| Off | The alert is shown in the UI only. |

### Recipient groups

A group without addresses gets nothing. The run summary then names the group, so a missing address is visible on the Sync runs page.

A recipient group is a named list of e-mail addresses. Four groups exist by default and are empty until you fill them:

| Group | Default alert types |
| --- | --- |
| Support | Unknown device, Matching conflict, Hardware changed |
| Asset managers | Hostname match without evidence, Inactive device, Only in TOPdesk, Manual edit in TOPdesk, Wrong template, Duplicate serial number in Splashtop |
| Security | Inactive or retired device still seen, Missing security agent, Security settings differ |
| Administrators | Sync failure, Too many alerts at once, Push agent waiting for approval, Certificate expires, Value not written to TOPdesk, Push agent reports errors |

You can add groups and move alert types between them. An e-mail to an empty group is recorded as a failed action with the reason "recipient group is empty".

### Immediate or digest

| Mode | Behaviour |
| --- | --- |
| **Immediate** | One message per alert, in the run that created it. If the alert stays open, a reminder follows: Matching conflict after 7 days, Inactive or retired device still seen after 30 days, Sync failure after 24 hours, Certificate expires after 7 days. |
| **Daily digest** | One message per recipient group per day, sent in the first run after the digest hour (hour 7, that is 07:00 local time, configurable from 0 to 23; the time zone comes from the `TZ` variable, default Europe/Zurich). It lists the new alerts per type (at most 25 per type) and the number of open alerts by age: under 7 days, 7 to 30 days, 30 days and more. |

There is a daily digest only. A weekly digest is planned.

### E-mail

E-mail goes through your SMTP server. Sender and recipients need full addresses (`name@domain`): a sender without a domain makes sending fail with a clear message, such a recipient is skipped. Settings: server, port (587 by default), sender address, STARTTLS (on by default), optional user name and password. The password is stored encrypted and never shown again. "Send test e-mail" sends a message at once, even while dry run is on.

### TOPdesk incident

An incident is created through the TOPdesk incident API with a short description of at most 80 characters, the alert text as the request, and the category, operator group and caller from the settings. The caller is the e-mail address of a TOPdesk person. Without it the incident has the caller name "TopFeed" and no linked person. The incident number is stored with the alert. The request text is limited to 20'000 characters as TOPdesk stores it (line breaks and special characters take more room there than in plain text). A longer text is cut and ends with a note that it was truncated; the note about attachments that were not transferred stays.

!!! warning "Unverified"
    How TOPdesk resolves the category and operator group by name, and the maximum request length, are unverified assumptions. See [Status and known limitations](status.md#topdesk-api-assumptions).

### Notifications and dry run

"Send e-mails" and "Create TOPdesk incidents" are two of the write kinds controlled by [dry run](dry-run.md). While dry run is on, notifications are listed as planned changes and not sent.
