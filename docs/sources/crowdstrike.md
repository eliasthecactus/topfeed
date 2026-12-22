# CrowdStrike Falcon

| | |
| --- | --- |
| Connection | Falcon API with OAuth2 client credentials. Base URL `https://api.crowdstrike.com` unless set otherwise. |
| What is read | All hosts (scroll query for IDs, then host details): hostname, serial number, manufacturer, model, OS version and build, MAC and IP addresses, last logged-on user, OU, last seen. Falcon names the OUs without the domain; TopFeed adds it from the machine's DNS domain, so the OU reads as in Active Directory (`ou=clients,dc=corp,dc=example,dc=ch`). |
| Record ID | The Falcon agent ID (AID). |
| Identifiers for matching | AID, serial number, hostname. |
| Last seen | The sensor's last-seen time. |
| Disabled | The host is hidden in Falcon. Hidden hosts are queried separately. If that query fails, the result is marked incomplete, so no record is deleted in that run. |
| Software | Optional (`includeSoftware`), through Falcon Discover applications, with an optional filter (`softwareFilter`). With a filter the list counts as a part of what is installed: applications are added and updated, but nothing is removed from a device because the filter leaves it out. Without a filter the list counts as complete. |

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `baseUrl` | `https://api.crowdstrike.com` | API address of your Falcon cloud |
| `clientId` | | API client |
| `clientSecret` | | Secret |
| `includeSoftware` | off | Read Falcon Discover applications |
| `softwareFilter` | | Optional filter for applications |
