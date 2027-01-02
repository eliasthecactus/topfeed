# Integration proxies

Path `/integration-proxies`. An integration proxy is a small program of its own that runs in a network TopFeed does not reach, for example the OT network. It reads the systems there and sends their records to TopFeed. Push agents of that network can report through it too.

```mermaid
flowchart LR
    subgraph OT["Other network, for example OT"]
        V[vCenter]
        N[Tenable OT Security]
        A[Push agents]
        P["Integration proxy"]
    end
    subgraph IT["Internal network"]
        T["TopFeed"]
        D[TOPdesk]
    end
    P -->|reads| V
    P -->|reads| N
    A -->|HTTPS| P
    P -->|"HTTPS, opened by the proxy"| T
    T --> D
```

- **Only the proxy opens connections**: to TopFeed over HTTPS, and to the systems it reads. TopFeed never connects to it, so the firewall needs one rule from the proxy to TopFeed and none in the other direction.
- **Credentials stay in the proxy.** TopFeed gets the records, the name and type of each integration, and the settings it needs for links (such as the address of a console). Never a password or key.
- **An admin approves each proxy** in TopFeed, and can take the approval back at any time.
- The proxy needs no database. It keeps its settings in a small data folder and never writes the inventory to disk.

## Set one up

You need a Linux machine with Docker in the other network. 1 vCPU, 1 GB RAM and 2 GB disk are a starting point.

1. Start the container. Set `TZ` to your time zone and `Tls__Hostnames` to the name of this machine:

   ```bash
   docker run -d --name topfeed-proxy --restart unless-stopped \
     --hostname topfeed-proxy \
     -p 443:8443 \
     -e TZ=Europe/Zurich \
     -e Tls__PublicPort=443 \
     -e Tls__Hostnames=topfeed-proxy.ot.example.com \
     -v topfeed-proxy-data:/data \
     ghcr.io/eliasthecactus/topfeed-proxy:latest
   ```

   The same as a compose file is `deploy/docker-compose.proxy.yml` in the repository. If the machine has no internet access, load the image elsewhere with `docker pull` and `docker save` and bring it over with `docker load`.
2. Open `https://topfeed-proxy.ot.example.com/` **within 5 minutes** and choose the administrator password. This account belongs to the proxy alone, it has nothing to do with the accounts of TopFeed.
3. Under **Connection**, enter the address of TopFeed and a name for the proxy, for example "OT network". If the way there leads through an HTTP proxy, enter that as well.
4. If no authority the proxy knows vouches for TopFeed's certificate, the proxy shows its fingerprint and asks. Compare it with the one in TopFeed under **System > Certificates** before you confirm. The better way is to upload your certificate authority under **Certificates** in the proxy.
5. The proxy shows a code such as `FC5T-5QA8-S5B8` on its **Status** page. In TopFeed, open **Integration proxies** and **Review** the proxy that waits. Approve it only if TopFeed shows the same code.
6. In the proxy, add the integrations under **Integrations**. The forms, the instructions and **Test connection** are the ones you know from TopFeed.
7. In TopFeed, the integrations appear by themselves on the [Integrations](./integrations.md) page, marked "through OT network", **in dry run**. Review what they would change, then switch dry run off there.

While a proxy waits, admins see a notice on the start page and get the alert "Integration proxy waiting for approval". TopFeed forgets a request nobody decided on after 7 days without contact.

## Who decides what

Every setting has one place.

| In the proxy | In TopFeed |
| --- | --- |
| Type, name, address and credentials of an integration | Approve, rename, revoke and replace the proxy |
| On or off | Dry run |
| How often it is read | Pause |
| Test connection, and the certificate authorities of the systems | Sync now |
| Whether push agents are passed on | Matching, merging, alerts and everything else |

- **Off in the proxy**: TopFeed shows "Off in the proxy". Nothing is read or sent. The records that are there stay, as for any integration that is switched off.
- **Paused in TopFeed**: the proxy reads and sends nothing for this integration until you end the pause. Then it reads at once.
- **Sync now** in TopFeed, or **Read now** in the proxy: the proxy asks TopFeed every 30 seconds whether there is something to do, so it takes up to half a minute to start.
- **Deleted in the proxy**: TopFeed keeps the integration with its records and shows "Gone in the proxy". Delete it in TopFeed when you no longer need them.

A proxy can read every type of integration that TopFeed reads by itself. TOPdesk and the Lenovo warranty lookup stay in TopFeed. All settings of the types are described under [Sources](../sources/overview.md).

