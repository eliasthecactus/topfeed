# Tenable OT Security

Formerly Tenable.ot. Tenable Vulnerability Management and Security Center are not supported.

| | |
| --- | --- |
| Connection | GraphQL API of the console (`https://<console>/graphql`) with an API key, on the Industrial Core Platform or the Enterprise Manager. Only queries are sent. |
| Permissions | An API key of a user with the role **Read Only**. A key is valid for at most 365 days. |
| What is read | All assets that are not hidden, in pages of 200: name, type, vendor, model, serial number, operating system, firmware version, description, location, Purdue level, criticality, risk score, network interfaces with MAC and IP addresses, last seen. Not findings or events. |
| Left out | Modules in a rack (backplane, power supply, I/O, communication) unless `includeModules` is on. With `assets` set to `ot`, everything Tenable files under network assets: computers, servers and network devices. |
| Record ID | The asset ID in Tenable OT Security. |
| Identifiers for matching | Serial number, or the same name together with the same MAC address. The same name alone is only a suggestion that waits on the Devices page (tab Needs a decision), as for Splashtop: names here are often labels. An asset listed under its IP address has no name. |
| Last seen | When Tenable last saw the asset on the network. |
| Disabled | Not available. |
| Extra fields | `firmware_version`, `ot_asset_type`, `purdue_level` (0 to 4), `criticality`, `risk_score` (0 to 100 as a whole number, 100 is worst; empty when Tenable has none) and `location`. |

**What a device is.** Tenable's asset type decides between three types of their own, **OT device** (controllers, HMIs, field devices), **Network device** and **IoT device** (printers, cameras, UPS), and the usual computer, server, phone and tablet. Tenable derives it from network traffic, so it counts only while no other source reports an operating system for the device: a computer with an agent is never turned into a controller.

**Add a template first.** The default routing knows no rule for the three types, so TopFeed would suggest the fallback template (Computer) for a controller. Add a template and rules such as "Type (TopFeed) is OT device" under [template routing](../admin/template-routing.md) before you create assets.

> [!WARNING]
> **Not tested against a real console**
>
> The query follows Tenable's published API schema. An older version that does not know a field refuses the whole query, and "Test connection" does not ask for every field: check the first run too.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `baseUrl` | | Address of the web console |
| `apiKey` | | API key of a read-only user |
| `assets` | `all` | `ot` reads only controllers and IoT |
| `includeModules` | off | Read the modules of a rack as devices of their own |

If TopFeed does not reach the console, read it through an [integration proxy](../admin/integration-proxies.md) in the OT network.

If the console has a certificate of your own CA, upload the root under [Certificates](../admin/certificates.md).
