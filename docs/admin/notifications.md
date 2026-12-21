# Notifications

Who is told about which alert, and how. What each alert means is under [Alerts](../guide/alerts.md).

Configured on the **Notifications** page.

## Channels

Per alert type you choose:

| Channel | Effect |
| --- | --- |
| E-mail | Message to the recipient group. This is the default for all types. |
| TOPdesk incident | An incident is created with the configured category and operator group. |
| Both | E-mail and incident. |
| Off | The alert is shown in the UI only. |

## Recipient groups

A group without addresses gets nothing. The run summary then names the group, so a missing address is visible on the Sync runs page.

A recipient group is a named list of e-mail addresses. Four groups exist by default and are empty until you fill them:

| Group | Default alert types |
| --- | --- |
| Support | Unknown device, Matching conflict, Hardware changed |
| Asset managers | Hostname match without evidence, Inactive device, Only in TOPdesk, Manual edit in TOPdesk, Wrong template, Duplicate serial number in Splashtop |
| Security | Inactive or retired device still seen, Missing security agent, Security settings differ |
| Administrators | Sync failure, Too many alerts at once, Push agent waiting for approval, Certificate expires, Value not written to TOPdesk, Push agent reports errors |

You can add groups and move alert types between them. An e-mail to an empty group is recorded as a failed action with the reason "recipient group is empty".

## Immediate or digest

| Mode | Behaviour |
| --- | --- |
| **Immediate** | One message per alert, in the run that created it. If the alert stays open, a reminder follows: Matching conflict after 7 days, Inactive or retired device still seen after 30 days, Sync failure after 24 hours, Certificate expires after 7 days. |
| **Daily digest** | One message per recipient group per day, sent in the first run after the digest hour (hour 7, that is 07:00 local time, configurable from 0 to 23; the time zone comes from the `TZ` variable, default Europe/Zurich). It lists the new alerts per type (at most 25 per type) and the number of open alerts by age: under 7 days, 7 to 30 days, 30 days and more. |

There is a daily digest only. A weekly digest is planned.

## E-mail

E-mail goes through your SMTP server. Sender and recipients need full addresses (`name@domain`): a sender without a domain makes sending fail with a clear message, such a recipient is skipped. Settings: server, port (587 by default), sender address, STARTTLS (on by default), optional user name and password. The password is stored encrypted and never shown again. "Send test e-mail" sends a message at once, even while dry run is on.

## TOPdesk incident

An incident is created through the TOPdesk incident API with a short description of at most 80 characters, the alert text as the request, and the category, operator group and caller from the settings. The caller is the e-mail address of a TOPdesk person. Without it the incident has the caller name "TopFeed" and no linked person. The incident number is stored with the alert. The request text is limited to 20'000 characters as TOPdesk stores it (line breaks and special characters take more room there than in plain text). A longer text is cut and ends with a note that it was truncated; the note about attachments that were not transferred stays.

> [!WARNING]
> **Unverified**
>
> How TOPdesk resolves the category and operator group by name, and the maximum request length, are unverified assumptions. See [Status and known limitations](../status.md#topdesk-api-assumptions).

## Notifications and dry run

"Send e-mails" and "Create TOPdesk incidents" are two of the write kinds controlled by [dry run](../guide/dry-run.md). While dry run is on, notifications are listed as planned changes and not sent.

## The Notifications page

Path `/notifications`. Three tabs: **Alert types** (on, channel, recipients, digest), **Recipient groups**, **E-mail and incidents** (mail server, digest hour, incident category and operator group, test e-mail).

## Settings and defaults

Edited on the **Notifications** page. Defaults per alert type are in [Alerts](../guide/alerts.md#alert-types).

| Setting | Default |
| --- | --- |
| Per alert type: on | All on, except "Missing security agent" and "Manual edit in TOPdesk" |
| Per alert type: send as | E-mail |
| Per alert type: daily digest | On, except Matching conflict, Sync failure, Too many alerts at once, Push agent waiting for approval, Certificate expires |
| Recipient groups | Support, Asset managers, Security, Administrators, all empty |
| Mail server port | 587 |
| Encrypt with STARTTLS | On |
| Send digest at | 7 o'clock local time (time zone from `TZ`) |
| Incident category, operator group, caller | empty |
