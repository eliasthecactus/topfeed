# Intune

| | |
| --- | --- |
| Connection | Microsoft Graph v1.0 with an app registration (certificate or client secret). |
| Permissions | Graph application permission `DeviceManagementManagedDevices.Read.All`, with admin consent. For software also `DeviceManagementConfiguration.ReadWrite.All` (the narrowest permission Microsoft lists for report exports). TopFeed reaches `login.microsoftonline.com`, `graph.microsoft.com` and, for the software report, Microsoft's storage (`*.blob.core.windows.net`). The steps are on the Integrations page under "How to set it up with least privilege". |
| What is read | `deviceManagement/managedDevices` with a fixed list of properties: device name, serial number, manufacturer, model, OS and version, primary user, compliance state, encryption state, ownership, Wi-Fi and Ethernet MAC, Entra device ID, last sync time, IMEI for mobile devices. A few optional properties are requested and dropped if Graph rejects them. |
| Record ID | The Intune managed device ID. |
| Identifiers for matching | Intune device ID, Entra device ID, serial number (IMEI as a fallback for mobile devices), hostname. The Wi-Fi MAC is stored but does not seed MAC matching. |
| Last seen | Last sync time. |
| Disabled | Management states `retirePending`, `retireIssued`, `wipePending`, `wipeIssued`, `wiped`. |
| Ownership | `company` or `personal`. Personal devices are out of scope and never linked. |
| Software | Optional (`includeSoftware`). Read through the Intune reports export `AppInvRawData`, with a timeout of 15 minutes by default. |
| Notes | Optional (`includeNotes`, off by default). The notes from the device's properties become the field `description` and win over the description in Active Directory. Graph returns notes only for one device at a time, so TopFeed asks for them in batches of 20: about 50 more calls per 1'000 devices in every run, with no further permission. Personal devices are left out. When notes cannot be read, the run shows a warning and the last known notes stay. |
| Risk level | The field `risk_level`: `secured`, `low`, `medium`, `high` or `compromised`, as the security partner connected to Intune reports it (Mobile Threat Defense, for example Microsoft Defender for Endpoint). Empty without such a partner. No additional permission. |

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `tenantId` | | Entra tenant |
| `clientId` | | App registration with Graph application permissions to read managed devices |
| `certificatePath`, `certificateThumbprint`, `certificatePassword` | | Certificate credential |
| `clientSecret` | | Alternative to the certificate (secret) |
| `includeSoftware` | off | Read discovered apps |
| `softwareReportTimeoutMinutes` | 15 | Wait time for the report export |
| `includeNotes` | off | Read the notes of each device as `description` (one more request per device, in batches of 20) |