[DNS names](../sources/active-directory.md#dns-names) of an Active Directory behind a proxy need version 0.28 of both. With an older TopFeed the proxy leaves them out and delivers the rest.

## Push agents

Devices that do not reach TopFeed can report through the proxy.

1. In the proxy, open **Push agents**, switch on "Pass on the requests of push agents to TopFeed" and enter the address under which the devices reach the proxy, for example `https://topfeed-proxy.ot.example.com`.
2. Install a certificate the devices trust under **Certificates** in the proxy. With the self-signed one the agents need the option described under [Untrusted server certificate](../agent/server-address.md#untrusted-server-certificate).
3. Run one of the commands on that page on the devices. The script comes from TopFeed through the proxy, with the address of the proxy in it.

The agents are approved, updated and managed in TopFeed like all others. The **Approvals** page shows "through" and the name of the proxy, with the address of the device itself.

- The proxy passes on what agents ask (registration, check-in, reports, scripts and extensions) and nothing else. No page and no other interface of TopFeed can be opened through it.
- It stores no reports. While TopFeed cannot be reached, the agents get an error, keep their registration and try again later.
- TopFeed signs its answers, so an agent notices if somebody on the way changes them.
- An agent that is installed already moves to the proxy when you run the command again.
- The addresses marked **Also as fallback** under [Server address](../agent/server-address.md#several-server-addresses) are sent to every agent, also to those behind a proxy. They try them when the proxy does not answer.

## When something is wrong

The **Status** page of the proxy says how it stands with TopFeed and, for each integration, when it was read and delivered.

| What you see | What it means |
| --- | --- |
| "The server cannot be reached", "does not answer in time" | The address, the firewall or the HTTP proxy. The proxy tries again every 30 seconds. |
| "The server answers, but it is no TopFeed that knows integration proxies" | Another program answers at this address, or a TopFeed that is older than this function. |
| "The server refuses the size of a delivery (413)" | A [reverse proxy](../install/reverse-proxy.md) in front of TopFeed has to allow requests of 10 MB. |
| "The certificate of the server is not trusted" | TopFeed has another certificate than the one you confirmed. After you installed a new one in TopFeed, save the connection again and compare the fingerprint. The self-signed certificate keeps its key when TopFeed renews it, so that needs nothing. |
| "This proxy is too old" or "TopFeed is too old" | The two versions do not understand each other. Update the one that is named. |
| "The clock of the proxy is ..." (in TopFeed) | TopFeed corrects the times of the reads, but not the times inside the records. Set the clock of the machine. |
| "This part of TopFeed is not open to your address" | The rules under [Network access](./network-access.md) do not allow the address of the proxy for "Integration proxies". |

TopFeed raises the alert "Integration proxy not heard from" when an approved proxy has not contacted it for 30 minutes. A read that fails counts as a failure of the integration, as if TopFeed had read it itself: three in a row raise "Sync failure".

If the connection is cut during a delivery, the proxy goes on with the missing parts. A delivery counts only when it is complete, and only once. After a restart the proxy reads its systems again.

## Move or reinstall a proxy

The data folder `/data` holds the settings, the encrypted credentials, the certificate and the key ring. With a copy of it (made while the container is stopped) the proxy goes on somewhere else as if nothing had happened.

Without a copy:

1. Set the new proxy up and connect it to TopFeed. It has a new code and waits for approval.
2. Approve it, and choose the old proxy under **Replaces**. Its integrations and their records go on with the new proxy, and dry run stays as it was. The old proxy is forgotten.
3. Add the integrations in the new proxy **with the same IDs** as before.

Do this before you add integrations to the new one: a proxy that already brought integrations can no longer replace another. Two proxies must not run with a copy of the same data folder.

## Update

Pull the new image and create the container again with the same volume. TopFeed and its proxies do not need the same version. Update TopFeed first: a proxy that is newer may be asked to wait for it.

## Revoke

**Revoke** takes the approval back. At its next contact the proxy stops reading and drops what it has, and its push agents do not get through any more. The integrations and records stay in TopFeed. You can approve the proxy again later, or **Delete** it: that removes it together with its integrations and their records.

## Security

- The proxy makes a random secret when you enter the address of TopFeed. TopFeed stores only a hash of it, the proxy stores it encrypted. With another address it makes a new one.
- The proxy sends the secret only after it has checked the certificate of TopFeed.
- TopFeed can tell a proxy four things: that it is approved or not, that an integration is paused, that it should be read now, and that it was refused. It cannot change settings of the proxy or ask it for anything else.
- An integration of a proxy can only deliver records of its own type, and it can only change its own.
- **What remains:** somebody who takes over the machine of the proxy can read the systems it has credentials for, and can send false records for its integrations. Give those accounts only the rights that the instructions name. Dry run and the [safety limits](../guide/dry-run.md) apply to records of a proxy like to all others.
- Protect the data folder. It contains the credentials and the key they are encrypted with. The key can be protected with a certificate, with the same settings as in TopFeed: see [Key ring](../install/key-ring.md).
- Reduce who can open the web interface of the proxy with your firewall. The devices need the same port when push agents are passed on.

## Configuration

Everything is set in the web interface. The container reads these variables, with the same meaning as in [TopFeed](../install/configuration.md#application-variables):

| Variable | Default | Meaning |
| --- | --- | --- |
| `Data__Directory` | `/data` in the image | Folder for everything the proxy stores. Only one proxy can use it at a time. |
| `Tls__PublicPort`, `Tls__Hostnames`, `Tls__Enabled` | | Built-in HTTPS |
| `LocalAdmin__Reset`, `LocalAdmin__SetupWindowMinutes`, `LocalAdmin__Password`, `LocalAdmin__PasswordFile`, `LocalAdmin__Username` | | The administrator of the proxy |
| `DataProtection__KeyDirectory`, `DataProtection__CertificatePath`, `DataProtection__CertificatePassword`, `DataProtection__CertificatePasswordFile` | `/data/keys` | The key ring |

The proxy answers `GET /health/live` without signing in, for the health check of the container.

TopFeed reads these:

| Variable | Default | Meaning |
| --- | --- | --- |
| `Proxies__EnrollPerAddressPerHour` | `30` | Registrations of proxies per client address and hour |
| `Proxies__RequestsPerAddressPerMinute` | `1200` | Requests of proxies per client address and minute |
| `Proxies__AgentRequestsPerAddressPerMinute` | `3000` | Requests of push agents that come through proxies, per address of the proxy and minute |

## Not possible yet

- A proxy behind another proxy.
- Changing the settings of a proxy from TopFeed.
- Sign-in with Active Directory or Entra ID in the proxy: it has local users only, the administrator and the viewers added on its Account page.
