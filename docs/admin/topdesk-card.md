# TOPdesk card

Path `/topdesk-card`, in the menu under **Settings**. The card shows on the asset itself, inside TOPdesk, what TopFeed knows about it right now. It uses the widget **Web content** of TOPdesk's asset templates, which shows a web page in a frame.

Fields and data grids cost a write to TOPdesk for every change, so TopFeed leaves out or rounds what changes often. The card reads TopFeed's own data when someone opens the asset. It is always current and needs no further writes.

The card is off until an admin switches it on.

## What the card shows

| Card | Content |
| --- | --- |
| Hardware asset | Activity and last seen, open alerts, missing security sensor or push agent, primary user, IP addresses, names in DNS, model, serial number, operating system, warranty, processor, memory, domain, drive encryption, TPM, Secure Boot, Intune compliance, drives with their exact use, every source with the time it last saw the device, the latest changes |
| Hardware asset, when switched on | Remote access and firewall, see [below](#remote-access-and-firewall) |
| Virtual machine, in addition | Host by hostname, cluster, and since when it runs there |
| Host, in addition | Its virtual machines by hostname: the first 30, and how many more |
| Software asset | Number of devices, devices per week, other versions of the product and how many devices have them |

- A host or virtual machine without a known hostname is listed with its name in TOPdesk.
- "No security sensor" and "No push agent" appear only for computers and servers that a source reports, and only when that integration is switched on. Hypervisor hosts have neither.
- **Drive encryption** is about the drive with the operating system: BitLocker, FileVault or LUKS from the push agent, or yes and no from Intune when there is no agent. Another drive that is not encrypted is named. "BitLocker is suspended or not finished" means that Windows has encrypted the drive or is doing so, but does not protect it at the moment.
- **TPM** and **Secure Boot** come from the push agent. A line is missing when no source reports the value: that does not mean "off". Macs have neither line.
- **Latest changes** are the last 10, at most 3 of the same value, so that an address that changes every day does not push out the others. First values are not changes.
- **Devices per week** starts with the second week TopFeed has counted. A gap is a week without a sync run.
- **Warranty** needs the [Lenovo integration](../sources/lenovo.md).
- **DNS names** need the switch "Also read DNS names" in the [Active Directory integration](../sources/active-directory.md#dns-names). The card shows the first 12, static entries before aliases, and how many more there are.
- **Start session**, **Splashtop web console** and the page of the manufacturer (**Lenovo page**, for example) at the top are the same as on the device page, see [Links to other systems](../guide/devices.md#links-to-other-systems). TOPdesk can stop **Start session**, because it opens an app: try it on one asset.
- **Open in TopFeed** opens the device in a new tab, with the normal sign-in.

The card never shows local accounts, SSH keys, or the user who logged on last.

### Remote access and firewall

Off by default. With "Show remote access and firewall" on the TOPdesk card page, the card of a device also has the section **Remote access**: Remote Desktop with Network Level Authentication, SSH server with passwords and root login, WinRM, Screen Sharing, Remote Management and the firewall.

- The values come from the push agent, version 1.8 or later. The device and TopFeed must both allow it, see [Accounts and access](../agent/accounts-and-access.md). Without them the section is missing.
- They tell where a device can be attacked, and the card opens without signing in. Switch this on only when nobody but your service desk sees the card, see [Who can see a card](#who-can-see-a-card).

## Who can see a card

The sign-in of TopFeed does not work inside a page of another site. TopFeed therefore writes a **card key** into a text field of each asset, and the widget passes it on in the address. The key opens the card of this one asset and nothing else.

> [!WARNING]
> Whoever can read the card key of an asset and can reach TopFeed sees its card without signing in. The card has personal data: the primary user and changes of it. Show the field and the widget only to people who may see this, and look at what users of the Self-Service Portal see before you put it on a template they use.

- A key cannot be guessed or worked out from another key or from the ID of the asset.
- **New keys** makes all keys useless at once, for example when some got into the wrong hands. A single key cannot be revoked.
- Only the TOPdesk addresses you enter may show the card in a frame. All other pages of TopFeed can never be shown in a frame.
- Card keys are not in Explore, not on the device page and not in the feed for Excel and Power BI. The details of a change on the Changes page show them, like every value TopFeed writes.

## Before you start

| You need | Why |
| --- | --- |
| A certificate the browsers trust | Inside a frame, nobody can click through a certificate warning: the card stays empty. See [HTTPS](../install/https.md). |
| A way from the browser to TopFeed | The browser of the person loads the card, not the TOPdesk server. For a proxy that passes only certain paths, see [Reverse proxy](../install/reverse-proxy.md#card-inside-topdesk). |
| A text field on the templates | One on every hardware template (the same field) and one on the software template. It must take at least 60 characters. |

**Check it first.** You can find out whether browsers in your network show TopFeed inside TOPdesk before you set anything up:

1. Put the address of TopFeed, for example `https://topfeed.example.com/`, into a Web content widget on a test template.
2. Open an asset of this template, press F12 and look at the console. The frame stays empty in every case. The message counts, see [Troubleshooting](#troubleshooting).

## Set it up

1. In TOPdesk, create the text field and add it to the templates.
2. In TopFeed, open **TOPdesk mapping**, reload the fields, and choose the field on the tab **Special fields** as "Card key", for hardware and for software. Leave one empty if you do not want a card there.
3. If the TOPdesk integration has a list under "Field IDs to read", add the field to it.
4. Open **TOPdesk card**, enter the address of your TOPdesk, switch the card on and save. Decide there whether the card shows [remote access and firewall](#remote-access-and-firewall).
5. Wait for the next sync run. The page shows how many assets have their key.
6. In the template designer of TOPdesk, add the widget **Web content** to one test template. Paste the URL from the TOPdesk card page, put the cursor at its end, right after `key=`, and choose the card key field under **Insert URL part**. A height of about 500 pixels shows most cards without scrolling.
7. Open an asset that has its key. When it works, do the same on the other templates.

> [!NOTE]
> The first run after switching on writes to **every** asset: two requests for a hardware asset, one for a software asset. With the default of 5 requests per second, 1'000 devices take about 7 minutes. [Dry run](../guide/dry-run.md) holds the keys back and shows them on the Changes page.

After that, TopFeed writes a key only for new assets, or when someone changed it in TOPdesk. A new software asset gets its key in the run after the one that created it.

## Switch it off

Switch the card off on the same page. The widget is empty at once, and no page of TopFeed can be shown in a frame any more. The keys stay in TOPdesk but open nothing. If you switch the card on again, they work again; choose **New keys** first if they should not.

## Troubleshooting

Open the asset, press F12 and look at the console.

| What you see | Meaning and what to do |
| --- | --- |
| "No card for this asset yet" | The frame works. The asset has no key yet: wait for the next sync run, and check that dry run is off, the field is on this template, and the widget ends with `key=` and the field. |
| "TopFeed does not know this asset any more" | The key is right, but the asset is not in the inventory: its template is not mapped, or the product is excluded in the software catalog. |
| Empty, the console names `frame-ancestors` or `X-Frame-Options` | The browser reaches TopFeed, and TopFeed refuses the frame. The card is off, or the address in the browser is not the one entered on the TOPdesk card page. |
| Empty, the console names a certificate (`ERR_CERT_...`) | The browser does not trust the certificate of TopFeed. |
| Empty or a question about devices in the local network | TOPdesk is on the internet and TopFeed in your network. Newer versions of Chrome and Edge ask before they connect the two, or refuse. An administrator can allow it for the TOPdesk address with the browser policy `LocalNetworkAccessAllowedForUrls`. |
| Empty, and the console says that mixed content was blocked | The widget has an address with `http://`. Copy the URL while TopFeed is open over HTTPS. |
| Empty after a long wait | This computer cannot reach TopFeed: a firewall, or no VPN. |
| "The TopFeed card is only available over HTTPS" | Behind a reverse proxy: TopFeed does not trust the proxy, or `X-Forwarded-Proto` is missing. |

> [!NOTE]
> The card was tried in a frame on a test page, not yet in a real TOPdesk. See [Status and known limitations](../status.md).
